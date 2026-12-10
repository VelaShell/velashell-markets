using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>上报方:持有私钥,会按契约签名。</summary>
internal sealed class TestReporter : IDisposable
{
    public const string PluginId = "example.sample-plugin";

    private readonly ECDsa _privateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestReporter()
    {
        Assert.IsTrue(ReporterKey.TryParsePem(_privateKey.ExportSubjectPublicKeyInfoPem(), out ReporterKey? key, out string? error), error);
        Key = key;
    }

    public ReporterKey Key { get; }

    /// <summary>登记在库里的那一条。</summary>
    public SalesReporter Registration(string pluginId = PluginId) =>
        new()
        {
            Id = Key.KeyId,
            PluginId = pluginId,
            PublicKeySpki = Key.PublicKeySpki,
            Label = "收款服务器",
            AddedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            AddedBySubject = "sub-mod"
        };

    public (string KeyId, string Timestamp, string Signature) Sign(byte[] body, DateTimeOffset at, string pluginId = PluginId) =>
        SalesReportSignatureTests.SignLikeAReporter(_privateKey, pluginId, at.ToUnixTimeSeconds(), body);

    public ReportCredentials Credentials(byte[] body, DateTimeOffset at, string pluginId = PluginId)
    {
        (string keyId, string timestamp, string signature) = Sign(body, at, pluginId);
        Assert.IsTrue(ReportCredentials.TryParse(keyId, timestamp, signature, out ReportCredentials? credentials));
        return credentials;
    }

    public void Dispose() => _privateKey.Dispose();

    // ---- 请求体 ----

    public static byte[] Paid(string orderRef = "order-1", long amountMinor = 19_900, string currency = "CNY", string? sku = "pro-yearly") =>
        Utf8(JsonSerializer.Serialize(new { eventId = $"{orderRef}:paid", type = "paid", orderRef, amountMinor, currency, occurredAt = 1_760_000_000, sku }));

    public static byte[] Refunded(string refundRef = "refund-1", long amountMinor = 1_000, string orderRef = "order-1", string currency = "CNY") =>
        Utf8(JsonSerializer.Serialize(new { eventId = $"{refundRef}:refunded", type = "refunded", orderRef, refundRef, amountMinor, currency, occurredAt = 1_760_000_100 }));

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}

/// <summary>内存里的账本。读出来的都是副本,写入的前提条件与真库一致(真库那一份由真 Mongo 用例守)。</summary>
internal sealed class FakeSalesLedger : ISalesLedgerStore
{
    private readonly Dictionary<string, string> _orders = [];

    public Dictionary<string, SalesReporter> Reporters { get; } = [];

    public HashSet<string> Plugins { get; } = [];

    public List<SalesRate> Rates { get; } = [];

    /// <summary>每次写退款之前跑一遍,用来模拟「读与写之间别人动了这张订单」。</summary>
    public Action? BeforeRefundWrite { get; set; }

    /// <summary>true = 插入总说「已经有了」,但读又读不到。</summary>
    public bool InsertCollidesWithNothing { get; set; }

    /// <summary>这些步骤抛「账本不可用」。用方法名点名。</summary>
    public HashSet<string> Unavailable { get; } = [];

    public int RefundAttempts { get; private set; }

    public int OrderCount => _orders.Count;

