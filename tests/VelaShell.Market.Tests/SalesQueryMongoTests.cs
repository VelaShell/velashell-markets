using MongoDB.Driver;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>一份什么情形都有一点的账:给查询用例与归属人端点用例共用。</summary>
internal static class SalesTestLedger
{
    public const string OtherPluginId = "example.other-plugin";

    public static readonly DateTime Start = new(2026, 2, 10, 8, 0, 0, 123, DateTimeKind.Utc);

    private static readonly string Settled = SalesStatement.MakeId(TestReporter.PluginId, "2026-02", "CNY");

    public static async Task<SalesMongoFixture> OpenAsync(CancellationToken cancellationToken)
    {
        SalesMongoFixture mongo = SalesMongoFixture.Open();
        await mongo.Db.Plugins.InsertManyAsync(
        [
            new() { Id = TestReporter.PluginId, OwnerSubject = SalesApiHost.Owner, DisplayName = "Sample" },
            new() { Id = OtherPluginId, OwnerSubject = "sub-other", DisplayName = "Other" }
        ], cancellationToken: cancellationToken);
        await mongo.Db.SalesReporters.InsertManyAsync(
            [Reporter("kid-active", SalesReporterStatus.Active), Reporter("kid-revoked", SalesReporterStatus.Revoked)], cancellationToken: cancellationToken);
        await mongo.Db.SalesRates.InsertManyAsync(
            [Rate(1_000, Start.AddDays(-1)), Rate(2_000, DateTime.UtcNow.AddDays(30))], cancellationToken: cancellationToken);

        SalesOrder stamped = SalesTestOrders.Paid("stamped", 5_000, postedAt: Start);
        stamped.Lines[0].StatementId = Settled;
        SalesOrder partStamped = SalesTestOrders.Paid("part-stamped", 2_000, postedAt: Start.AddHours(1));
        partStamped.Lines[0].StatementId = Settled;
        Refund(partStamped, "r1", 300);
        SalesOrder refunded = SalesTestOrders.Paid("refunded", 1_005, postedAt: Start.AddHours(2));
        Refund(refunded, "r1", 7);
        Refund(refunded, "r2", 998);
        SalesOrder voided = SalesTestOrders.Paid("voided", 80_000, postedAt: Start.AddHours(3));
        voided.VoidedAt = Start.AddHours(4);
        voided.VoidedBySubject = SalesApiHost.Moderator;
        voided.VoidReason = "冒名上报";
        SalesOrder foreign = SalesTestOrders.Paid("foreign", 70_000, pluginId: OtherPluginId);
        foreign.Lines[0].StatementId = SalesStatement.MakeId(OtherPluginId, "2026-02", "CNY");
        await mongo.Db.SalesOrders.InsertManyAsync(
        [
            stamped, partStamped, refunded, voided, foreign,
            SalesTestOrders.Paid("open", 3_333, postedAt: Start.AddHours(5)),
            SalesTestOrders.Paid("dollars", 999, "USD", Start.AddHours(6)),
            SalesTestOrders.Paid("foreign-open", 60_000, pluginId: OtherPluginId)
        ], cancellationToken: cancellationToken);

        await mongo.Db.SalesStatements.InsertManyAsync(
        [
            Statement("2026-02", "CNY", SalesStatementStatus.Settled, 700),
            Statement("2026-03", "CNY", SalesStatementStatus.Issued, 500),
            Statement("2026-04", "CNY", SalesStatementStatus.Issued, -80),
            Statement("2026-05", "CNY", SalesStatementStatus.Building, 0),
            Statement("2026-02", "CNY", SalesStatementStatus.Issued, 9_999, OtherPluginId)
        ], cancellationToken: cancellationToken);
        return mongo;
    }

    /// <summary>退一笔,累计数一并跟上。</summary>
    public static void Refund(SalesOrder order, string refundRef, long amountMinor)
    {
        long commission = SalesMath.RefundCommission(order.RefundedMinor, order.RefundedMinor + amountMinor, order.RateBps);
        order.RefundedMinor += amountMinor;
        order.RefundedCommissionMinor += commission;
        order.Lines.Add(new()
        {
            Key = SalesLine.RefundKey(refundRef),
            Kind = SalesLineKind.Refund,
            AmountMinor = -amountMinor,
            CommissionMinor = -commission,
            OccurredAt = order.CreatedAt.AddDays(30),
            PostedAt = order.CreatedAt.AddDays(30),
            KeyId = "0123456789abcdef",
            EventId = $"{refundRef}:refunded"
        });
    }

    private static SalesReporter Reporter(string keyId, string status) =>
        new()
        {
            Id = keyId, PluginId = TestReporter.PluginId, PublicKeySpki = "AAAA", Label = keyId, Status = status,
            AddedAt = Start, AddedBySubject = SalesApiHost.Moderator
        };

