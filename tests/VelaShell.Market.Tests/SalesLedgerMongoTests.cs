using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 入账在真 Mongo 上的幂等与并发。需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。
/// 这些只有真库验得出:靠的是 <c>_id</c> 冲突与「带前提条件的单文档更新」,内存里的假账本替不了。
/// </summary>
[TestClass]
public class SalesLedgerMongoTests
{
    private const string OrderId = $"{TestReporter.PluginId}:order-1";

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 并发 ----

    [TestMethod]
    public async Task SameSale_ReportedTwentyTimesAtOnce_IsBookedOnce()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        SalesReportResult[] results = await AtOnceAsync(20, _ => TestReporter.Paid(amountMinor: 19_900), rig);

        Assert.AreEqual(1, results.Count(r => r.Code == SalesReportCode.Recorded));
        Assert.AreEqual(19, results.Count(r => r.Code == SalesReportCode.Duplicate));
        Assert.HasCount(1, results.Select(r => r.Receipt).Distinct().ToList(), "二十个应答说的必须是同一笔账");
        SalesOrder order = await rig.OnlyOrderAsync(Ct);
        Assert.HasCount(1, order.Lines);
        AssertBalanced(order);
    }

    /// <summary>同一个订单号、两种金额同时上报:只能有一种入账,另一种全部 409。</summary>
    [TestMethod]
    public async Task SameOrder_TwoAmountsAtOnce_OnlyOneWins()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        SalesReportResult[] results = await AtOnceAsync(20, i => TestReporter.Paid(amountMinor: i % 2 == 0 ? 100 : 200), rig);

        Assert.AreEqual(1, results.Count(r => r.Code == SalesReportCode.Recorded));
        Assert.AreEqual(9, results.Count(r => r.Code == SalesReportCode.Duplicate));
        Assert.AreEqual(10, results.Count(r => r.Code == SalesReportCode.AmountConflict));
        Assert.HasCount(1, (await rig.OnlyOrderAsync(Ct)).Lines);
    }

    /// <summary>
    /// 一单 1000,二十笔各退 70 同时来:只装得下 14 笔(980)。比例取了个除不尽的,
    /// 逐笔取整的误差若没有被消掉,累计数与账行求和会对不上。
    /// </summary>
    [TestMethod]
    public async Task TwentyPartialRefundsAtOnce_NeverExceedTheSale()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        Assert.AreEqual(SalesReportCode.Recorded, (await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct)).Code);

        SalesReportResult[] results = await AtOnceAsync(20, i => TestReporter.Refunded($"refund-{i}", 70), rig);

        Assert.AreEqual(14, results.Count(r => r.Code == SalesReportCode.Recorded));
        Assert.AreEqual(6, results.Count(r => r.Code == SalesReportCode.RefundExceedsSale));
        SalesOrder order = await rig.OnlyOrderAsync(Ct);
        Assert.AreEqual(980, order.RefundedMinor);
        Assert.HasCount(15, order.Lines);
        AssertBalanced(order);
        // 每个「已入账」的应答都确实对应一条账行,数也一致。
        foreach (SalesReportResult result in results.Where(r => r.Receipt is not null))
        {
            SalesLine line = order.Lines.Single(l => l.Key == result.Receipt!.LineKey);
            Assert.AreEqual(line.CommissionMinor, result.Receipt!.CommissionMinor);
            Assert.AreEqual(line.PostedAt, result.Receipt.PostedAt);
        }
    }

    /// <summary>二十笔恰好退满:冲回的佣金总和必须恰等于原佣金,一分不多一分不少。</summary>
    [TestMethod]
    public async Task TwentyPartialRefundsAtOnce_AddingUpToTheSale_ReturnTheWholeCommission()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 20 * 37), Ct);

        SalesReportResult[] results = await AtOnceAsync(20, i => TestReporter.Refunded($"refund-{i}", 37), rig);

        Assert.IsTrue(results.All(r => r.Code == SalesReportCode.Recorded));
        SalesOrder order = await rig.OnlyOrderAsync(Ct);
        Assert.AreEqual(order.GrossMinor, order.RefundedMinor);
        Assert.AreEqual(order.CommissionMinor, order.RefundedCommissionMinor);
        AssertBalanced(order);
    }

    [TestMethod]
    public async Task SameRefund_ReportedTwentyTimesAtOnce_IsBookedOnce()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);

        SalesReportResult[] results = await AtOnceAsync(20, _ => TestReporter.Refunded("refund-1", 30), rig);

        Assert.AreEqual(1, results.Count(r => r.Code == SalesReportCode.Recorded));
        Assert.AreEqual(19, results.Count(r => r.Code == SalesReportCode.Duplicate));
        SalesOrder order = await rig.OnlyOrderAsync(Ct);
        Assert.HasCount(2, order.Lines);
        Assert.AreEqual(30, order.RefundedMinor);
        AssertBalanced(order);
    }

    // ---- 顺序与改写 ----

    [TestMethod]
    public async Task RefundBeforeSale_Is424_ThenWorks()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        Assert.AreEqual(SalesReportCode.SaleNotFound, (await rig.SendAsync(TestReporter.Refunded(), Ct)).Code);
        Assert.AreEqual(0, await rig.Mongo.Db.SalesOrders.CountDocumentsAsync(_ => true, cancellationToken: Ct));

        Assert.AreEqual(SalesReportCode.Recorded, (await rig.SendAsync(TestReporter.Paid(), Ct)).Code);
        Assert.AreEqual(SalesReportCode.Recorded, (await rig.SendAsync(TestReporter.Refunded(), Ct)).Code);
        AssertBalanced(await rig.OnlyOrderAsync(Ct));
    }

    /// <summary>重报、改金额、作废后再报:订单文档一个字节都不许变。</summary>
    [TestMethod]
    public async Task RefusedOrRepeatedReports_LeaveTheDocumentUntouched()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        SalesReportResult first = await rig.SendAsync(TestReporter.Refunded("refund-1", 400), Ct);
        string before = await rig.RawOrderAsync(Ct);

        SalesReportResult again = await rig.SendAsync(TestReporter.Refunded("refund-1", 400), Ct);
        Assert.AreEqual(SalesReportCode.Duplicate, again.Code);
        Assert.AreEqual(first.Receipt, again.Receipt, "从库里读回来的与当初应答的必须一致(时间只到毫秒)");
        Assert.AreEqual(SalesReportCode.Duplicate, (await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000, sku: "other"), Ct)).Code);
        Assert.AreEqual(SalesReportCode.AmountConflict, (await rig.SendAsync(TestReporter.Paid(amountMinor: 1_001), Ct)).Code);
        Assert.AreEqual(SalesReportCode.AmountConflict, (await rig.SendAsync(TestReporter.Refunded("refund-1", 401), Ct)).Code);
        Assert.AreEqual(SalesReportCode.CurrencyMismatch, (await rig.SendAsync(TestReporter.Refunded("refund-1", 400, currency: "USD"), Ct)).Code);
        Assert.AreEqual(SalesReportCode.RefundExceedsSale, (await rig.SendAsync(TestReporter.Refunded("refund-2", 601), Ct)).Code);
        Assert.AreEqual(before, await rig.RawOrderAsync(Ct));

        await rig.VoidAsync(Ct);
        before = await rig.RawOrderAsync(Ct);
        Assert.AreEqual(SalesReportCode.OrderVoided, (await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct)).Code);
        Assert.AreEqual(SalesReportCode.OrderVoided, (await rig.SendAsync(TestReporter.Refunded("refund-2", 1), Ct)).Code);
        Assert.AreEqual(before, await rig.RawOrderAsync(Ct));
    }

    /// <summary>退款重报:库里的账行是负数,判重复时要取反再比 —— 弄反了会判成「金额冲突」,上报方就放弃了。</summary>
    [TestMethod]
    public async Task RefundReportedAgain_IsADuplicate()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        SalesReportResult partial = await rig.SendAsync(TestReporter.Refunded("refund-1", 400), Ct);
        SalesReportResult rest = await rig.SendAsync(TestReporter.Refunded("refund-2", 600), Ct);
        string before = await rig.RawOrderAsync(Ct);

        // 这时已经退满,两笔重发都必须还是「重复」而不是「超退」。
        foreach ((SalesReportResult first, string refundRef, long amount) in ((SalesReportResult, string, long)[])[(partial, "refund-1", 400), (rest, "refund-2", 600)])
        {
            SalesReportResult again = await rig.SendAsync(TestReporter.Refunded(refundRef, amount), Ct);
            Assert.AreEqual(SalesReportCode.Recorded, first.Code);
            Assert.AreEqual(SalesReportCode.Duplicate, again.Code);
            Assert.AreEqual(200, again.StatusCode);
            Assert.AreEqual(first.Receipt, again.Receipt);
        }
        Assert.AreEqual(before, await rig.RawOrderAsync(Ct));
    }

    // ---- 账本自己的前提条件:上层的判断再出错,这里也不许写进去 ----

    [TestMethod]
    public async Task RecordRefund_RefusesWhenTheRunningTotalHasMoved()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        string before = await rig.RawOrderAsync(Ct);

        Assert.IsFalse(await rig.Store.RecordRefundAsync(OrderId, 1, RefundLine("refund-1"), Ct));
        Assert.IsFalse(await rig.Store.RecordRefundAsync($"{TestReporter.PluginId}:nope", 0, RefundLine("refund-1"), Ct));
        Assert.AreEqual(before, await rig.RawOrderAsync(Ct));

        Assert.IsTrue(await rig.Store.RecordRefundAsync(OrderId, 0, RefundLine("refund-1"), Ct));
        Assert.IsFalse(await rig.Store.RecordRefundAsync(OrderId, 0, RefundLine("refund-2"), Ct));
        Assert.IsFalse(await rig.Store.RecordRefundAsync(OrderId, 10, RefundLine("refund-1"), Ct), "同键的账行只能有一条");
        Assert.IsTrue(await rig.Store.RecordRefundAsync(OrderId, 10, RefundLine("refund-2"), Ct));

        SalesOrder order = await rig.OnlyOrderAsync(Ct);
        Assert.AreEqual(20, order.RefundedMinor);
        Assert.AreEqual(6, order.RefundedCommissionMinor);
        Assert.HasCount(3, order.Lines);
    }

    [TestMethod]
    public async Task RecordRefund_RefusesVoidedOrders()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        await rig.VoidAsync(Ct);

        Assert.IsFalse(await rig.Store.RecordRefundAsync(OrderId, 0, RefundLine("refund-1"), Ct));
        Assert.HasCount(1, (await rig.OnlyOrderAsync(Ct)).Lines);
    }

    [TestMethod]
    public async Task RecordSale_NeverOverwrites()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        string before = await rig.RawOrderAsync(Ct);
        SalesOrder imposter = SalesSamples.Order();
        imposter.Id = OrderId;

        Assert.IsFalse(await rig.Store.RecordSaleAsync(imposter, Ct));
        Assert.AreEqual(before, await rig.RawOrderAsync(Ct));
    }

    [TestMethod]
    public async Task Reads_FindWhatIsThereAndNullOtherwise()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        Assert.IsTrue(await rig.Store.PluginExistsAsync(TestReporter.PluginId, Ct));
        Assert.IsFalse(await rig.Store.PluginExistsAsync("example.nope", Ct));
        Assert.AreEqual(TestReporter.PluginId, (await rig.Store.FindReporterAsync(rig.Reporter.Key.KeyId, Ct))!.PluginId);
        Assert.IsNull(await rig.Store.FindReporterAsync("0000000000000000", Ct));
        Assert.IsNull(await rig.Store.FindOrderAsync(OrderId, Ct));
        SalesRate rate = Assert.ContainsSingle(await rig.Store.GetRatesAsync(TestReporter.PluginId, Ct));
        Assert.AreEqual(DateTimeKind.Utc, rate.EffectiveFrom.Kind, "比例的生效时间必须读成 UTC,否则判定会直接抛");
        Assert.IsEmpty(await rig.Store.GetRatesAsync("example.nope", Ct));
    }

    // ---- 工具 ----

    /// <summary>
    /// 同时发出 <paramref name="count" /> 条,每条都像真的上报方那样遇到「请重试」就重试,直到有定论。
    /// </summary>
    private async Task<SalesReportResult[]> AtOnceAsync(int count, Func<int, byte[]> body, Rig rig)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SalesReportResult>[] tasks =
        [
            .. Enumerable.Range(0, count).Select(i => Task.Run(async () =>
            {
                byte[] bytes = body(i);
                await gate.Task;
                SalesReportResult result;
                do
                {
                    result = await rig.SendAsync(bytes, deadline.Token);
                }
                while (result.Retryable);
                return result;
            }))
        ];
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    /// <summary>订单上的四个数与账行求和一致,且没有超退。</summary>
    private static void AssertBalanced(SalesOrder order)
    {
        List<SalesLine> refunds = order.Lines.FindAll(l => l.Kind == SalesLineKind.Refund);
        SalesLine sale = order.Lines.Single(l => l.Kind == SalesLineKind.Sale);
        Assert.AreEqual(order.GrossMinor, sale.AmountMinor);
        Assert.AreEqual(order.CommissionMinor, sale.CommissionMinor);
        Assert.AreEqual(order.RefundedMinor, -refunds.Sum(l => l.AmountMinor));
        Assert.AreEqual(order.RefundedCommissionMinor, -refunds.Sum(l => l.CommissionMinor));
        Assert.IsLessThanOrEqualTo(order.GrossMinor, order.RefundedMinor);
        Assert.AreEqual(SalesMath.Commission(order.RefundedMinor, order.RateBps), order.RefundedCommissionMinor);
        Assert.HasCount(order.Lines.Count, order.Lines.Select(l => l.Key).Distinct().ToList(), "账行的键不许重复");
    }

    private static SalesLine RefundLine(string refundRef) =>
        new()
        {
            Key = SalesLine.RefundKey(refundRef),
            Kind = SalesLineKind.Refund,
            AmountMinor = -10,
            CommissionMinor = -3,
            OccurredAt = DateTime.UtcNow,
            PostedAt = DateTime.UtcNow,
            KeyId = "0123456789abcdef",
            EventId = "e"
        };

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SalesReportService _service;

        private Rig(SalesMongoFixture mongo)
        {
            Mongo = mongo;
            Store = new(mongo.Db);
            _service = new(Store, Microsoft.Extensions.Options.Options.Create(new SalesOptions { Enabled = true }), NullLogger<SalesReportService>.Instance);
        }

        public SalesMongoFixture Mongo { get; }

        public SalesLedgerStore Store { get; }

        public TestReporter Reporter { get; } = new();

        public static async Task<Rig> OpenAsync(CancellationToken cancellationToken)
        {
            Rig rig = new(SalesMongoFixture.Open());
            DateTime effectiveFrom = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await rig.Mongo.Db.Plugins.InsertOneAsync(
                new() { Id = TestReporter.PluginId, OwnerSubject = "sub-owner", DisplayName = "Sample" }, cancellationToken: cancellationToken);
            await rig.Mongo.Db.SalesReporters.InsertOneAsync(rig.Reporter.Registration(), cancellationToken: cancellationToken);
            await rig.Mongo.Db.SalesRates.InsertOneAsync(new()
            {
                Id = SalesRate.MakeId(TestReporter.PluginId, effectiveFrom),
                PluginId = TestReporter.PluginId,
                RateBps = 3_333,
                EffectiveFrom = effectiveFrom,
                SetAt = effectiveFrom,
                SetBySubject = "sub-mod"
            }, cancellationToken: cancellationToken);
            return rig;
        }

        public Task<SalesReportResult> SendAsync(byte[] body, CancellationToken cancellationToken)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return _service.HandleAsync(TestReporter.PluginId, Reporter.Credentials(body, now), body, now, cancellationToken);
        }

        public Task<SalesOrder> OnlyOrderAsync(CancellationToken cancellationToken) =>
            Mongo.Db.SalesOrders.Find(_ => true).SingleAsync(cancellationToken);

        public async Task<string> RawOrderAsync(CancellationToken cancellationToken) =>
            (await Mongo.Db.Database.GetCollection<BsonDocument>("sales.orders").Find(_ => true).SingleAsync(cancellationToken)).ToJson();

        public Task VoidAsync(CancellationToken cancellationToken) =>
            Mongo.Db.SalesOrders.UpdateOneAsync(o => o.Id == OrderId,
                Builders<SalesOrder>.Update.Set(o => o.VoidedAt, DateTime.UtcNow), cancellationToken: cancellationToken);

        public async ValueTask DisposeAsync()
        {
            Reporter.Dispose();
            await Mongo.DisposeAsync();
        }
    }
}
