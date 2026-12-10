using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// 结算单在真 Mongo 上的出单、重跑、并发与不可变。需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。
///
/// 账一律经真的上报服务记进来,只有「市场时钟」由用例给 —— 账期就是靠它分的。
/// </summary>
[TestClass]
public class SalesStatementMongoTests
{
    private const string PluginId = TestReporter.PluginId;
    private const string OtherPluginId = "example.other-plugin";
    private const string JanuaryId = $"{PluginId}:2026-01:CNY";
    private const string FebruaryId = $"{PluginId}:2026-02:CNY";

    private static readonly SalesPeriod January = Period("2026-01");
    private static readonly SalesPeriod February = Period("2026-02");

    /// <summary>一月账期结束(默认按 UTC 切月)。</summary>
    private static readonly DateTimeOffset JanuaryEnd = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>一月、二月各自可以出单的时候。</summary>
    private static readonly DateTimeOffset AfterJanuary = JanuaryEnd.AddHours(2);
    private static readonly DateTimeOffset AfterFebruary = new(2026, 3, 1, 2, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 出单 ----

    /// <summary>
    /// 一个月该有的都来一遍:月末最后一毫秒、下个月第一刻、当月退款、下月退款、作废的、另一个币种、另一个插件。
    /// 数字是手算的(比例 33.33%)。
    /// </summary>
    [TestMethod]
    public async Task Issue_CollectsExactlyTheLinesBeforeThePeriodEnd()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct);

        Assert.IsNull(result.NotBefore);
        Assert.IsEmpty(result.Failures);
        Assert.AreEqual($"{OtherPluginId}:2026-01:CNY {JanuaryId} {PluginId}:2026-01:USD", string.Join(' ', result.Completed));
        Assert.AreEqual(string.Join(' ', result.Completed), string.Join(' ', result.Statements.Select(s => s.Id)));

        SalesStatement january = await rig.StatementAsync(JanuaryId, Ct);
        AssertTotals(january, sales: 2, refunds: 1, gross: 1_777, refunded: 300, commission: 492);
        Assert.AreEqual(SalesStatementStatus.Issued, january.Status);
        Assert.AreEqual(PluginId, january.PluginId);
        Assert.AreEqual("2026-01", january.Period);
        Assert.AreEqual("CNY", january.Currency);
        Assert.AreEqual(JanuaryEnd.UtcDateTime, january.PeriodEnd);
        Assert.AreEqual("sub-owner", january.OwnerSubject);
        Assert.AreEqual("Owner", january.OwnerName);
        Assert.AreEqual("sub-mod", january.CreatedBySubject);
        Assert.AreEqual(AfterJanuary.UtcDateTime, january.CreatedAt);
        Assert.AreEqual(AfterJanuary.UtcDateTime, january.IssuedAt);
        Assert.AreEqual(january.CreatedBySubject, january.IssuedBySubject);
        Assert.IsNull(january.SettledAt);
        AssertTotals(await rig.StatementAsync($"{PluginId}:2026-01:USD", Ct), sales: 1, refunds: 0, gross: 1_234, refunded: 0, commission: 411);
        SalesStatement other = await rig.StatementAsync($"{OtherPluginId}:2026-01:CNY", Ct);
        AssertTotals(other, sales: 1, refunds: 0, gross: 100, refunded: 0, commission: 0);
        Assert.AreEqual("sub-other", other.OwnerSubject);
        await rig.AssertConsistentAsync(Ct);

