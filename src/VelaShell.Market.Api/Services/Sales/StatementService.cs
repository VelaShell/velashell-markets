using Microsoft.Extensions.Options;
using MongoDB.Bson;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 结算单:出单、标记已结。与 HTTP 无关。
///
/// 钱的方向:开发者自己收款,按比例欠平台佣金。结算单上的数是**开发者应付给平台**的。
///
/// 出单不用事务,靠三条保证账不错、不漏、不重:
/// <list type="number">
///   <item><description>**先盖章、后求和**。一条账行归哪张单由盖在它身上的章说了算,合计只是把章数一遍;
///     章只盖一次,所以一行不可能进两张单。</description></item>
///   <item><description>**合计只写一次**,而且只在单子还是 building 时写。出完的单不再变。</description></item>
///   <item><description>**断在哪一步都能接着跑**。没写合计之前,重跑一遍与从头跑一遍的结果相同。</description></item>
/// </list>
/// </summary>
public sealed class StatementService(
    ISalesStatementStore store,
    IOptions<SalesOptions> options,
    ILogger<StatementService> logger)
{
    /// <summary>付款凭证号最长多少字。</summary>
    public const int MaxPaymentRefLength = 128;

    /// <summary>结算备注最长多少字。</summary>
    public const int MaxNoteLength = 500;

    // 同一个实例里一次只出一轮单。两轮并行也不会出错账(各自的写入都带前提条件),但有一个例外:
    // 万一有入账时间早于账期结束的行在出单途中才写进来(某次写库卡了比宽限还久),
    // 慢的那一轮可能把它盖上章,而快的那一轮已经数完了 —— 那一行就被漏掉了。排成一轮一轮,这个缝就不存在。
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>
    /// 给一个账期出单:每个插件、每个币种一张,收「入账时间早于账期结束、还没进任何结算单」的全部账行 ——
    /// 不是「落在账期之内」的行,所以上一期漏下的行会自动滚进来。
    ///
    /// 可重入:中途断掉就用同一个账期再调一次。之前没出完的单(包括更早的账期)会先补完。
    /// </summary>
    /// <param name="period">账期。</param>
    /// <param name="actor">出单人的身份主体。</param>
    /// <param name="now">市场时钟。</param>
    /// <param name="cancellationToken">取消。等同于中途断掉。</param>
    public async Task<StatementIssueResult> IssueAsync(
        SalesPeriod period, string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        SalesOptions current = options.Value;
        DateTime issuedAt = now.UtcDateTime;
        DateTime periodEnd = period.End(current.PeriodUtcOffsetHours);
        if (!period.CanIssue(issuedAt, current.PeriodUtcOffsetHours, current.CloseGraceMinutes))
        {
            return new(period, periodEnd.AddMinutes(current.CloseGraceMinutes), [], [], []);
        }

        List<string> completed = [];
        List<StatementIssueFailure> failures = [];
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 没出完的单要单独找:它们的行可能已经全盖上章了,从「还没进单的行」那头是找不到它们的。
            // 更早账期的也先补完,免得本期把本该属于它们的行收走。
            foreach (SalesStatement unfinished in await store.FindUnfinishedAsync(period.ToString(), cancellationToken).ConfigureAwait(false))
            {
                await CompleteAsync(unfinished).ConfigureAwait(false);
            }
            foreach (SalesOpenGroup group in await store.FindOpenGroupsAsync(periodEnd, cancellationToken).ConfigureAwait(false))
            {
                if (await BeginAsync(group).ConfigureAwait(false) is { } statement)
                {
                    await CompleteAsync(statement).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
        logger.LogWarning("审核员 {Moderator} 给账期 {Period} 出结算单:完成 {Completed} 张,失败 {Failed} 张。",
            actor, period, completed.Count, failures.Count);
        return new(period, null, completed, failures, await store.ListPeriodAsync(period.ToString(), cancellationToken).ConfigureAwait(false));

        // 新建这一组的单;已经有了而且没出完,就接着出那一张;已经出完了返回 null。
        async Task<SalesStatement?> BeginAsync(SalesOpenGroup group)
        {
            if (await store.FindPluginAsync(group.PluginId, cancellationToken).ConfigureAwait(false) is not { } plugin)
            {
                // 不知道该向谁收,就不出这张单。账行都还在,插件回来之后再出就会收进去。
                Fail(group.PluginId, period.ToString(), group.Currency, "没有这个插件,不知道该向谁收。", null);
                return null;
            }
            SalesStatement fresh = new()
            {
                Id = SalesStatement.MakeId(group.PluginId, period.ToString(), group.Currency),
                PluginId = group.PluginId,
                Period = period.ToString(),
                Currency = group.Currency,
                PeriodEnd = periodEnd,
                OwnerSubject = plugin.OwnerSubject,
                OwnerName = plugin.OwnerName,
                CreatedAt = issuedAt,
                CreatedBySubject = actor
            };
            if (await store.BeginAsync(fresh, cancellationToken).ConfigureAwait(false))
            {
                return fresh;
            }
            SalesStatement? existing = await store.FindAsync(fresh.Id, cancellationToken).ConfigureAwait(false);
            if (existing is not { Status: SalesStatementStatus.Issued or SalesStatementStatus.Settled })
            {
                return existing;
            }
            // 这张单已经出过,却还有行没进单。别的实例刚刚出完的不算,所以再看一眼;真有的话,
            // 只可能是出单之后才入的账。已出的单不改,这些行归下一张 —— 正常不该发生,发生了要让人知道。
            if ((await store.FindOpenGroupsAsync(periodEnd, cancellationToken).ConfigureAwait(false)).Contains(group))
            {
                logger.LogWarning("账期 {Period} 的结算单 {StatementId} 早就出完了,却又有入账时间落在这个账期里的账行冒出来,它们会进下一张单。请查一查为什么这么晚才写进库。",
                    period, existing.Id);
            }
            return null;
        }

        async Task CompleteAsync(SalesStatement statement)
        {
            // 账期结束时刻用单子上存的那个:中途断掉之后有人改了时区配置,也不该让同一张单前后收两种范围。
            await store.StampLinesAsync(statement, cancellationToken).ConfigureAwait(false);
            (StatementTotals? totals, Exception? error) = await SumAsync(statement, cancellationToken).ConfigureAwait(false);
            if (totals is not { } sum)
            {
                // 单子留在 building。别的单照出:一个插件的账有问题,不该让所有人都结不了。
                Fail(statement.PluginId, statement.Period, statement.Currency, "这张单名下有不合法的账行,没有出单,请查库。", error);
                return;
            }
            statement.SaleCount = sum.SaleCount;
            statement.RefundCount = sum.RefundCount;
            statement.GrossMinor = sum.GrossMinor;
            statement.RefundedMinor = sum.RefundedMinor;
            statement.CommissionMinor = sum.CommissionMinor;
            statement.IssuedAt = issuedAt;
            // 补完别人断掉的单时,它与建单的人不是同一个,两个都要看得出来。
            statement.IssuedBySubject = actor;
            // 写不进去 = 别人(另一个实例)抢先出完了,以那一次为准。
            if (await store.IssueAsync(statement, cancellationToken).ConfigureAwait(false))
            {
                completed.Add(statement.Id);
                logger.LogWarning(
                    "审核员 {Moderator} 出结算单 {StatementId}:销售 {SaleCount} 笔、退款 {RefundCount} 笔,佣金净额 {CommissionMinor} {Currency}(最小单位)。",
                    actor, statement.Id, sum.SaleCount, sum.RefundCount, sum.CommissionMinor, statement.Currency);
            }
        }

        void Fail(string pluginId, string failedPeriod, string currency, string error, Exception? exception)
        {
            logger.LogError(exception, "结算单没出成:插件 {PluginId}、账期 {Period}、币种 {Currency}:{Error}", pluginId, failedPeriod, currency, error);
            failures.Add(new(pluginId, failedPeriod, currency, error));
        }
    }

    /// <summary>
    /// 标记已结。只有「已出单」的能标,标了就是终态。
    ///
    /// 标之前把这张单名下的行重新数一遍:对不上就不让标 —— 说明库被人动过,得先查清到底该收多少。
    /// </summary>
    /// <param name="statementId">结算单主键。</param>
    /// <param name="paymentRef">付款凭证号,不能为空。</param>
    /// <param name="note">备注。</param>
    /// <param name="actor">操作人的身份主体。</param>
    /// <param name="now">市场时钟。</param>
    /// <param name="cancellationToken">取消。</param>
    public async Task<StatementSettleResult> SettleAsync(
        string statementId, string paymentRef, string? note, string actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentRef);
        if (await store.FindAsync(statementId, cancellationToken).ConfigureAwait(false) is not { } statement)
        {
            return new(StatementSettleOutcome.NotFound, null);
        }
        if (statement.Status != SalesStatementStatus.Issued)
        {
            return new(Refusal(statement), statement);
        }
        (StatementTotals? totals, Exception? error) = await SumAsync(statement, cancellationToken).ConfigureAwait(false);
        StatementTotals written = new(
            statement.SaleCount, statement.RefundCount, statement.GrossMinor, statement.RefundedMinor, statement.CommissionMinor);
        if (totals != written)
        {
            logger.LogError(error, "结算单 {StatementId} 的合计与账行对不上:单上 {Written},账行 {Actual}。", statementId, written, totals);
            return new(StatementSettleOutcome.TotalsMismatch, statement);
        }
        // 从这里起不再理会取消:标上了却没留下日志,就查不到是谁标的了。
        bool settled = await store.SettleAsync(statementId, now.UtcDateTime, actor, paymentRef, note, CancellationToken.None).ConfigureAwait(false);
        SalesStatement after = await store.FindAsync(statementId, CancellationToken.None).ConfigureAwait(false) ?? statement;
        if (!settled)
        {
            // 读与写之间别人先标了。
            return new(Refusal(after), after);
        }
        logger.LogWarning("审核员 {Moderator} 标记结算单 {StatementId} 已结,凭证号 {PaymentRef}。", actor, statementId, paymentRef);
        return new(StatementSettleOutcome.Settled, after);
    }

    private static StatementSettleOutcome Refusal(SalesStatement statement) =>
        statement.Status == SalesStatementStatus.Settled ? StatementSettleOutcome.AlreadySettled : StatementSettleOutcome.NotIssued;

    // 数一遍这张单名下的行。行不合法、读不出来或加溢出返回 null 与原因。
    private async Task<(StatementTotals? Totals, Exception? Error)> SumAsync(SalesStatement statement, CancellationToken cancellationToken)
    {
        try
        {
            List<StatementLine> lines = [];
            await foreach (SalesLine line in store.ReadLinesAsync(statement, cancellationToken).ConfigureAwait(false))
            {
                lines.Add(new(line.Kind, line.AmountMinor, line.CommissionMinor));
            }
            return (StatementTotals.Sum(lines), null);
        }
        // 后两个是字段的类型坏了(有人改库把数写成了文字),读都读不出来。
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException or FormatException or BsonException)
        {
            return (null, ex);
        }
    }
}