    public void Register(TestReporter reporter, string pluginId = TestReporter.PluginId)
    {
        Reporters[reporter.Key.KeyId] = reporter.Registration(pluginId);
        Plugins.Add(pluginId);
        // 没有比例就入不了账。先垫一条早就生效的 0,要别的比例的用例自己再加。
        SetRate(0, new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), pluginId);
    }

    public void SetRate(int rateBps, DateTime effectiveFrom, string pluginId = TestReporter.PluginId) =>
        Rates.Add(new()
        {
            Id = SalesRate.MakeId(pluginId, effectiveFrom),
            PluginId = pluginId,
            RateBps = rateBps,
            EffectiveFrom = effectiveFrom,
            SetAt = effectiveFrom,
            SetBySubject = "sub-mod"
        });

    public SalesOrder Order(string orderRef = "order-1") =>
        Read(SalesOrder.MakeId(TestReporter.PluginId, orderRef)) ?? throw new AssertFailedException($"没有订单 {orderRef}。");

    public void Change(Action<SalesOrder> change, string orderRef = "order-1")
    {
        SalesOrder order = Order(orderRef);
        change(order);
        Write(order);
    }

    public Task<SalesReporter?> FindReporterAsync(string keyId, CancellationToken cancellationToken) =>
        Task.FromResult(Reporters.GetValueOrDefault(keyId));

    public Task<bool> PluginExistsAsync(string pluginId, CancellationToken cancellationToken) => Task.FromResult(Plugins.Contains(pluginId));

    public Task<IReadOnlyList<SalesRate>> GetRatesAsync(string pluginId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SalesRate>>([.. Rates.Where(r => r.PluginId == pluginId)]);

    public Task<SalesOrder?> FindOrderAsync(string orderId, CancellationToken cancellationToken)
    {
        ThrowIfUnavailable(nameof(FindOrderAsync));
        return Task.FromResult(Read(orderId));
    }

    public Task ConfirmAsync(string orderId, CancellationToken cancellationToken)
    {
        ThrowIfUnavailable(nameof(ConfirmAsync));
        return Task.CompletedTask;
    }

    /// <summary>真库里写关注没满足时,数据其实已经在主节点上了,所以先写再抛。</summary>
    private void ThrowIfUnavailable(string step)
    {
        if (Unavailable.Contains(step))
        {
            throw new SalesLedgerUnavailableException("测试");
        }
    }

    public Task<bool> RecordSaleAsync(SalesOrder order, CancellationToken cancellationToken)
    {
        if (InsertCollidesWithNothing || _orders.ContainsKey(order.Id))
        {
            return Task.FromResult(false);
        }
        Write(order);
        ThrowIfUnavailable(nameof(RecordSaleAsync));
        return Task.FromResult(true);
    }

    public Task<bool> RecordRefundAsync(string orderId, long refundedBeforeMinor, SalesLine line, CancellationToken cancellationToken)
    {
        RefundAttempts++;
        BeforeRefundWrite?.Invoke();
        if (Read(orderId) is not { } order
            || order.RefundedMinor != refundedBeforeMinor
            || order.VoidedAt is not null
            || order.Lines.Exists(l => l.Key == line.Key))
        {
            return Task.FromResult(false);
        }
        order.Lines.Add(line);
        order.RefundedMinor -= line.AmountMinor;
        order.RefundedCommissionMinor -= line.CommissionMinor;
        Write(order);
        ThrowIfUnavailable(nameof(RecordRefundAsync));
        return Task.FromResult(true);
    }

    private SalesOrder? Read(string orderId) =>
        _orders.TryGetValue(orderId, out string? json) ? JsonSerializer.Deserialize<SalesOrder>(json) : null;

    private void Write(SalesOrder order) => _orders[order.Id] = JsonSerializer.Serialize(order);
}

/// <summary>一套离线的上报环境:假账本、一个登记好的上报方、一个固定的市场时钟。</summary>
internal sealed class SalesReportRig : IDisposable
{
    public FakeSalesLedger Ledger { get; } = new();

    public TestReporter Reporter { get; } = new();

    /// <summary>市场时钟。</summary>
    public DateTimeOffset Now { get; set; } = new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero).AddMilliseconds(123);

    public ILogger<SalesReportService> Logger { get; init; } = NullLogger<SalesReportService>.Instance;

    public SalesReportRig() => Ledger.Register(Reporter);

    /// <summary>由登记过的上报方如实签好再发。</summary>
    public Task<SalesReportResult> SendAsync(byte[] body, CancellationToken cancellationToken) =>
        SendAsync(body, Reporter.Credentials(body, Now), cancellationToken);

    public Task<SalesReportResult> SendAsync(
        byte[] body, ReportCredentials? credentials, CancellationToken cancellationToken, string pluginId = TestReporter.PluginId) =>
        new SalesReportService(Ledger, Microsoft.Extensions.Options.Options.Create(new SalesOptions { Enabled = true }), Logger)
            .HandleAsync(pluginId, credentials, body, Now, cancellationToken);

    public void Dispose() => Reporter.Dispose();
}