        // 下个月:只有二月的那一笔销售与两笔退款里二月的那一笔。作废的始终不在。
        await rig.IssueAsync(February, AfterFebruary, Ct);
        AssertTotals(await rig.StatementAsync(FebruaryId, Ct), sales: 1, refunds: 1, gross: 500, refunded: 100, commission: 134);
        Assert.AreEqual("b@2026-01 c@2026-02 d@- a:sale@2026-01 a:refund:r1@2026-01 a:refund:r2@2026-02",
            await rig.PlacementAsync(Ct, "b", "c", "d", "a"));
        await rig.AssertConsistentAsync(Ct);
    }

    [TestMethod]
    public async Task Issue_WithinTheGracePeriod_DoesNothing()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-10), Ct);
        string before = await rig.DumpAsync(Ct);

        foreach (DateTimeOffset tooEarly in (DateTimeOffset[])[JanuaryEnd.AddDays(-1), JanuaryEnd, JanuaryEnd.AddMinutes(60).AddMilliseconds(-1)])
        {
            StatementIssueResult result = await rig.IssueAsync(January, tooEarly, Ct);
            Assert.AreEqual(JanuaryEnd.AddMinutes(60).UtcDateTime, result.NotBefore, $"{tooEarly:O}");
            Assert.IsEmpty(result.Completed);
        }
        Assert.AreEqual(before, await rig.DumpAsync(Ct), "宽限没过,库里一个字节都不该动");

        Assert.IsNull((await rig.IssueAsync(January, JanuaryEnd.AddMinutes(60), Ct)).NotBefore);
        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 1, refunds: 0, gross: 1_000, refunded: 0, commission: 333);
    }

    /// <summary>按东八区切月:界线比 UTC 早八小时。</summary>
    [TestMethod]
    public async Task Issue_CutsTheMonthByTheConfiguredOffset()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        rig.Options.PeriodUtcOffsetHours = 8;
        DateTimeOffset end = JanuaryEnd.AddHours(-8);
        await rig.ReportAsync(TestReporter.Paid("in", 1_000), end.AddMilliseconds(-1), Ct);
        await rig.ReportAsync(TestReporter.Paid("out", 2_000), end, Ct);

        Assert.IsNotNull((await rig.IssueAsync(January, end.AddMinutes(59), Ct)).NotBefore);
        await rig.IssueAsync(January, end.AddMinutes(60), Ct);

        SalesStatement january = await rig.StatementAsync(JanuaryId, Ct);
        Assert.AreEqual(end.UtcDateTime, january.PeriodEnd);
        Assert.AreEqual(1_000, january.GrossMinor);
    }

    /// <summary>上一期忘了出单:它的行滚进这一期,一行不漏;之后再补出上一期,就没有东西可出了。</summary>
    [TestMethod]
    public async Task Issue_SkippedPeriodRollsIntoTheNext()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("jan", 1_000), JanuaryEnd.AddDays(-10), Ct);
        await rig.ReportAsync(TestReporter.Paid("feb", 2_000), JanuaryEnd.AddDays(10), Ct);

        await rig.IssueAsync(February, AfterFebruary, Ct);
        StatementIssueResult late = await rig.IssueAsync(January, AfterFebruary, Ct);

        Assert.AreEqual(3_000, (await rig.StatementAsync(FebruaryId, Ct)).GrossMinor);
        Assert.IsEmpty(late.Completed);
        Assert.IsEmpty(late.Statements, "没有行就不出空单");
        await rig.AssertConsistentAsync(Ct);
    }

    [TestMethod]
    public async Task Issue_NothingToDo_IssuesNothing()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct);

        Assert.IsEmpty(result.Completed);
        Assert.IsEmpty(result.Statements);
        Assert.AreEqual(0, await rig.Db.SalesStatements.CountDocumentsAsync(_ => true, cancellationToken: Ct));
    }

    // ---- 重跑 ----

    [TestMethod]
    public async Task Issue_Again_ChangesNothing()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        StatementIssueResult first = await rig.IssueAsync(January, AfterJanuary, Ct);
        string before = await rig.DumpAsync(Ct);

        // 换个人、隔几天再点一次。
        StatementIssueResult again = await rig.IssueAsync(January, AfterJanuary.AddDays(3), Ct, actor: "sub-mod-2");

        Assert.AreEqual(before, await rig.DumpAsync(Ct));
        Assert.IsEmpty(again.Completed);
        Assert.AreEqual(string.Join(' ', first.Statements.Select(s => s.ToJson())), string.Join(' ', again.Statements.Select(s => s.ToJson())));
    }

    /// <summary>
    /// 出单途中断在任何一步,换个人重发同一个请求都能补完,结果与一次跑完的逐字段相同
    /// (除了出单完成的时刻与出完它的人)。断着的时候不许结。
    /// </summary>
    [TestMethod]
    [DataRow(nameof(ISalesStatementStore.BeginAsync), false, DisplayName = "建好单、还没盖章")]
    [DataRow(nameof(ISalesStatementStore.StampLinesAsync), true, DisplayName = "只盖了一部分章")]
    [DataRow(nameof(ISalesStatementStore.StampLinesAsync), false, DisplayName = "章盖完了、还没求和")]
    [DataRow(nameof(ISalesStatementStore.ReadLinesAsync), false, DisplayName = "求和求到一半")]
    public async Task Issue_InterruptedAnywhere_IsCompletedByRunningItAgain(string crashAt, bool halfway)
    {
        await using Rig reference = await Rig.OpenAsync(Ct);
        await reference.SeedJanuaryAsync(Ct);
        await reference.IssueAsync(January, AfterJanuary, Ct);
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);

        // 每一步都只在 CNY 的那一张上断 —— 它排在中间,前后各有一张。
        HookedStore store = new(new SalesStatementStore(rig.Db));
        if (halfway)
        {
            store.Before = async (step, statement) =>
            {
                if (step == crashAt && statement?.Id == JanuaryId)
                {
                    // UpdateMany 逐个订单改,断在中间就是有的改了、有的没改。
                    await rig.Db.SalesOrders.UpdateOneAsync(o => o.Id == SalesOrder.MakeId(PluginId, "b"),
                        Builders<SalesOrder>.Update.Set(o => o.Lines[0].StatementId, JanuaryId), cancellationToken: Ct);
                    throw new CrashException();
                }
            };
        }
        else
        {
            store.After = (step, statement) => step == crashAt && statement?.Id == JanuaryId ? throw new CrashException() : Task.CompletedTask;
        }
        await Assert.ThrowsExactlyAsync<CrashException>(() => rig.IssueAsync(January, AfterJanuary, Ct, store));

        SalesStatement broken = await rig.StatementAsync(JanuaryId, Ct);
        Assert.AreEqual(SalesStatementStatus.Building, broken.Status);
        Assert.AreEqual(StatementSettleOutcome.NotIssued, (await rig.SettleAsync(JanuaryId, AfterJanuary, Ct)).Outcome);
        // 断着的这段时间里照常有人退款;它属于下个月,不该混进来。
        await rig.ReportAsync(TestReporter.Refunded("r9", 77, "b"), AfterJanuary.AddMinutes(1), Ct);

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary.AddHours(1), Ct, actor: "sub-mod-2");

        Assert.Contains(JanuaryId, result.Completed);
        Assert.IsEmpty(result.Failures);
        Assert.AreEqual(3, result.Statements.Count);
        foreach (SalesStatement expected in await reference.Db.SalesStatements.Find(_ => true).ToListAsync(Ct))
        {
            SalesStatement actual = await rig.StatementAsync(expected.Id, Ct);
            Assert.IsNotNull(actual.IssuedAt);
            (expected.IssuedAt, actual.IssuedAt) = (null, null);
            // 断的时候已经出完的只有另一个插件那张;后两张是第二个人出完的,而断着的那张建单的仍是第一个人。
            Assert.AreEqual(expected.PluginId == OtherPluginId ? "sub-mod" : "sub-mod-2", actual.IssuedBySubject);
            Assert.AreEqual(expected.Currency == "USD" ? "sub-mod-2" : "sub-mod", actual.CreatedBySubject);
            (expected.IssuedBySubject, actual.IssuedBySubject) = (null, null);
            if (expected.Currency == "USD")
            {
                // 断的时候还没轮到它,是第二个人从头出的;其余两张建单的仍是第一个人。
                Assert.AreEqual("sub-mod-2", actual.CreatedBySubject);
                (expected.CreatedBySubject, expected.CreatedAt) = (actual.CreatedBySubject, actual.CreatedAt);
            }
            Assert.AreEqual(expected.ToJson(), actual.ToJson());
        }
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>断在「已经写完合计、应答没送到」:重发时这张单已经出过,不再动它。</summary>
    [TestMethod]
    public async Task Issue_InterruptedAfterTheTotalsWereWritten_IsLeftAlone()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-10), Ct);
        HookedStore store = new(new SalesStatementStore(rig.Db))
        {
            After = (step, _) => step == nameof(ISalesStatementStore.IssueAsync) ? throw new CrashException() : Task.CompletedTask
        };
        await Assert.ThrowsExactlyAsync<CrashException>(() => rig.IssueAsync(January, AfterJanuary, Ct, store));
        string before = await rig.DumpAsync(Ct);

        StatementIssueResult again = await rig.IssueAsync(January, AfterJanuary.AddDays(1), Ct);

        Assert.AreEqual(before, await rig.DumpAsync(Ct));
        Assert.IsEmpty(again.Completed);
    }

    /// <summary>断在一月、没人管,直接去出二月的单:一月的先补完,它的行不会被二月收走。</summary>
    [TestMethod]
    public async Task Issue_NextPeriod_FirstCompletesTheInterruptedOne()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        HookedStore store = new(new SalesStatementStore(rig.Db))
        {
            Before = (step, statement) => step == nameof(ISalesStatementStore.StampLinesAsync) && statement?.Id == JanuaryId
                                              ? throw new CrashException()
                                              : Task.CompletedTask
        };
        await Assert.ThrowsExactlyAsync<CrashException>(() => rig.IssueAsync(January, AfterJanuary, Ct, store));
        // 断着的时候有人改了时区。已经建好的单按它自己存的那个界线补完。
        rig.Options.PeriodUtcOffsetHours = -12;

        StatementIssueResult result = await rig.IssueAsync(February, AfterFebruary.AddHours(12), Ct);

        Assert.AreEqual(JanuaryId, result.Completed[0]);
        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 2, refunds: 1, gross: 1_777, refunded: 300, commission: 492);
        AssertTotals(await rig.StatementAsync(FebruaryId, Ct), sales: 1, refunds: 1, gross: 500, refunded: 100, commission: 134);
        await rig.AssertConsistentAsync(Ct);
    }

    // ---- 两个管理员同时点 ----

    /// <summary>两个实例、八次同时出单:每组只有一张单,每张只被写一次,数与一次跑完的相同。</summary>
    [TestMethod]
    public async Task Issue_EightTimesAtOnce_FromTwoInstances_IssuesEachStatementOnce()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        for (int i = 0; i < 30; i++)
        {
            await rig.ReportAsync(TestReporter.Paid($"bulk-{i}", 1_000 + i), JanuaryEnd.AddDays(-5), Ct);
        }
        StatementService[] instances = [rig.Service(), rig.Service()];

        StatementIssueResult[] results = await AtOnceAsync(8, i =>
            instances[i % 2].IssueAsync(January, $"sub-mod-{i}", AfterJanuary, Ct));

        Assert.IsTrue(results.All(r => r.Failures.Count == 0));
        List<string> completed = [.. results.SelectMany(r => r.Completed)];
        Assert.HasCount(3, completed, "三张单,每张只该有一次算数");
        Assert.HasCount(3, completed.Distinct().ToList());
        Assert.HasCount(3, await rig.Db.SalesStatements.Find(_ => true).ToListAsync(Ct));
        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 32, refunds: 1, gross: 1_777 + 30_435, refunded: 300,
            commission: 492 + Enumerable.Range(0, 30).Sum(i => SalesMath.Commission(1_000 + i, 3_333)));
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>慢的那个停在半路,快的已经出完、甚至已经结了:慢的醒来之后什么都不改。</summary>
    [TestMethod]
    [DataRow(nameof(ISalesStatementStore.StampLinesAsync))]
    [DataRow(nameof(ISalesStatementStore.ReadLinesAsync))]
    [DataRow(nameof(ISalesStatementStore.IssueAsync))]
    public async Task Issue_OvertakenByAnotherInstance_YieldsToIt(string pausedBefore)
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        string? afterTheFast = null;
        HookedStore slow = new(new SalesStatementStore(rig.Db));
        slow.Before = async (step, statement) =>
        {
            if (step == pausedBefore && statement?.Id == JanuaryId && afterTheFast is null)
            {
                await rig.IssueAsync(January, AfterJanuary.AddMinutes(1), Ct, actor: "sub-mod-2");
                Assert.AreEqual(StatementSettleOutcome.Settled, (await rig.SettleAsync(JanuaryId, AfterJanuary.AddMinutes(2), Ct)).Outcome);
                afterTheFast = await rig.DumpAsync(Ct);
            }
        };

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct, slow);

        Assert.IsNotNull(afterTheFast);
        Assert.AreEqual(afterTheFast, await rig.DumpAsync(Ct));
        Assert.DoesNotContain(JanuaryId, result.Completed, "不是它出的,不能说是它出的");
        Assert.HasCount(3, result.Statements);
        await rig.AssertConsistentAsync(Ct);
    }

    // ---- 与上报、退款并发 ----

    /// <summary>
    /// 出单的同时不断有销售与退款进来,其中一半的入账时间还落在已过完的账期里(比宽限还晚才写进库)。
    /// 不管谁先谁后,最后每一行都恰好在一张单里,各单的合计恰好是自己那些行。
    /// </summary>
    [TestMethod]
    public async Task Issue_WhileReportsKeepComing_LosesAndDuplicatesNothing()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        const int orders = 40;
        for (int i = 0; i < orders; i++)
        {
            await rig.ReportAsync(TestReporter.Paid($"old-{i}", 997), JanuaryEnd.AddDays(-5), Ct);
        }
        StatementService service = rig.Service();

        await AtOnceAsync(2 * orders + 10, async i =>
        {
            // 一半算一月的(迟到),一半算二月的。
            DateTimeOffset at = i % 4 < 2 ? JanuaryEnd.AddMinutes(-1) : AfterJanuary;
            if (i >= 2 * orders)
            {
                await service.IssueAsync(January, "sub-mod", AfterJanuary, Ct);
            }
            else if (i % 2 == 0)
            {
                await rig.ReportAsync(TestReporter.Paid($"new-{i}", 1_003), at, Ct);
            }
            else
            {
                await rig.ReportAsync(TestReporter.Refunded("r", 331, $"old-{i / 2}"), at, Ct);
            }
            return true;
        });

        await rig.AssertConsistentAsync(Ct);
        Assert.AreEqual(SalesStatementStatus.Issued, (await rig.StatementAsync(JanuaryId, Ct)).Status);
        string january = (await rig.StatementAsync(JanuaryId, Ct)).ToJson();

        await rig.IssueAsync(February, AfterFebruary, Ct);

        Assert.AreEqual(january, (await rig.StatementAsync(JanuaryId, Ct)).ToJson());
        List<SalesLine> lines = [.. (await rig.Db.SalesOrders.Find(_ => true).ToListAsync(Ct)).SelectMany(o => o.Lines)];
        Assert.HasCount(3 * orders, lines);
        Assert.IsTrue(lines.All(l => l.StatementId is JanuaryId or FebruaryId), "两期都出完,不该还有没进单的行");
        List<SalesStatement> statements = await rig.Db.SalesStatements.Find(_ => true).ToListAsync(Ct);
        Assert.HasCount(2, statements);
        Assert.AreEqual(2 * orders, statements.Sum(s => s.SaleCount));
        Assert.AreEqual(orders, statements.Sum(s => s.RefundCount));
        Assert.AreEqual(lines.Sum(l => l.CommissionMinor), statements.Sum(s => s.CommissionMinor));
        Assert.AreEqual(lines.Sum(l => l.AmountMinor), statements.Sum(s => s.GrossMinor - s.RefundedMinor));
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>出单之后才冒出来的、入账时间却在那个账期里的行(正常情况下宽限挡掉了):已出的单不动,它归下一张。</summary>
    [TestMethod]
    public async Task Issue_LineThatArrivedTooLate_GoesIntoTheNextStatement()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-10), Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        string january = (await rig.StatementAsync(JanuaryId, Ct)).ToJson();
        SalesLogCapture<StatementService> log = new();
        await rig.Service(log: log).IssueAsync(January, "sub-mod", AfterJanuary, Ct);
        Assert.DoesNotContain(JanuaryId, log.Text, "没有迟到的行就不该报");
        await rig.ReportAsync(TestReporter.Paid("late", 2_000), JanuaryEnd.AddSeconds(-1), Ct);

        StatementIssueResult again = await rig.Service(log: log).IssueAsync(January, "sub-mod", AfterJanuary.AddMinutes(1), Ct);

        Assert.IsEmpty(again.Completed);
        StringAssert.Contains(log.Text, JanuaryId, "迟到的行要让人知道");
        Assert.AreEqual(january, (await rig.StatementAsync(JanuaryId, Ct)).ToJson());
        Assert.AreEqual("late@-", await rig.PlacementAsync(Ct, "late"));
        await rig.IssueAsync(February, AfterFebruary, Ct);
        Assert.AreEqual("late@2026-02", await rig.PlacementAsync(Ct, "late"));
        await rig.AssertConsistentAsync(Ct);
    }

    // ---- 与作废并发 ----

    /// <summary>
    /// 一边出单、一边逐张作废:每张订单只有一种下场 —— 要么进了单、作废不成,要么作废了、不在单里。
    /// 作废的过滤条件与审核台作废订单的那一条相同。
    /// </summary>
    [TestMethod]
    public async Task Issue_WhileOrdersAreBeingVoided_EachOrderGoesExactlyOneWay()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        const int orders = 60;
        for (int i = 0; i < orders; i++)
        {
            await rig.ReportAsync(TestReporter.Paid($"o-{i}", 1_000), JanuaryEnd.AddDays(-5), Ct);
        }
        StatementService service = rig.Service();

        bool[] voided = await AtOnceAsync(orders + 2, async i =>
        {
            if (i >= orders)
            {
                await service.IssueAsync(January, "sub-mod", AfterJanuary, Ct);
                return false;
            }
            return await rig.VoidAsync($"o-{i}", Ct);
        });

        for (int i = 0; i < orders; i++)
        {
            SalesOrder order = await rig.OrderAsync($"o-{i}", Ct);
            Assert.AreEqual(voided[i], order.VoidedAt is not null);
            Assert.AreEqual(voided[i] ? null : JanuaryId, order.Lines[0].StatementId, $"o-{i}");
        }
        int kept = voided.Take(orders).Count(v => !v);
        SalesStatement? january = await rig.Db.SalesStatements.Find(s => s.Id == JanuaryId).FirstOrDefaultAsync(Ct);
        Assert.AreEqual(kept, january?.SaleCount ?? 0);
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>同一件事,把先后定死:盖章之前作废的不在单里;盖章之后作废不成。</summary>
    [TestMethod]
    public async Task Void_BeforeTheStampWins_AfterTheStampLoses()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("early", 1_000), JanuaryEnd.AddDays(-5), Ct);
        await rig.ReportAsync(TestReporter.Paid("late", 2_000), JanuaryEnd.AddDays(-5), Ct);
        bool? early = null, late = null;
        HookedStore store = new(new SalesStatementStore(rig.Db));
        store.Before = async (step, _) =>
        {
            if (step == nameof(ISalesStatementStore.StampLinesAsync))
            {
                early = await rig.VoidAsync("early", Ct);
            }
        };
        store.After = async (step, _) =>
        {
            if (step == nameof(ISalesStatementStore.StampLinesAsync))
            {
                late = await rig.VoidAsync("late", Ct);
            }
        };

        await rig.IssueAsync(January, AfterJanuary, Ct, store);

        Assert.IsTrue(early);
        Assert.IsFalse(late);
        Assert.AreEqual(2_000, (await rig.StatementAsync(JanuaryId, Ct)).GrossMinor);
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>
    /// 单建好了,盖章之前该插件的订单恰好全被作废:出一张全零的单。不删它 —— 删的那一刻别的实例可能正在往上盖章,
    /// 那些行就归到一张不存在的单名下了。
    /// </summary>
    [TestMethod]
    public async Task Issue_EverythingVoidedMeanwhile_LeavesAZeroStatement()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-5), Ct);
        HookedStore store = new(new SalesStatementStore(rig.Db));
        store.After = async (step, _) =>
        {
            if (step == nameof(ISalesStatementStore.BeginAsync))
            {
                Assert.IsTrue(await rig.VoidAsync("a", Ct));
            }
        };

        await rig.IssueAsync(January, AfterJanuary, Ct, store);

        SalesStatement january = await rig.StatementAsync(JanuaryId, Ct);
        Assert.AreEqual(SalesStatementStatus.Issued, january.Status);
        AssertTotals(january, sales: 0, refunds: 0, gross: 0, refunded: 0, commission: 0);
    }

    // ---- 出单之后的退款 ----

    /// <summary>月结后(不管结没结)全额退款:已出的单纹丝不动,下一张单是负数,两张相加为零。</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RefundAfterTheStatement_MakesTheNextOneNegative(bool settledFirst)
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-10), Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        if (settledFirst)
        {
            Assert.AreEqual(StatementSettleOutcome.Settled, (await rig.SettleAsync(JanuaryId, AfterJanuary, Ct)).Outcome);
        }
        string january = (await rig.StatementAsync(JanuaryId, Ct)).ToJson();

        await rig.ReportAsync(TestReporter.Refunded("r1", 400, "a"), JanuaryEnd.AddDays(5), Ct);
        await rig.ReportAsync(TestReporter.Refunded("r2", 600, "a"), JanuaryEnd.AddDays(6), Ct);
        await rig.IssueAsync(February, AfterFebruary, Ct);

        Assert.AreEqual(january, (await rig.StatementAsync(JanuaryId, Ct)).ToJson());
        AssertTotals(await rig.StatementAsync(FebruaryId, Ct), sales: 0, refunds: 2, gross: 0, refunded: 1_000, commission: -333);
        Assert.AreEqual(333, (await rig.StatementAsync(JanuaryId, Ct)).CommissionMinor);
        // 负数的单照样能标已结(表示线下已经处理)。
        Assert.AreEqual(StatementSettleOutcome.Settled, (await rig.SettleAsync(FebruaryId, AfterFebruary, Ct)).Outcome);
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>一月卖、二月退,都发生在出一月的单之前:退款仍归二月,一月的单按全额出。</summary>
    [TestMethod]
    public async Task RefundInTheNextMonth_BeforeThePreviousIsIssued_StillGoesIntoTheNext()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-10), Ct);
        await rig.ReportAsync(TestReporter.Refunded("r1", 1_000, "a"), JanuaryEnd.AddMinutes(30), Ct);

        await rig.IssueAsync(January, AfterJanuary, Ct);
        await rig.IssueAsync(February, AfterFebruary, Ct);

        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 1, refunds: 0, gross: 1_000, refunded: 0, commission: 333);
        AssertTotals(await rig.StatementAsync(FebruaryId, Ct), sales: 0, refunds: 1, gross: 0, refunded: 1_000, commission: -333);
        await rig.AssertConsistentAsync(Ct);
    }

    // ---- 标记已结 ----

    [TestMethod]
    public async Task Settle_WritesOnlyTheSettlementFields()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        BsonDocument before = await rig.RawStatementAsync(JanuaryId, Ct);
        string ordersBefore = await rig.DumpAsync(Ct, "sales.orders");

        StatementSettleResult result = await rig.Service().SettleAsync(JanuaryId, "PAY-1", "备注", "sub-mod-2", AfterJanuary.AddDays(1), Ct);

        Assert.AreEqual(StatementSettleOutcome.Settled, result.Outcome);
        Assert.AreEqual(result.Statement!.ToJson(), (await rig.StatementAsync(JanuaryId, Ct)).ToJson());
        BsonDocument after = await rig.RawStatementAsync(JanuaryId, Ct);
        Assert.AreEqual("settled", after["status"].AsString);
        Assert.AreEqual("sub-mod-2", after["settledBySubject"].AsString);
        Assert.AreEqual("PAY-1", after["paymentRef"].AsString);
        Assert.AreEqual("备注", after["settleNote"].AsString);
        Assert.AreEqual(AfterJanuary.AddDays(1).UtcDateTime, after["settledAt"].ToUniversalTime());
        foreach (string field in (string[])["status", "settledBySubject", "paymentRef", "settleNote", "settledAt"])
        {
            before.Remove(field);
            after.Remove(field);
        }
        Assert.AreEqual(before.ToJson(), after.ToJson(), "除了结算那几个字段,其余一个字节都不许变");
        Assert.AreEqual(ordersBefore, await rig.DumpAsync(Ct, "sales.orders"));
    }

    [TestMethod]
    public async Task Settle_Twice_TheSecondIsRefused()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);

        StatementSettleOutcome[] outcomes = await AtOnceAsync(8, async i =>
            (await rig.Service().SettleAsync(JanuaryId, $"PAY-{i}", null, "sub-mod", AfterJanuary, Ct)).Outcome);

        Assert.AreEqual(1, outcomes.Count(o => o == StatementSettleOutcome.Settled));
        Assert.AreEqual(7, outcomes.Count(o => o == StatementSettleOutcome.AlreadySettled));
        string before = await rig.DumpAsync(Ct);
        Assert.AreEqual(StatementSettleOutcome.AlreadySettled, (await rig.SettleAsync(JanuaryId, AfterJanuary.AddDays(1), Ct)).Outcome);
        Assert.AreEqual(before, await rig.DumpAsync(Ct), "凭证号、时间、操作人都还是第一次的");
    }

    [TestMethod]
    public async Task Settle_UnknownStatement_IsNotFound()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);

        StatementSettleResult result = await rig.SettleAsync(JanuaryId, AfterJanuary, Ct);

        Assert.AreEqual(StatementSettleOutcome.NotFound, result.Outcome);
        Assert.AreEqual(0, await rig.Db.SalesStatements.CountDocumentsAsync(_ => true, cancellationToken: Ct));
    }

    /// <summary>有人直接改了库(单上的数、行上的数,或把行挪进来):合计对不上,不许结。</summary>
    [TestMethod]
    [DataRow("statement")]
    [DataRow("line")]
    [DataRow("extra")]
    [DataRow("nonsense")]
    [DataRow("unreadable")]
    public async Task Settle_WhenTheBooksWereTamperedWith_IsRefused(string how)
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        UpdateDefinitionBuilder<SalesOrder> update = Builders<SalesOrder>.Update;
        Task tamper = how switch
        {
            "statement" => rig.Db.SalesStatements.UpdateOneAsync(s => s.Id == JanuaryId,
                Builders<SalesStatement>.Update.Inc(s => s.CommissionMinor, 1), cancellationToken: Ct),
            "line" => TamperAsync("b", update.Inc(o => o.Lines[0].CommissionMinor, 1)),
            "extra" => TamperAsync("c", update.Set(o => o.Lines[0].StatementId, JanuaryId)),
            "unreadable" => rig.SetRawFieldAsync("b", "lines.0.amountMinor", "很多", Ct),
            _ => TamperAsync("b", update.Set(o => o.Lines[0].Kind, "nonsense"))
        };
        await tamper;
        string before = await rig.DumpAsync(Ct);

        Assert.AreEqual(StatementSettleOutcome.TotalsMismatch, (await rig.SettleAsync(JanuaryId, AfterJanuary, Ct)).Outcome);
        Assert.AreEqual(before, await rig.DumpAsync(Ct));

        Task TamperAsync(string orderRef, UpdateDefinition<SalesOrder> change) =>
            rig.Db.SalesOrders.UpdateOneAsync(o => o.Id == SalesOrder.MakeId(PluginId, orderRef), change, cancellationToken: Ct);
    }

    // ---- 不可变 ----

    /// <summary>
    /// 出完的单、进了单的行,之后无论再发生什么都不变:再出单、新销售、新退款、改比例、下一期出单,
    /// 乃至绕过服务直接调存储层去改。
    /// </summary>
    [TestMethod]
    public async Task IssuedStatementAndItsLines_NeverChangeAgain()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        SalesStatementStore store = new(rig.Db);
        string statement = (await rig.RawStatementAsync(JanuaryId, Ct)).ToJson();
        string lines = await rig.RawLinesAsync(JanuaryId, Ct);

        await rig.SetRateAsync(9_999, JanuaryEnd.AddDays(1), Ct);
        await rig.ReportAsync(TestReporter.Paid("new", 5_000), JanuaryEnd.AddDays(2), Ct);
        await rig.ReportAsync(TestReporter.Refunded("r-after", 111, "b"), JanuaryEnd.AddDays(2), Ct);
        await rig.IssueAsync(January, AfterJanuary.AddDays(5), Ct);
        await AssertUnchangedAsync("上报与重新出单");

        // 绕过服务:已出单的不许再写合计。
        SalesStatement forged = await rig.StatementAsync(JanuaryId, Ct);
        forged.CommissionMinor = 999_999;
        forged.GrossMinor = 999_999;
        Assert.IsFalse(await store.IssueAsync(forged, Ct));
        // 也不许拿别的单来给已经盖过章的行改盖。"b" 上既有一月的行,也有还没进单的行。
        SalesStatement march = SalesSamples.Statement();
        march.Id = $"{PluginId}:2026-03:CNY";
        march.PluginId = PluginId;
        march.Currency = "CNY";
        march.PeriodEnd = AfterFebruary.UtcDateTime.AddMonths(1);
        await store.StampLinesAsync(march, Ct);
        Assert.AreEqual("b:sale@2026-01 b:refund:r-after@2026-03", await rig.PlacementAsync(Ct, "b"));
        // 也不许重新建一张来顶替。
        Assert.IsFalse(await store.BeginAsync(forged, Ct));
        await AssertUnchangedAsync("直接调存储层");

        // 结了之后一样。
        Assert.IsTrue(await store.SettleAsync(JanuaryId, AfterJanuary.UtcDateTime, "sub-mod", "PAY-1", null, Ct));
        statement = (await rig.RawStatementAsync(JanuaryId, Ct)).ToJson();
        Assert.IsFalse(await store.IssueAsync(forged, Ct));
        Assert.IsFalse(await store.SettleAsync(JanuaryId, AfterFebruary.UtcDateTime, "sub-x", "PAY-2", "x", Ct));
        Assert.IsFalse(await store.BeginAsync(forged, Ct));
        await rig.IssueAsync(January, AfterFebruary, Ct);
        await rig.IssueAsync(February, AfterFebruary, Ct);
        await AssertUnchangedAsync("已结之后");

        async Task AssertUnchangedAsync(string when)
        {
            Assert.AreEqual(statement, (await rig.RawStatementAsync(JanuaryId, Ct)).ToJson(), when);
            Assert.AreEqual(lines, await rig.RawLinesAsync(JanuaryId, Ct), when);
        }
    }

    /// <summary>还没出完的单不许结;没有的单也不会因此冒出来。</summary>
    [TestMethod]
    public async Task Store_SettlesOnlyIssuedStatements()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        SalesStatementStore store = new(rig.Db);
        SalesStatement building = SalesSamples.Statement();
        building.Status = SalesStatementStatus.Building;
        Assert.IsFalse(await store.SettleAsync(building.Id, AfterJanuary.UtcDateTime, "sub-mod", "PAY-2", null, Ct));
        await store.BeginAsync(building, Ct);

        Assert.IsFalse(await store.SettleAsync(building.Id, AfterJanuary.UtcDateTime, "sub-mod", "PAY-2", null, Ct));
        Assert.AreEqual(building.ToJson(), (await rig.StatementAsync(building.Id, Ct)).ToJson());
    }

    // ---- 一组出不成,不连累别的 ----

    [TestMethod]
    public async Task Issue_PluginGone_FailsThatOneOnly()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        Plugin gone = await rig.Db.Plugins.FindOneAndDeleteAsync(p => p.Id == OtherPluginId, cancellationToken: Ct);

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct);

        Assert.AreEqual(OtherPluginId, Assert.ContainsSingle(result.Failures).PluginId);
        Assert.HasCount(2, result.Completed);
        Assert.AreEqual("other@-", await rig.OtherPlacementAsync("other", Ct));

        await rig.Db.Plugins.InsertOneAsync(gone, cancellationToken: Ct);
        Assert.AreEqual($"{OtherPluginId}:2026-01:CNY", Assert.ContainsSingle((await rig.IssueAsync(January, AfterJanuary, Ct)).Completed));
        await rig.AssertConsistentAsync(Ct);
    }

    /// <summary>账行本身不合法:宁可不出,也不出一张错的单。查清修好之后重跑即可。</summary>
    [TestMethod]
    public async Task Issue_NonsenseLine_FailsThatOneOnly()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await SetKindAsync("nonsense");

        StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct);

        StatementIssueFailure failure = Assert.ContainsSingle(result.Failures);
        Assert.AreEqual((PluginId, "2026-01", "CNY"), (failure.PluginId, failure.Period, failure.Currency));
        Assert.HasCount(2, result.Completed);
        Assert.AreEqual(SalesStatementStatus.Building, (await rig.StatementAsync(JanuaryId, Ct)).Status);

        await SetKindAsync(SalesLineKind.Sale);
        Assert.AreEqual(JanuaryId, Assert.ContainsSingle((await rig.IssueAsync(January, AfterJanuary, Ct)).Completed));
        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 2, refunds: 1, gross: 1_777, refunded: 300, commission: 492);

        Task SetKindAsync(string kind) =>
            rig.Db.SalesOrders.UpdateOneAsync(o => o.Id == SalesOrder.MakeId(PluginId, "b"),
                Builders<SalesOrder>.Update.Set(o => o.Lines[0].Kind, kind), cancellationToken: Ct);
    }

    /// <summary>
    /// 账行的字段连类型都坏了(有人改库把数写成了文字),读都读不出来:同样只连累这一张,列进没出成的里,不许整轮都断。
    /// </summary>
    [TestMethod]
    [DataRow("lines.0.amountMinor", 777L)]
    [DataRow("lines.0.commissionMinor", 259L)]
    public async Task Issue_UnreadableLine_FailsThatOneOnly(string field, long original)
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.SetRawFieldAsync("b", field, "很多", Ct);

        for (int round = 0; round < 2; round++)
        {
            StatementIssueResult result = await rig.IssueAsync(January, AfterJanuary, Ct);
            StatementIssueFailure failure = Assert.ContainsSingle(result.Failures);
            Assert.AreEqual((PluginId, "2026-01", "CNY"), (failure.PluginId, failure.Period, failure.Currency));
            Assert.HasCount(round == 0 ? 2 : 0, result.Completed);
        }
        Assert.AreEqual(SalesStatementStatus.Building, (await rig.StatementAsync(JanuaryId, Ct)).Status);

        await rig.SetRawFieldAsync("b", field, original, Ct);
        Assert.AreEqual(JanuaryId, Assert.ContainsSingle((await rig.IssueAsync(January, AfterJanuary, Ct)).Completed));
        AssertTotals(await rig.StatementAsync(JanuaryId, Ct), sales: 2, refunds: 1, gross: 1_777, refunded: 300, commission: 492);
    }

    // ---- 列表 ----

    [TestMethod]
    public async Task List_FiltersAndPages()
    {
        await using Rig rig = await Rig.OpenAsync(Ct);
        await rig.SeedJanuaryAsync(Ct);
        await rig.IssueAsync(January, AfterJanuary, Ct);
        await rig.IssueAsync(February, AfterFebruary, Ct);
        await rig.SettleAsync(JanuaryId, AfterFebruary, Ct);
        SalesStatementStore store = new(rig.Db);

        string[] all = [FebruaryId, $"{OtherPluginId}:2026-01:CNY", JanuaryId, $"{PluginId}:2026-01:USD"];
        await ExpectAsync(4, all, null, null, 1, 20);
        await ExpectAsync(4, all[..3], null, null, 1, 3);
        await ExpectAsync(4, all[3..], null, null, 2, 3);
        await ExpectAsync(4, [], null, null, 3, 3);
        await ExpectAsync(3, all[1..], "2026-01", null, 1, 20);
        await ExpectAsync(1, [JanuaryId], null, "settled", 1, 20);
        await ExpectAsync(1, [FebruaryId], "2026-02", "issued", 1, 20);
        await ExpectAsync(0, [], "2026-02", "settled", 1, 20);

        async Task ExpectAsync(long expectedTotal, string[] expected, string? period, string? status, int page, int size)
        {
            (long total, IReadOnlyList<SalesStatement> items) = await store.ListAsync(period, status, page, size, Ct);
            Assert.AreEqual(expectedTotal, total);
            Assert.AreEqual(string.Join(' ', expected), string.Join(' ', items.Select(s => s.Id)));
        }
    }

    // ---- 工具 ----

    private static SalesPeriod Period(string text) =>
        SalesPeriod.TryParse(text, out SalesPeriod? period) ? period : throw new AssertFailedException(text);

    private static void AssertTotals(SalesStatement s, int sales, int refunds, long gross, long refunded, long commission) =>
        Assert.AreEqual(new StatementTotals(sales, refunds, gross, refunded, commission),
            new StatementTotals(s.SaleCount, s.RefundCount, s.GrossMinor, s.RefundedMinor, s.CommissionMinor), s.Id);

    /// <summary>同时起跑 <paramref name="count" /> 个,全部做完为止。</summary>
    private static async Task<T[]> AtOnceAsync<T>(int count, Func<int, Task<T>> action)
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<T>[] tasks =
        [
            .. Enumerable.Range(0, count).Select(i => Task.Run(async () =>
            {
                await gate.Task;
                return await action(i);
            }))
        ];
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    private sealed class CrashException : Exception;

    /// <summary>在真库的每一步前后插一脚:模拟中途崩溃,或把两个实例的先后定死。</summary>
    private sealed class HookedStore(ISalesStatementStore inner) : ISalesStatementStore
    {
        public Func<string, SalesStatement?, Task> Before { get; set; } = (_, _) => Task.CompletedTask;

        public Func<string, SalesStatement?, Task> After { get; set; } = (_, _) => Task.CompletedTask;

        public Task<IReadOnlyList<SalesOpenGroup>> FindOpenGroupsAsync(DateTime periodEnd, CancellationToken cancellationToken) =>
            inner.FindOpenGroupsAsync(periodEnd, cancellationToken);

        public Task<IReadOnlyList<SalesStatement>> FindUnfinishedAsync(string upToPeriod, CancellationToken cancellationToken) =>
            inner.FindUnfinishedAsync(upToPeriod, cancellationToken);

        public Task<Plugin?> FindPluginAsync(string pluginId, CancellationToken cancellationToken) =>
            inner.FindPluginAsync(pluginId, cancellationToken);

        public Task<SalesStatement?> FindAsync(string statementId, CancellationToken cancellationToken) =>
            inner.FindAsync(statementId, cancellationToken);

        public Task<bool> BeginAsync(SalesStatement statement, CancellationToken cancellationToken) =>
            AroundAsync(statement, () => inner.BeginAsync(statement, cancellationToken));

        public Task StampLinesAsync(SalesStatement statement, CancellationToken cancellationToken) =>
            AroundAsync(statement, async () =>
            {
                await inner.StampLinesAsync(statement, cancellationToken);
                return true;
            });

        public async IAsyncEnumerable<SalesLine> ReadLinesAsync(
            SalesStatement statement, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Before(nameof(ReadLinesAsync), statement);
            await foreach (SalesLine line in inner.ReadLinesAsync(statement, cancellationToken))
            {
                yield return line;
                // 读出一行之后就断。
                await After(nameof(ReadLinesAsync), statement);
            }
        }

        public Task<bool> IssueAsync(SalesStatement statement, CancellationToken cancellationToken) =>
            AroundAsync(statement, () => inner.IssueAsync(statement, cancellationToken));

        public Task<bool> SettleAsync(
            string statementId, DateTime settledAt, string subject, string paymentRef, string? note, CancellationToken cancellationToken) =>
            inner.SettleAsync(statementId, settledAt, subject, paymentRef, note, cancellationToken);

        public Task<(long Total, IReadOnlyList<SalesStatement> Items)> ListAsync(
            string? period, string? status, int page, int size, CancellationToken cancellationToken) =>
            inner.ListAsync(period, status, page, size, cancellationToken);

        public Task<IReadOnlyList<SalesStatement>> ListPeriodAsync(string period, CancellationToken cancellationToken) =>
            inner.ListPeriodAsync(period, cancellationToken);

        private async Task<T> AroundAsync<T>(SalesStatement statement, Func<Task<T>> action, [CallerMemberName] string step = "")
        {
            await Before(step, statement);
            T result = await action();
            await After(step, statement);
            return result;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly SalesMongoFixture _mongo;
        private readonly SalesReportService _reports;
        private readonly TestReporter _reporter = new();
        private readonly TestReporter _otherReporter = new();

        private Rig(SalesMongoFixture mongo)
        {
            _mongo = mongo;
            _reports = new(new SalesLedgerStore(mongo.Db), Microsoft.Extensions.Options.Options.Create(Options),
                NullLogger<SalesReportService>.Instance);
        }

        public MarketDbContext Db => _mongo.Db;

        public SalesOptions Options { get; } = new() { Enabled = true };

        public static async Task<Rig> OpenAsync(CancellationToken cancellationToken)
        {
            Rig rig = new(SalesMongoFixture.Open());
            await rig.Db.Plugins.InsertManyAsync(
            [
                new() { Id = PluginId, OwnerSubject = "sub-owner", OwnerName = "Owner", DisplayName = "Sample" },
                new() { Id = OtherPluginId, OwnerSubject = "sub-other", DisplayName = "Other" }
            ], cancellationToken: cancellationToken);
            await rig.Db.SalesReporters.InsertManyAsync(
                [rig._reporter.Registration(), rig._otherReporter.Registration(OtherPluginId)], cancellationToken: cancellationToken);
            await rig.SetRateAsync(3_333, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), cancellationToken);
            await rig.SetRateAsync(0, new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), cancellationToken, OtherPluginId);
            return rig;
        }

        /// <summary>
        /// a:一月卖 1000、一月退 300、二月再退 100;b:一月最后一毫秒卖 777;c:二月第一刻卖 500;
        /// d:一月卖 900、已作废;e:一月卖 1234 美元;另一个插件:一月卖 100(比例是 0)。
        /// </summary>
        public async Task SeedJanuaryAsync(CancellationToken cancellationToken)
        {
            await ReportAsync(TestReporter.Paid("a", 1_000), JanuaryEnd.AddDays(-26), cancellationToken);
            await ReportAsync(TestReporter.Refunded("r1", 300, "a"), JanuaryEnd.AddDays(-11), cancellationToken);
            await ReportAsync(TestReporter.Refunded("r2", 100, "a"), JanuaryEnd.AddMinutes(1), cancellationToken);
            await ReportAsync(TestReporter.Paid("b", 777), JanuaryEnd.AddMilliseconds(-1), cancellationToken);
            await ReportAsync(TestReporter.Paid("c", 500), JanuaryEnd, cancellationToken);
            await ReportAsync(TestReporter.Paid("d", 900), JanuaryEnd.AddDays(-5), cancellationToken);
            Assert.IsTrue(await VoidAsync("d", cancellationToken));
            await ReportAsync(TestReporter.Paid("e", 1_234, "USD"), JanuaryEnd.AddDays(-5), cancellationToken);
            await ReportAsync(TestReporter.Paid("other", 100), JanuaryEnd.AddDays(-5), cancellationToken, OtherPluginId);
        }

        /// <summary>经真的上报服务记一笔,市场时钟是 <paramref name="at" />。遇到「请重试」就像真的上报方那样重试。</summary>
        public async Task ReportAsync(byte[] body, DateTimeOffset at, CancellationToken cancellationToken, string pluginId = PluginId)
        {
            TestReporter reporter = pluginId == PluginId ? _reporter : _otherReporter;
            SalesReportResult result;
            do
            {
                result = await _reports.HandleAsync(pluginId, reporter.Credentials(body, at, pluginId), body, at, cancellationToken);
            }
            while (result.Code == SalesReportCode.LedgerBusy);
            Assert.AreEqual(SalesReportCode.Recorded, result.Code, result.Error);
        }

        public Task SetRateAsync(int rateBps, DateTimeOffset effectiveFrom, CancellationToken cancellationToken, string pluginId = PluginId) =>
            Db.SalesRates.InsertOneAsync(new()
            {
                Id = SalesRate.MakeId(pluginId, effectiveFrom.UtcDateTime),
                PluginId = pluginId,
                RateBps = rateBps,
                EffectiveFrom = effectiveFrom.UtcDateTime,
                SetAt = effectiveFrom.UtcDateTime,
                SetBySubject = "sub-mod"
            }, cancellationToken: cancellationToken);

        /// <summary>作废一张还没进结算单的订单,过滤条件与审核台的相同。返回作废成没成。</summary>
        public async Task<bool> VoidAsync(string orderRef, CancellationToken cancellationToken)
        {
            UpdateResult result = await Db.SalesOrders.UpdateOneAsync(
                o => o.Id == SalesOrder.MakeId(PluginId, orderRef) && o.VoidedAt == null && !o.Lines.Any(l => l.StatementId != null),
                Builders<SalesOrder>.Update.Set(o => o.VoidedAt, JanuaryEnd.UtcDateTime), cancellationToken: cancellationToken);
            return result.ModifiedCount == 1;
        }

        /// <summary>一个新的服务实例(相当于另一个进程)。</summary>
        public StatementService Service(ISalesStatementStore? store = null, ILogger<StatementService>? log = null) =>
            new(store ?? new SalesStatementStore(Db), Microsoft.Extensions.Options.Options.Create(Options), log ?? NullLogger<StatementService>.Instance);

        /// <summary>绕过类型直接改库里的一个字段。</summary>
        public Task SetRawFieldAsync(string orderRef, string field, BsonValue value, CancellationToken cancellationToken) =>
            Db.Database.GetCollection<BsonDocument>("sales.orders").UpdateOneAsync(
                new BsonDocument("_id", SalesOrder.MakeId(PluginId, orderRef)),
                new BsonDocument("$set", new BsonDocument(field, value)), cancellationToken: cancellationToken);

        public Task<StatementIssueResult> IssueAsync(
            SalesPeriod period, DateTimeOffset now, CancellationToken cancellationToken, ISalesStatementStore? store = null, string actor = "sub-mod") =>
            Service(store).IssueAsync(period, actor, now, cancellationToken);

        public Task<StatementSettleResult> SettleAsync(string statementId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Service().SettleAsync(statementId, "PAY-X", null, "sub-mod", now, cancellationToken);

        public Task<SalesStatement> StatementAsync(string id, CancellationToken cancellationToken) =>
            Db.SalesStatements.Find(s => s.Id == id).SingleAsync(cancellationToken);

        public Task<SalesOrder> OrderAsync(string orderRef, CancellationToken cancellationToken) =>
            Db.SalesOrders.Find(o => o.Id == SalesOrder.MakeId(PluginId, orderRef)).SingleAsync(cancellationToken);

        public Task<BsonDocument> RawStatementAsync(string id, CancellationToken cancellationToken) =>
            Db.Database.GetCollection<BsonDocument>("sales.statements").Find(new BsonDocument("_id", id)).SingleAsync(cancellationToken);

        /// <summary>一张单名下全部账行的原始内容。</summary>
        public async Task<string> RawLinesAsync(string statementId, CancellationToken cancellationToken)
        {
            List<BsonDocument> orders = await Db.Database.GetCollection<BsonDocument>("sales.orders")
                                                .Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync(cancellationToken);
            return string.Join('\n', orders.SelectMany(o => o["lines"].AsBsonArray.Select(l => l.AsBsonDocument)
                                                                      .Where(l => l.GetValue("statementId", BsonNull.Value) == statementId)
                                                                      .Select(l => $"{o["_id"]} {l.ToJson()}")));
        }

        /// <summary>整个库的原始内容,用来证明「什么也没变」。</summary>
        public async Task<string> DumpAsync(CancellationToken cancellationToken, params string[] collections)
        {
            List<string> dump = [];
            foreach (string collection in collections is [] ? ["sales.orders", "sales.statements"] : collections)
            {
                dump.AddRange((await Db.Database.GetCollection<BsonDocument>(collection)
                                       .Find(new BsonDocument()).Sort(new BsonDocument("_id", 1)).ToListAsync(cancellationToken))
                    .Select(d => d.ToJson()));
            }
            return string.Join('\n', dump);
        }

        public Task<string> PlacementAsync(CancellationToken cancellationToken, params string[] orderRefs) =>
            PlaceAsync(PluginId, orderRefs, cancellationToken);

        public Task<string> OtherPlacementAsync(string orderRef, CancellationToken cancellationToken) =>
            PlaceAsync(OtherPluginId, [orderRef], cancellationToken);

        // 每一行在哪个账期的单里。只有一行的订单写成「订单@账期」,多行的写成「订单:行@账期」。
        private async Task<string> PlaceAsync(string pluginId, string[] orderRefs, CancellationToken cancellationToken)
        {
            List<string> placed = [];
            foreach (string orderRef in orderRefs)
            {
                SalesOrder order = await Db.SalesOrders.Find(o => o.Id == SalesOrder.MakeId(pluginId, orderRef)).SingleAsync(cancellationToken);
                placed.AddRange(order.Lines.Select(l =>
                    $"{orderRef}{(order.Lines.Count > 1 ? $":{l.Key}" : "")}@{l.StatementId?.Split(':')[1] ?? "-"}"));
            }
            return string.Join(' ', placed);
        }

        /// <summary>
        /// 账对得上:每一行的章指向一张真实存在、插件与币种都相符的单;出完的单的合计恰是自己名下那些行之和;
        /// 作废的订单不在任何单里。
        /// </summary>
        public async Task AssertConsistentAsync(CancellationToken cancellationToken)
        {
            List<SalesOrder> orders = await Db.SalesOrders.Find(_ => true).ToListAsync(cancellationToken);
            Dictionary<string, SalesStatement> statements =
                (await Db.SalesStatements.Find(_ => true).ToListAsync(cancellationToken)).ToDictionary(s => s.Id);
            Dictionary<string, List<SalesLine>> stamped = statements.Keys.ToDictionary(id => id, _ => new List<SalesLine>());
            foreach (SalesOrder order in orders)
            {
                foreach (SalesLine line in order.Lines.Where(l => l.StatementId is not null))
                {
                    Assert.IsTrue(statements.TryGetValue(line.StatementId!, out SalesStatement? statement), $"{order.Id} 的 {line.Key} 归到了一张不存在的单");
                    Assert.AreEqual((statement.PluginId, statement.Currency), (order.PluginId, order.Currency));
                    Assert.IsLessThan(statement.PeriodEnd, line.PostedAt);
                    Assert.IsNull(order.VoidedAt, $"{order.Id} 作废了却在单里");
                    stamped[line.StatementId!].Add(line);
                }
            }
            foreach (SalesStatement statement in statements.Values.Where(s => s.Status != SalesStatementStatus.Building))
            {
                List<SalesLine> lines = stamped[statement.Id];
                AssertTotals(statement,
                    lines.Count(l => l.Kind == SalesLineKind.Sale),
                    lines.Count(l => l.Kind == SalesLineKind.Refund),
                    lines.Where(l => l.Kind == SalesLineKind.Sale).Sum(l => l.AmountMinor),
                    -lines.Where(l => l.Kind == SalesLineKind.Refund).Sum(l => l.AmountMinor),
                    lines.Sum(l => l.CommissionMinor));
            }
        }

        public async ValueTask DisposeAsync()
        {
            _reporter.Dispose();
            _otherReporter.Dispose();
            await _mongo.DisposeAsync();
        }
    }
}