/// <summary>一次出单的结果。</summary>
/// <param name="Period">账期。</param>
/// <param name="NotBefore">还不到出单的时候:最早到这一刻(UTC)才行,这一次什么也没做。出了单则为 null。</param>
/// <param name="Completed">这一次出完的单的主键(可能含更早账期、上次没出完的)。重跑一遍就是空的。</param>
/// <param name="Failures">没出成的。</param>
/// <param name="Statements">出完之后,这个账期现有的全部结算单。</param>
public sealed record StatementIssueResult(
    SalesPeriod Period,
    DateTime? NotBefore,
    IReadOnlyList<string> Completed,
    IReadOnlyList<StatementIssueFailure> Failures,
    IReadOnlyList<SalesStatement> Statements);

/// <summary>没出成的一张单。</summary>
/// <param name="PluginId">插件 id。</param>
/// <param name="Period">账期。</param>
/// <param name="Currency">币种。</param>
/// <param name="Error">给人看的原因。</param>
public sealed record StatementIssueFailure(string PluginId, string Period, string Currency, string Error);

/// <summary>标记已结的结果。</summary>
/// <param name="Outcome">结果。</param>
/// <param name="Statement">结算单当前的样子;没有这张单时为 null。</param>
public sealed record StatementSettleResult(StatementSettleOutcome Outcome, SalesStatement? Statement);

/// <summary>标记已结的各种结果。</summary>
public enum StatementSettleOutcome
{
    /// <summary>标上了。</summary>
    Settled,

    /// <summary>没有这张结算单。</summary>
    NotFound,

    /// <summary>还没出完,不能结。</summary>
    NotIssued,

    /// <summary>之前已经标过。</summary>
    AlreadySettled,

    /// <summary>合计与账行对不上,不许结。</summary>
    TotalsMismatch
}
