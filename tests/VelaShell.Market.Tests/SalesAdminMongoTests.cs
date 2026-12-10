using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 销售分成的管理操作在真 Mongo 上的样子。需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。
/// </summary>
[TestClass]
public class SalesAdminMongoTests
{
    private const string PluginId = TestReporter.PluginId;
    private const string OtherPluginId = "example.other-plugin";
    private const string Actor = "sub-mod";

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 8, 0, 0, 123, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 上报公钥 ----

    /// <summary>登记一把,用它签的上报就能入账。</summary>
    [TestMethod]
    public async Task AddReporter_MakesItsReportsAccepted()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = new();
        Assert.AreEqual(SalesReportCode.KeyUnknown, (await rig.ReportAsync(reporter, TestReporter.Paid(), Ct)).Code);

        SalesAdminResult<SalesReporter> added = await rig.AddAsync(Pem(reporter), Ct, label: "  收款服务器  ");

        Assert.AreEqual(200, added.StatusCode, added.Error);
        SalesReporter stored = await rig.Mongo.Db.SalesReporters.Find(_ => true).SingleAsync(Ct);
        Assert.AreEqual(reporter.Key.KeyId, stored.Id);
        Assert.AreEqual(PluginId, stored.PluginId);
        Assert.AreEqual(reporter.Key.PublicKeySpki, stored.PublicKeySpki);
        Assert.AreEqual("收款服务器", stored.Label);
        Assert.AreEqual(SalesReporterStatus.Active, stored.Status);
        Assert.AreEqual(Start.UtcDateTime, stored.AddedAt);
        Assert.AreEqual(Actor, stored.AddedBySubject);
        Assert.IsNull(stored.RevokedAt);
        Assert.AreEqual(SalesReportCode.Recorded, (await rig.ReportAsync(reporter, TestReporter.Paid(), Ct)).Code);
    }

    [TestMethod]
    public async Task AddReporter_UnknownPlugin_Is404()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        Assert.AreEqual(404, (await rig.AddAsync(NewPem(), Ct, "example.nope")).StatusCode);
        Assert.AreEqual(0, await rig.CountReportersAsync(Ct));
    }

    /// <summary>
    /// 没有已经生效的比例就不许登记:登记之后上报就会入账,而订单的比例是入账那一刻定死的。
    /// 只约了将来的也不行;到点那一刻起才行。
    /// </summary>
    [TestMethod]
    public async Task AddReporter_WithoutAnEffectiveRate_Is409()
    {
        await using Rig rig = await Rig.OpenAsync(Ct, withRates: false);
        string pem = NewPem();
        DateTimeOffset at = DateTimeOffset.FromUnixTimeSeconds(Start.AddHours(1).ToUnixTimeSeconds());
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(OtherPluginId, 1_000, null, null, Actor, Ct)).StatusCode);

        await RefusedAsync("一条都没有,别的插件的不算");
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 1_000, at.ToUnixTimeSeconds(), null, Actor, Ct)).StatusCode);
        await RefusedAsync("只有将来的");
        rig.Clock.Now = at.AddMilliseconds(-1);
        await RefusedAsync("还差一毫秒");
        rig.Clock.Now = at;
        Assert.AreEqual(200, (await rig.AddAsync(pem, Ct)).StatusCode);

        async Task RefusedAsync(string when)
        {
            SalesAdminResult<SalesReporter> refused = await rig.AddAsync(pem, Ct);
            Assert.AreEqual(409, refused.StatusCode, when);
            Assert.IsNull(refused.Value, when);
            StringAssert.Contains(refused.Error, "请先设", when);
            Assert.AreEqual(0, await rig.CountReportersAsync(Ct), when);
        }
    }

    /// <summary>明确设成 0 = 说好了不分成,放行。</summary>
    [TestMethod]
    public async Task AddReporter_WithAnExplicitZeroRate_Works()
    {
        await using Rig rig = await Rig.OpenAsync(Ct, withRates: false);
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 0, null, null, Actor, Ct)).StatusCode);

        using TestReporter reporter = await rig.ReporterAsync(Ct);
        Assert.AreEqual(SalesReportCode.Recorded, (await rig.ReportAsync(reporter, TestReporter.Paid(), Ct)).Code);
        Assert.AreEqual(0, (await rig.OrderAsync("order-1", Ct)).RateBps);
    }

    /// <summary>
    /// 登记的请求断在写库途中(审核员关了页面):该复核的照样复核,该留的日志照样留。
    /// 赶上别人同时登记,超出上限的那一把照样撤回。
    /// </summary>
    [TestMethod]
    [DataRow(false, 200)]
    [DataRow(true, 409)]
    public async Task AddReporter_RequestAbortedMidway_IsStillFinished(bool rival, int expected)
    {
        using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using TestReporter rivalKey = new();
        Action? onInsert = null;
        await using Rig rig = await Rig.OpenAsync(Ct, configure: settings => settings.ClusterConfigurator = cluster =>
            cluster.Subscribe<CommandStartedEvent>(started =>
            {
                if (started.CommandName == "insert" && started.Command["insert"] == "sales.reporters")
                {
                    Interlocked.Exchange(ref onInsert, null)?.Invoke();
                }
            }));
        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual(200, (await rig.AddAsync(NewPem(), Ct)).StatusCode);
        }
        using TestReporter reporter = new();
        onInsert = () =>
        {
            if (rival)
            {
                rig.Mongo.Db.SalesReporters.InsertOne(rivalKey.Registration(), cancellationToken: CancellationToken.None);
            }
            request.Cancel();
        };

        SalesAdminResult<SalesReporter> added = await rig.AddAsync(Pem(reporter), request.Token);

        Assert.IsTrue(request.IsCancellationRequested, "前提:真的断在半路了");
        Assert.AreEqual(expected, added.StatusCode, added.Error);
        Assert.AreEqual(4, await rig.CountReportersAsync(Ct));
        Assert.AreEqual(!rival, rig.Log.Text.Contains(reporter.Key.KeyId), rig.Log.Text);
    }

    /// <summary>换钥要留重叠期,所以一个插件可以有几把;但第五把要拒,吊销一把之后才腾得出位置。</summary>
    [TestMethod]
    public async Task AddReporter_TheFifthActiveKey_IsRefused()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        string first = "";
        for (int i = 0; i < SalesAdminService.MaxActiveReporters; i++)
        {
            SalesAdminResult<SalesReporter> added = await rig.AddAsync(NewPem(), Ct);
            Assert.AreEqual(200, added.StatusCode, added.Error);
            first = first.Length == 0 ? added.Value!.Id : first;
        }
        Assert.AreEqual(4, await rig.CountReportersAsync(Ct));

        SalesAdminResult<SalesReporter> fifth = await rig.AddAsync(NewPem(), Ct);
        Assert.AreEqual(409, fifth.StatusCode);
        Assert.IsNull(fifth.Value);
        Assert.AreEqual(4, await rig.CountReportersAsync(Ct), "被拒的那把不许留在库里");
        Assert.AreEqual(200, (await rig.AddAsync(NewPem(), Ct, OtherPluginId)).StatusCode, "上限是每个插件各算各的");

        Assert.AreEqual(200, (await rig.Admin.RevokeReporterAsync(PluginId, first, "换钥", Actor, Ct)).StatusCode);
        Assert.AreEqual(200, (await rig.AddAsync(NewPem(), Ct)).StatusCode, "吊销的不占位置");
    }

    /// <summary>几个人同时登记也超不过上限,而且「成功」的应答与库里的一一对应。</summary>
    [TestMethod]
    public async Task AddReporter_ManyAtOnce_NeverExceedTheLimit()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual(200, (await rig.AddAsync(NewPem(), Ct)).StatusCode);
        }

        SalesAdminResult<SalesReporter>[] results = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => Task.Run(() => rig.AddAsync(NewPem(), Ct))));

        long active = await rig.CountReportersAsync(Ct);
        Assert.IsLessThanOrEqualTo(4, active);
        Assert.AreEqual(active, 3 + results.Count(r => r.StatusCode == 200));
        Assert.IsTrue(results.All(r => r.StatusCode is 200 or 409));
    }

    [TestMethod]
    public async Task AddReporter_SameKeyTwice_Is409()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        string pem = NewPem();
        SalesAdminResult<SalesReporter> first = await rig.AddAsync(pem, Ct, label: "第一次");
        Assert.AreEqual(200, first.StatusCode);

        Assert.AreEqual(409, (await rig.AddAsync(pem, Ct, label: "第二次")).StatusCode);
        Assert.AreEqual(409, (await rig.AddAsync(pem, Ct, OtherPluginId)).StatusCode, "一把公钥不能给两个插件用");
        // 吊销之后再登记等于悄悄恢复,同样不行。
        await rig.Admin.RevokeReporterAsync(PluginId, first.Value!.Id, "泄露", Actor, Ct);
        Assert.AreEqual(409, (await rig.AddAsync(pem, Ct)).StatusCode);
        Assert.AreEqual(409, (await rig.AddAsync(pem, Ct, OtherPluginId)).StatusCode);

        SalesReporter stored = await rig.Mongo.Db.SalesReporters.Find(_ => true).SingleAsync(Ct);
        Assert.AreEqual("第一次", stored.Label);
        Assert.AreEqual(PluginId, stored.PluginId);
        Assert.AreEqual(SalesReporterStatus.Revoked, stored.Status);
    }

    [TestMethod]
    public async Task RevokeReporter_StopsItsReports_AndRecordsWho()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = new();
        await rig.AddAsync(Pem(reporter), Ct);
        Assert.AreEqual(SalesReportCode.Recorded, (await rig.ReportAsync(reporter, TestReporter.Paid(), Ct)).Code);
        string booked = await rig.RawAsync("sales.orders", Ct);

        Assert.AreEqual(404, (await rig.Admin.RevokeReporterAsync(OtherPluginId, reporter.Key.KeyId, "x", Actor, Ct)).StatusCode,
            "别的插件名下的钥不能从这里吊销");
        Assert.AreEqual(404, (await rig.Admin.RevokeReporterAsync(PluginId, "0000000000000000", "x", Actor, Ct)).StatusCode);
        Assert.AreEqual(SalesReportCode.Duplicate, (await rig.ReportAsync(reporter, TestReporter.Paid(), Ct)).Code);

        rig.Clock.Now = Start.AddMinutes(1);
        Assert.AreEqual(200, (await rig.Admin.RevokeReporterAsync(PluginId, reporter.Key.KeyId, " 私钥泄露 ", Actor, Ct)).StatusCode);
        rig.Clock.Now = Start.AddMinutes(2);
        Assert.AreEqual(409, (await rig.Admin.RevokeReporterAsync(PluginId, reporter.Key.KeyId, "再来一次", "sub-mod-2", Ct)).StatusCode);

        SalesReporter stored = await rig.Mongo.Db.SalesReporters.Find(_ => true).SingleAsync(Ct);
        Assert.AreEqual(SalesReporterStatus.Revoked, stored.Status);
        Assert.AreEqual(Start.AddMinutes(1).UtcDateTime, stored.RevokedAt);
        Assert.AreEqual(Actor, stored.RevokedBySubject);
        Assert.AreEqual("私钥泄露", stored.RevokeReason);
        Assert.AreEqual(SalesReportCode.KeyRevoked, (await rig.ReportAsync(reporter, TestReporter.Refunded(), Ct)).Code);
        Assert.AreEqual(booked, await rig.RawAsync("sales.orders", Ct), "吊销不动以前记的账");
    }

    // ---- 分成比例 ----

    [TestMethod]
    public async Task AddRate_WithoutATime_TakesEffectNow()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid("before", 1_000), Ct);

        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 1_234, null, "  首次  ", Actor, Ct)).StatusCode);
        await rig.ReportAsync(reporter, TestReporter.Paid("after", 1_000), Ct);

        SalesRate stored = await rig.Mongo.Db.SalesRates.Find(r => r.SetBySubject == Actor).SingleAsync(Ct);
        Assert.AreEqual($"{PluginId}:{Start.ToUnixTimeSeconds()}", stored.Id);
        Assert.AreEqual(1_234, stored.RateBps);
        Assert.AreEqual(Start.UtcDateTime, stored.EffectiveFrom);
        Assert.AreEqual(Start.UtcDateTime, stored.SetAt);
        Assert.AreEqual(Actor, stored.SetBySubject);
        Assert.AreEqual("首次", stored.Note);
        Assert.AreEqual(0, (await rig.OrderAsync("before", Ct)).RateBps, "已经入账的订单不跟着变");
        Assert.AreEqual(123, (await rig.OrderAsync("after", Ct)).CommissionMinor);
    }

    /// <summary>约好的比例到点才生效;到点那一刻本身就算。</summary>
    [TestMethod]
    public async Task AddRate_InTheFuture_WaitsForItsMoment()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        long at = Start.AddHours(1).ToUnixTimeSeconds();
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 1_000, null, null, Actor, Ct)).StatusCode);
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 2_000, at, null, Actor, Ct)).StatusCode);

        rig.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(at).AddMilliseconds(-1);
        await rig.ReportAsync(reporter, TestReporter.Paid("order-1"), Ct);
        rig.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(at);
        await rig.ReportAsync(reporter, TestReporter.Paid("order-2"), Ct);

        Assert.AreEqual(1_000, (await rig.OrderAsync("order-1", Ct)).RateBps);
        Assert.AreEqual(2_000, (await rig.OrderAsync("order-2", Ct)).RateBps);
    }

    /// <summary>同一刻只能有一条,先设的那条原样不动 —— 比例只增不改。</summary>
    [TestMethod]
    public async Task AddRate_SameMomentTwice_Is409()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        long at = Start.AddHours(1).ToUnixTimeSeconds();
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 1_000, at, null, Actor, Ct)).StatusCode);
        string before = await rig.RawAsync("sales.rates", Ct);

        Assert.AreEqual(409, (await rig.Admin.AddRateAsync(PluginId, 2_000, at, null, "sub-mod-2", Ct)).StatusCode);
        Assert.AreEqual(before, await rig.RawAsync("sales.rates", Ct));

        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(OtherPluginId, 2_000, at, null, Actor, Ct)).StatusCode, "别的插件不受影响");
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 2_000, at + 1, null, Actor, Ct)).StatusCode, "晚一秒就可以");
        Assert.AreEqual(200, (await rig.Admin.AddRateAsync(PluginId, 3_000, null, null, Actor, Ct)).StatusCode);
        Assert.AreEqual(409, (await rig.Admin.AddRateAsync(PluginId, 3_001, null, null, Actor, Ct)).StatusCode, "「立即」也是同一秒");
    }

    [TestMethod]
    public async Task AddRate_UnknownPlugin_Is404()
    {
        await using Rig rig = await Rig.OpenAsync(Ct, withRates: false);
        Assert.AreEqual(404, (await rig.Admin.AddRateAsync("example.nope", 1_000, null, null, Actor, Ct)).StatusCode);
        Assert.AreEqual(0, await rig.Mongo.Db.SalesRates.CountDocumentsAsync(_ => true, cancellationToken: Ct));
    }

    // ---- 作废 ----

    [TestMethod]
    public async Task VoidOrder_RecordsWho_AndRefusesEverythingAfter()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid(amountMinor: 1_000), Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid("order-2"), Ct);
        SalesOrder before = await rig.OrderAsync("order-1", Ct);
        string untouched = (await rig.OrderAsync("order-2", Ct)).ToJson();

        rig.Clock.Now = Start.AddMinutes(1);
        Assert.AreEqual(200, (await rig.Admin.VoidOrderAsync(PluginId, "order-1", " 冒名上报 ", Actor, Ct)).StatusCode);

        SalesOrder voided = await rig.OrderAsync("order-1", Ct);
        Assert.AreEqual(Start.AddMinutes(1).UtcDateTime, voided.VoidedAt);
        Assert.AreEqual(Actor, voided.VoidedBySubject);
        Assert.AreEqual("冒名上报", voided.VoidReason);
        before.VoidedAt = voided.VoidedAt;
        before.VoidedBySubject = voided.VoidedBySubject;
        before.VoidReason = voided.VoidReason;
        Assert.AreEqual(before.ToJson(), voided.ToJson(), "除了作废的三个字段,别的一概不动");
        Assert.AreEqual(untouched, (await rig.OrderAsync("order-2", Ct)).ToJson());

        string after = voided.ToJson();
        Assert.AreEqual(409, (await rig.Admin.VoidOrderAsync(PluginId, "order-1", "再来一次", "sub-mod-2", Ct)).StatusCode);
        Assert.AreEqual(SalesReportCode.OrderVoided, (await rig.ReportAsync(reporter, TestReporter.Paid(amountMinor: 1_000), Ct)).Code);
        Assert.AreEqual(SalesReportCode.OrderVoided, (await rig.ReportAsync(reporter, TestReporter.Refunded("refund-1", 1), Ct)).Code);
        Assert.AreEqual(after, (await rig.OrderAsync("order-1", Ct)).ToJson());
    }

    /// <summary>只要有一行进了结算单就不能作废 —— 哪怕其余的行还没进。</summary>
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task VoidOrder_AlreadyInAStatement_Is409(bool saleStamped, bool refundStamped)
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid(amountMinor: 1_000), Ct);
        await rig.ReportAsync(reporter, TestReporter.Refunded("refund-1", 300), Ct);
        await rig.StampAsync("order-1", (line, _) => line.Kind == SalesLineKind.Sale ? saleStamped : refundStamped, Ct);
        string before = await rig.RawAsync("sales.orders", Ct);

        Assert.AreEqual(409, (await rig.Admin.VoidOrderAsync(PluginId, "order-1", "测试", Actor, Ct)).StatusCode);
        Assert.AreEqual(before, await rig.RawAsync("sales.orders", Ct));
    }

    /// <summary>退过款、但一行都没进单的订单照样可以作废。</summary>
    [TestMethod]
    public async Task VoidOrder_WithRefundsButNothingStamped_Works()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid(amountMinor: 1_000), Ct);
        await rig.ReportAsync(reporter, TestReporter.Refunded("refund-1", 300), Ct);

        Assert.AreEqual(200, (await rig.Admin.VoidOrderAsync(PluginId, "order-1", "测试", Actor, Ct)).StatusCode);
    }

    [TestMethod]
    public async Task VoidOrder_UnknownOrOfAnotherPlugin_Is404()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid(), Ct);
        string before = await rig.RawAsync("sales.orders", Ct);

        Assert.AreEqual(404, (await rig.Admin.VoidOrderAsync(PluginId, "order-9", "测试", Actor, Ct)).StatusCode);
        Assert.AreEqual(404, (await rig.Admin.VoidOrderAsync(OtherPluginId, "order-1", "测试", Actor, Ct)).StatusCode);
        Assert.AreEqual(404, (await rig.Admin.VoidOrderAsync(PluginId, "ORDER-1", "测试", Actor, Ct)).StatusCode, "订单号区分大小写");
        Assert.AreEqual(before, await rig.RawAsync("sales.orders", Ct));
    }

    // ---- 一览 ----

    /// <summary>有钥或有比例的才列出来;未结的合计要与账行求和一致,已进单与作废的不算。</summary>
    [TestMethod]
    public async Task Overview_ListsPluginsThatTakePart()
    {
        await using Rig rig = await Rig.OpenAsync(Ct, withRates: false);
        Assert.IsEmpty(await rig.Admin.ListPluginsAsync(Ct));
        await rig.SetZeroRateAsync(PluginId, Ct);

        using TestReporter reporter = await rig.ReporterAsync(Ct);
        string extra = (await rig.AddAsync(NewPem(), Ct)).Value!.Id;
        await rig.Admin.RevokeReporterAsync(PluginId, extra, "换钥", Actor, Ct);
        await rig.Admin.AddRateAsync(PluginId, 3_333, null, null, Actor, Ct);
        await rig.Admin.AddRateAsync(PluginId, 5_000, Start.AddDays(2).ToUnixTimeSeconds(), null, Actor, Ct);
        await rig.Admin.AddRateAsync(PluginId, 4_000, Start.AddDays(1).ToUnixTimeSeconds(), null, Actor, Ct);
        await rig.Admin.AddRateAsync(OtherPluginId, 100, Start.AddDays(3).ToUnixTimeSeconds(), null, Actor, Ct);
        // 两个币种;一张退过两次;一张销售已进单、退款没进;一张作废。
        await rig.ReportAsync(reporter, TestReporter.Paid("a", 1_001), Ct);
        await rig.ReportAsync(reporter, TestReporter.Refunded("r1", 100, "a"), Ct);
        await rig.ReportAsync(reporter, TestReporter.Refunded("r2", 7, "a"), Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid("b", 2_000), Ct);
        await rig.ReportAsync(reporter, TestReporter.Refunded("r1", 500, "b"), Ct);
        await rig.StampAsync("b", (line, _) => line.Kind == SalesLineKind.Sale, Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid("c", 999, "USD"), Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid("d", 50_000), Ct);
        await rig.Admin.VoidOrderAsync(PluginId, "d", "测试", Actor, Ct);

        IReadOnlyList<SalesPluginOverview> plugins = await rig.Admin.ListPluginsAsync(Ct);

        Assert.AreEqual($"{OtherPluginId} {PluginId}", string.Join(' ', plugins.Select(p => p.PluginId)));
        Assert.IsNull(plugins[0].RateBps, "只约了将来的,现在等于没设,不能显示成 0");
        Assert.AreEqual(new RatePoint(new(2026, 3, 4, 8, 0, 0, DateTimeKind.Utc), 100), plugins[0].NextRate);
        Assert.AreEqual((0, 0), (plugins[0].ActiveReporters, plugins[0].TotalReporters));
        Assert.IsEmpty(plugins[0].Open);

        SalesPluginOverview mine = plugins[1];
        Assert.AreEqual("Sample", mine.Plugin!.DisplayName);
        Assert.AreEqual(3_333, mine.RateBps);
        Assert.AreEqual(4_000, mine.NextRate!.Value.RateBps, "接下来最先生效的那条,不是最后设的那条");
        Assert.AreEqual((1, 2), (mine.ActiveReporters, mine.TotalReporters));
        Assert.AreEqual("CNY USD", string.Join(' ', mine.Open.Select(o => o.Currency)));
        await rig.AssertOpenTotalsMatchTheLinesAsync(mine.Open, Ct);
        Assert.AreEqual((1, 3, 1_001L, 607L), (mine.Open[0].SaleCount, mine.Open[0].RefundCount, mine.Open[0].GrossMinor, mine.Open[0].RefundedMinor));
    }

    /// <summary>刚登记、还没有任何销售的插件,以及插件条目已经没了的,都照样列出来。</summary>
    [TestMethod]
    public async Task Overview_CopesWithNoSalesAndMissingPlugins()
    {
        await using Rig rig = await Rig.OpenAsync(Ct, withRates: false);
        await rig.SetZeroRateAsync(PluginId, Ct);
        await rig.AddAsync(NewPem(), Ct);
        await rig.Mongo.Db.Plugins.DeleteManyAsync(_ => true, Ct);

        SalesPluginOverview only = Assert.ContainsSingle(await rig.Admin.ListPluginsAsync(Ct));
        Assert.IsNull(only.Plugin);
        Assert.AreEqual(0, only.RateBps, "明确设成 0 的就是 0,不是「没设」");
        Assert.IsEmpty(only.Open);
        Assert.IsNull(only.NextRate);
    }

    // ---- 留痕 ----

    /// <summary>每个动作都留一条日志:谁、对哪个插件、改成了什么。公钥全文不进日志;没做成的不记。</summary>
    [TestMethod]
    public async Task EveryAction_LeavesATrace()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        using TestReporter reporter = await rig.ReporterAsync(Ct);
        await rig.Admin.AddRateAsync(PluginId, 1_234, null, "试行", Actor, Ct);
        await rig.ReportAsync(reporter, TestReporter.Paid(), Ct);
        await rig.Admin.VoidOrderAsync(PluginId, "order-1", "冒名上报", Actor, Ct);
        await rig.Admin.RevokeReporterAsync(PluginId, reporter.Key.KeyId, "私钥泄露", Actor, Ct);
        string[] entries = rig.Log.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.HasCount(4, entries);
        Assert.IsTrue(entries.All(e => e.Contains(Actor) && e.Contains(PluginId)), rig.Log.Text);
        StringAssert.Contains(entries[0], reporter.Key.KeyId);
        StringAssert.Contains(entries[1], "1234");
        StringAssert.Contains(entries[1], "2026-03-01T08:00:00");
        StringAssert.Contains(entries[2], "order-1");
        StringAssert.Contains(entries[2], "冒名上报");
        StringAssert.Contains(entries[3], "私钥泄露");
        Assert.DoesNotContain(reporter.Key.PublicKeySpki[..32], rig.Log.Text);

        await rig.Admin.RevokeReporterAsync(PluginId, reporter.Key.KeyId, "再来一次", Actor, Ct);
        await rig.Admin.VoidOrderAsync(PluginId, "order-1", "再来一次", Actor, Ct);
        await rig.Admin.AddRateAsync(PluginId, 1, null, null, Actor, Ct);
        Assert.HasCount(4, rig.Log.Text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    // ---- 工具 ----

    private static string NewPem()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportSubjectPublicKeyInfoPem();
    }

    private static string Pem(TestReporter reporter) =>
        PemEncoding.WriteString("PUBLIC KEY", Convert.FromBase64String(reporter.Key.PublicKeySpki));

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SalesLedgerStore _ledger;

        private Rig(SalesMongoFixture mongo)
        {
            Mongo = mongo;
            _ledger = new(mongo.Db);
            Admin = new(mongo.Db, _ledger, new SalesQueryStore(mongo.Db), Clock, Log);
        }

        public SalesMongoFixture Mongo { get; }

        public SalesClock Clock { get; } = new(Start);

        public SalesLogCapture<SalesAudit> Log { get; } = new();

        public SalesAdminService Admin { get; }

        /// <param name="cancellationToken">取消。</param>
        /// <param name="withRates">先给两个插件各设一条 0 的比例 —— 没有比例就登记不了公钥。</param>
        /// <param name="configure">要改的客户端设置。</param>
        public static async Task<Rig> OpenAsync(
            CancellationToken cancellationToken, bool withRates = true, Action<MongoClientSettings>? configure = null)
        {
            Rig rig = new(SalesMongoFixture.Open(configure));
            await rig.Mongo.Db.Plugins.InsertManyAsync(
            [
                new() { Id = PluginId, OwnerSubject = "sub-owner", DisplayName = "Sample" },
                new() { Id = OtherPluginId, OwnerSubject = "sub-other", DisplayName = "Other" },
                new() { Id = "example.free-plugin", OwnerSubject = "sub-other", DisplayName = "Free" }
            ], cancellationToken: cancellationToken);
            if (withRates)
            {
                await rig.SetZeroRateAsync(PluginId, cancellationToken);
                await rig.SetZeroRateAsync(OtherPluginId, cancellationToken);
            }
            return rig;
        }

        /// <summary>直接放进库里一条早就生效的 0,不经过服务,也就不留日志。</summary>
        public Task SetZeroRateAsync(string pluginId, CancellationToken cancellationToken)
        {
            DateTime at = Start.AddDays(-1).UtcDateTime;
            return Mongo.Db.SalesRates.InsertOneAsync(
                new() { Id = SalesRate.MakeId(pluginId, at), PluginId = pluginId, EffectiveFrom = at, SetAt = at, SetBySubject = "sub-seed" },
                cancellationToken: cancellationToken);
        }

        public Task<SalesAdminResult<SalesReporter>> AddAsync(
            string pem, CancellationToken cancellationToken, string pluginId = PluginId, string label = "收款服务器") =>
            Admin.AddReporterAsync(pluginId, label, pem, Actor, cancellationToken);

        /// <summary>一个登记好的上报方。</summary>
        public async Task<TestReporter> ReporterAsync(CancellationToken cancellationToken)
        {
            TestReporter reporter = new();
            SalesAdminResult<SalesReporter> added = await AddAsync(Pem(reporter), cancellationToken);
            Assert.AreEqual(200, added.StatusCode, added.Error);
            return reporter;
        }

        public Task<SalesReportResult> ReportAsync(TestReporter reporter, byte[] body, CancellationToken cancellationToken) =>
            new SalesReportService(_ledger, Microsoft.Extensions.Options.Options.Create(new SalesOptions { Enabled = true }), NullLogger<SalesReportService>.Instance)
                .HandleAsync(PluginId, reporter.Credentials(body, Clock.Now), body, Clock.Now, cancellationToken);

        public Task<SalesOrder> OrderAsync(string orderRef, CancellationToken cancellationToken) =>
            Mongo.Db.SalesOrders.Find(o => o.Id == SalesOrder.MakeId(PluginId, orderRef)).SingleAsync(cancellationToken);

        public Task<long> CountReportersAsync(CancellationToken cancellationToken) =>
            Mongo.Db.SalesReporters.CountDocumentsAsync(r => r.PluginId == PluginId, cancellationToken: cancellationToken);

        /// <summary>整个集合的原样。</summary>
        public async Task<string> RawAsync(string collection, CancellationToken cancellationToken) =>
            (await Mongo.Db.Database.GetCollection<BsonDocument>(collection).Find(_ => true).SortBy(d => d["_id"]).ToListAsync(cancellationToken)).ToJson();

        /// <summary>给一张订单里符合条件的行盖上结算单号。</summary>
        public async Task StampAsync(string orderRef, Func<SalesLine, int, bool> which, CancellationToken cancellationToken)
        {
            SalesOrder order = await OrderAsync(orderRef, cancellationToken);
            foreach (SalesLine line in order.Lines.Where(which))
            {
                line.StatementId = SalesStatement.MakeId(PluginId, "2026-02", order.Currency);
            }
            await Mongo.Db.SalesOrders.ReplaceOneAsync(o => o.Id == order.Id, order, cancellationToken: cancellationToken);
        }

        /// <summary>拿出单用的那个求和函数,对着库里的账行再算一遍。</summary>
        public async Task AssertOpenTotalsMatchTheLinesAsync(IReadOnlyList<SalesOpenTotals> open, CancellationToken cancellationToken)
        {
            List<SalesOrder> orders = await Mongo.Db.SalesOrders.Find(o => o.PluginId == PluginId && o.VoidedAt == null).ToListAsync(cancellationToken);
            foreach (SalesOpenTotals totals in open)
            {
                StatementTotals expected = StatementTotals.Sum(
                    orders.Where(o => o.Currency == totals.Currency).SelectMany(o => o.Lines).Where(l => l.StatementId is null)
                          .Select(l => new StatementLine(l.Kind, l.AmountMinor, l.CommissionMinor)));
                Assert.AreEqual(expected,
                    new StatementTotals(totals.SaleCount, totals.RefundCount, totals.GrossMinor, totals.RefundedMinor, totals.CommissionMinor));
            }
        }

        public ValueTask DisposeAsync() => Mongo.DisposeAsync();
    }
}