    private static SalesRate Rate(int rateBps, DateTime from) =>
        new()
        {
            Id = SalesRate.MakeId(TestReporter.PluginId, from), PluginId = TestReporter.PluginId, RateBps = rateBps,
            EffectiveFrom = from, SetAt = Start, SetBySubject = SalesApiHost.Moderator
        };

    private static SalesStatement Statement(string period, string currency, string status, long commissionMinor, string pluginId = TestReporter.PluginId)
    {
        Assert.IsTrue(SalesPeriod.TryParse(period, out SalesPeriod? parsed));
        return new()
        {
            Id = SalesStatement.MakeId(pluginId, period, currency), PluginId = pluginId, Period = period, Currency = currency,
            PeriodEnd = parsed.End(0), Status = status, OwnerSubject = SalesApiHost.Owner, CommissionMinor = commissionMinor,
            CreatedAt = parsed.End(0).AddHours(2), CreatedBySubject = SalesApiHost.Moderator,
            PaymentRef = status == SalesStatementStatus.Settled ? "PAY-1" : null
        };
    }
}

/// <summary>销售分成的只读查询在真 Mongo 上的样子。需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。</summary>
[TestClass]
public class SalesQueryMongoTests
{
    private const string PluginId = TestReporter.PluginId;

    private static readonly string StatementId = SalesStatement.MakeId(PluginId, "2026-02", "CNY");

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    /// <summary>未结合计:每个币种都等于「没作废、没进单的账行」求和,用的是出单那同一个求和函数。</summary>
    [TestMethod]
    public async Task OpenTotals_EqualTheSumOfTheLines()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);

        IReadOnlyList<SalesOpenTotals> open = await store.GetOpenTotalsAsync([PluginId, SalesTestLedger.OtherPluginId, "example.nope"], Ct);

        Assert.AreEqual($"{SalesTestLedger.OtherPluginId} CNY,{PluginId} CNY,{PluginId} USD",
            string.Join(',', open.Select(o => $"{o.PluginId} {o.Currency}")));
        List<SalesOrder> orders = await mongo.Db.SalesOrders.Find(_ => true).ToListAsync(Ct);
        foreach (SalesOpenTotals totals in open)
        {
            Assert.AreEqual(
                StatementTotals.Sum(orders.Where(o => o.PluginId == totals.PluginId && o.Currency == totals.Currency && o.VoidedAt is null)
                                          .SelectMany(o => o.Lines).Where(l => l.StatementId is null)
                                          .Select(l => new StatementLine(l.Kind, l.AmountMinor, l.CommissionMinor))),
                new StatementTotals(totals.SaleCount, totals.RefundCount, totals.GrossMinor, totals.RefundedMinor, totals.CommissionMinor));
        }
        // 再手算一遍:未结销售 = 退满的那张 + 全新的那张;未结退款还要加上「销售已进单」那张后来退的 300。
        SalesOpenTotals mine = open[1];
        Assert.AreEqual((2, 3, 1_005L + 3_333, 1_005L + 300, 333L - 30),
            (mine.SaleCount, mine.RefundCount, mine.GrossMinor, mine.RefundedMinor, mine.CommissionMinor));
        Assert.IsEmpty(await store.GetOpenTotalsAsync(["example.nope"], Ct));
        Assert.IsEmpty(await store.GetOpenTotalsAsync([], Ct));
    }

    /// <summary>全是退款的未结合计:销售为 0、佣金为负。</summary>
    [TestMethod]
    public async Task OpenTotals_CanBeNegative()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        SalesOrder order = SalesTestOrders.Paid("order-1", 1_000);
        order.Lines[0].StatementId = StatementId;
        SalesTestLedger.Refund(order, "r1", 400);
        await mongo.Db.SalesOrders.InsertOneAsync(order, cancellationToken: Ct);

        Assert.AreEqual(new SalesOpenTotals(PluginId, "CNY", 0, 1, 0, 400, -40),
            Assert.ContainsSingle(await new SalesQueryStore(mongo.Db).GetOpenTotalsAsync([PluginId], Ct)));
    }

    /// <summary>应付只算已出、还没付的;别的插件的不掺进来。</summary>
    [TestMethod]
    public async Task PayableTotals_CountIssuedStatementsOnly()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);

        Assert.AreEqual(new SalesPayableTotals("CNY", 2, 420), Assert.ContainsSingle(await store.GetPayableTotalsAsync(PluginId, Ct)));
        Assert.IsEmpty(await store.GetPayableTotalsAsync("example.nope", Ct));
    }

    [TestMethod]
    public async Task Owner_IsFoundOrNull()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);
        Assert.AreEqual(SalesApiHost.Owner, await store.FindOwnerAsync(PluginId, Ct));
        Assert.IsNull(await store.FindOwnerAsync("example.nope", Ct));
    }

    [TestMethod]
    public async Task Orders_FilterByOpen()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);

        Assert.AreEqual("dollars open voided refunded part-stamped stamped", await RefsAsync(null));
        Assert.AreEqual("dollars open refunded part-stamped", await RefsAsync(true));
        Assert.AreEqual("voided stamped", await RefsAsync(false));

        async Task<string> RefsAsync(bool? open)
        {
            SalesPage<SalesOrder> page = await store.ListOrdersAsync(PluginId, open, 0, 100, Ct);
            Assert.AreEqual(page.Total, page.Items.Count);
            return string.Join(' ', page.Items.Select(o => o.OrderRef));
        }
    }

    /// <summary>入账时间全都一样时,一页页翻过去也必须每张恰好出现一次。</summary>
    [TestMethod]
    public async Task Orders_PagingCoversEverythingOnce()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        await mongo.Db.SalesOrders.InsertManyAsync(Enumerable.Range(0, 25).Select(i => SalesTestOrders.Paid($"order-{i:D2}")), cancellationToken: Ct);
        SalesQueryStore store = new(mongo.Db);

        List<string> seen = [];
        foreach ((int skip, int expected) in ((int, int)[])[(0, 10), (10, 10), (20, 5), (30, 0), (int.MaxValue, 0)])
        {
            SalesPage<SalesOrder> page = await store.ListOrdersAsync(PluginId, null, skip, 10, Ct);
            Assert.AreEqual(25, page.Total, "总条数与翻到哪一页无关");
            Assert.HasCount(expected, page.Items);
            seen.AddRange(page.Items.Select(o => o.OrderRef));
        }
        Assert.HasCount(25, seen.Distinct().ToList());
    }

    [TestMethod]
    public async Task Statements_NewestPeriodFirst_OwnPluginOnly()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);

        SalesPage<SalesStatement> all = await store.ListStatementsAsync(PluginId, 0, 100, Ct);
        Assert.AreEqual("2026-05 2026-04 2026-03 2026-02", string.Join(' ', all.Items.Select(s => s.Period)));
        Assert.AreEqual(4, all.Total);
        SalesPage<SalesStatement> second = await store.ListStatementsAsync(PluginId, 1, 2, Ct);
        Assert.AreEqual("2026-04 2026-03", string.Join(' ', second.Items.Select(s => s.Period)));
        Assert.AreEqual(4, second.Total);
        Assert.AreEqual(DateTimeKind.Utc, all.Items[0].PeriodEnd.Kind);

        Assert.AreEqual(StatementId, (await store.FindStatementAsync(PluginId, StatementId, Ct))!.Id);
        Assert.IsNull(await store.FindStatementAsync(PluginId, SalesStatement.MakeId(SalesTestLedger.OtherPluginId, "2026-02", "CNY"), Ct),
            "别的插件的结算单不能从自己这里查到");
        Assert.IsNull(await store.FindStatementAsync(PluginId, "nope", Ct));
    }

    /// <summary>结算单的账行:只有盖了这张单的行 —— 同一张订单上后来的退款不算。</summary>
    [TestMethod]
    public async Task StatementLines_AreExactlyTheStampedOnes()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);

        SalesPage<SalesBookedLine> page = await store.ListStatementLinesAsync(PluginId, StatementId, 0, 100, Ct);

        Assert.AreEqual(2, page.Total);
        Assert.AreEqual("stamped sale,part-stamped sale", string.Join(',', page.Items.Select(l => $"{l.OrderRef} {l.Line.Key}")));
        Assert.AreEqual(new(2026, 2, 10, 8, 0, 0, 123, DateTimeKind.Utc), page.Items[0].Line.PostedAt);
        Assert.AreEqual(DateTimeKind.Utc, page.Items[0].Line.PostedAt.Kind, "绕开类映射的话,这里会读成本地时间");
        Assert.AreEqual(DateTimeKind.Utc, page.Items[0].Line.OccurredAt.Kind);
        Assert.AreEqual((1_000, "pro-yearly"), (page.Items[0].RateBps, page.Items[0].Sku));

        SalesBookedLine second = Assert.ContainsSingle((await store.ListStatementLinesAsync(PluginId, StatementId, 1, 1, Ct)).Items);
        Assert.AreEqual("part-stamped", second.OrderRef);
        Assert.AreEqual(0, (await store.ListStatementLinesAsync(SalesTestLedger.OtherPluginId, StatementId, 0, 100, Ct)).Total,
            "拿别的插件的编号来也查不到");
        Assert.AreEqual(0, (await store.ListStatementLinesAsync(PluginId, "nope", 0, 100, Ct)).Total);
    }

    [TestMethod]
    public async Task Reporters_OldestFirst_OwnPluginOnly()
    {
        await using SalesMongoFixture mongo = await SalesTestLedger.OpenAsync(Ct);
        SalesQueryStore store = new(mongo.Db);
        Assert.AreEqual("kid-active kid-revoked", string.Join(' ', (await store.GetReportersAsync(PluginId, Ct)).Select(r => r.Id)));
        Assert.IsEmpty(await store.GetReportersAsync(SalesTestLedger.OtherPluginId, Ct));
    }
}
