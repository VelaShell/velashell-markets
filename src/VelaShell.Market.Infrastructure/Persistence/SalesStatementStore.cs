using System.Runtime.CompilerServices;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using MongoDB.Driver.Linq;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>还有账行没进结算单的一组:一个插件的一个币种。</summary>
/// <param name="PluginId">插件 id。</param>
/// <param name="Currency">币种。</param>
public sealed record SalesOpenGroup(string PluginId, string Currency);

/// <summary>
/// 结算单的读写。每一步都是单文档原子写(盖章那一步是逐个订单各自原子),不用多文档事务;
/// 因此中途断在任何一步,库里都是一个说得清的状态,重跑即可补完。
///
/// 结算单的写入只有三种,都在这里:新建(合计为零)、写合计、标记已结。后两种各带状态前提,
/// 所以合计只写得进去一次,之后没有任何一条路能再改它。
/// </summary>
public interface ISalesStatementStore
{
    /// <summary>哪些插件的哪些币种还有「入账时间早于 <paramref name="periodEnd" />、没进结算单、订单没作废」的账行。</summary>
    Task<IReadOnlyList<SalesOpenGroup>> FindOpenGroupsAsync(DateTime periodEnd, CancellationToken cancellationToken);

    /// <summary>账期不晚于 <paramref name="upToPeriod" /> 的未完成(building)结算单,账期早的在前。</summary>
    Task<IReadOnlyList<SalesStatement>> FindUnfinishedAsync(string upToPeriod, CancellationToken cancellationToken);

    /// <summary>按主键取插件;没有返回 null。</summary>
    Task<Plugin?> FindPluginAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>按主键取结算单;没有返回 null。</summary>
    Task<SalesStatement?> FindAsync(string statementId, CancellationToken cancellationToken);

    /// <summary>新建一张结算单。已经有同主键的返回 false,原有的那张一个字段都不动。</summary>
    Task<bool> BeginAsync(SalesStatement statement, CancellationToken cancellationToken);

    /// <summary>
    /// 把符合条件的账行全部归到这张单名下。已经归到任何一张单名下的行不动 —— 一行只盖一次章。
    /// </summary>
    /// <param name="statement">结算单;只用到插件、币种、账期结束时刻与主键。</param>
    /// <param name="cancellationToken">取消。</param>
    Task StampLinesAsync(SalesStatement statement, CancellationToken cancellationToken);

    /// <summary>已经归到这张单名下的全部账行。</summary>
    IAsyncEnumerable<SalesLine> ReadLinesAsync(SalesStatement statement, CancellationToken cancellationToken);

    /// <summary>
    /// 写合计并转为「已出单」。只有这张单还是 building 时才写,否则返回 false、什么也不动。
    /// </summary>
    /// <param name="statement">结算单;写入的是它的五个合计、<see cref="SalesStatement.IssuedAt" /> 与 <see cref="SalesStatement.IssuedBySubject" />。</param>
    /// <param name="cancellationToken">取消。</param>
    Task<bool> IssueAsync(SalesStatement statement, CancellationToken cancellationToken);

    /// <summary>标记已结。只有这张单是 issued 时才写,否则返回 false、什么也不动。</summary>
    Task<bool> SettleAsync(
        string statementId, DateTime settledAt, string subject, string paymentRef, string? note, CancellationToken cancellationToken);

    /// <summary>按账期、状态列结算单(给 null 就不按它筛),新账期在前。页码从 1 起。</summary>
    Task<(long Total, IReadOnlyList<SalesStatement> Items)> ListAsync(
        string? period, string? status, int page, int size, CancellationToken cancellationToken);

    /// <summary>一个账期的全部结算单。</summary>
    Task<IReadOnlyList<SalesStatement>> ListPeriodAsync(string period, CancellationToken cancellationToken);
}

/// <summary>结算单的 Mongo 实现。</summary>
public sealed class SalesStatementStore(MarketDbContext db) : ISalesStatementStore
{
    private static readonly FilterDefinitionBuilder<SalesOrder> OrderFilter = Builders<SalesOrder>.Filter;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesOpenGroup>> FindOpenGroupsAsync(DateTime periodEnd, CancellationToken cancellationToken)
    {
        var groups = await db.SalesOrders.Aggregate()
                             .Match(HasOpenLineBefore(periodEnd))
                             .Group(o => new { o.PluginId, o.Currency }, g => new { g.Key.PluginId, g.Key.Currency })
                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            .. groups.OrderBy(g => g.PluginId, StringComparer.Ordinal).ThenBy(g => g.Currency, StringComparer.Ordinal)
                     .Select(g => new SalesOpenGroup(g.PluginId, g.Currency))
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesStatement>> FindUnfinishedAsync(string upToPeriod, CancellationToken cancellationToken) =>
        // 账期是定长的 yyyy-MM,按字符串比较就是按时间比较。
        await db.SalesStatements.Find(Builders<SalesStatement>.Filter.And(
                    Builders<SalesStatement>.Filter.Eq(s => s.Status, SalesStatementStatus.Building),
                    Builders<SalesStatement>.Filter.Lte(s => s.Period, upToPeriod)))
                .SortBy(s => s.Period).ThenBy(s => s.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Plugin?> FindPluginAsync(string pluginId, CancellationToken cancellationToken) =>
        await db.Plugins.Find(p => p.Id == pluginId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<SalesStatement?> FindAsync(string statementId, CancellationToken cancellationToken) =>
        await db.SalesStatements.Find(s => s.Id == statementId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> BeginAsync(SalesStatement statement, CancellationToken cancellationToken)
    {
        try
        {
            // 直接插,让 _id 去判重:先查再插的话,两个管理员同时出单会各插一张。
            await db.SalesStatements.InsertOneAsync(statement, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        // 撞主键的同时还报了写关注错误的不算:已有的那张也没落稳,不能接着它往下出。
        catch (MongoWriteException ex) when (ex is { WriteError.Category: ServerErrorCategory.DuplicateKey, WriteConcernError: null })
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task StampLinesAsync(SalesStatement statement, CancellationToken cancellationToken)
    {
        FilterDefinition<SalesOrder> orders = OrderFilter.And(
            OrderFilter.Eq(o => o.PluginId, statement.PluginId),
            OrderFilter.Eq(o => o.Currency, statement.Currency),
            HasOpenLineBefore(statement.PeriodEnd));
        // 上面挑的是订单,这里再挑订单里的行 —— 两处条件必须一致。少了 statementId == null,
        // 已经算进别的单的行会被改到这张单名下,那张单的合计从此对不上。
        // 字段名向类映射要,不手写:EasilyNET 的约定会把它改成驼峰,而写错字段名 Mongo 不报错。
        BsonDocumentArrayFilterDefinition<BsonDocument> openLine = new(new()
        {
            { $"line.{LineElement(nameof(SalesLine.StatementId))}", BsonNull.Value },
            { $"line.{LineElement(nameof(SalesLine.PostedAt))}", new BsonDocument("$lt", statement.PeriodEnd) }
        });
        await db.SalesOrders.UpdateManyAsync(
            orders,
            Builders<SalesOrder>.Update.Set(o => o.Lines.AllMatchingElements("line").StatementId, statement.Id),
            new UpdateOptions { ArrayFilters = [openLine] },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SalesLine> ReadLinesAsync(
        SalesStatement statement, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using IAsyncCursor<SalesOrder> cursor = await db.SalesOrders
            .Find(o => o.PluginId == statement.PluginId && o.Lines.Any(l => l.StatementId == statement.Id))
            .ToCursorAsync(cancellationToken).ConfigureAwait(false);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            // 一张订单的几行可以分属几张单(月末买、下月退),只要属于这一张的。
            foreach (SalesLine line in cursor.Current.SelectMany(o => o.Lines)
                                             .Where(l => string.Equals(l.StatementId, statement.Id, StringComparison.Ordinal)))
            {
                yield return line;
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> IssueAsync(SalesStatement statement, CancellationToken cancellationToken)
    {
        UpdateResult result = await db.SalesStatements.UpdateOneAsync(
            s => s.Id == statement.Id && s.Status == SalesStatementStatus.Building,
            Builders<SalesStatement>.Update
                                    .Set(s => s.SaleCount, statement.SaleCount)
                                    .Set(s => s.RefundCount, statement.RefundCount)
                                    .Set(s => s.GrossMinor, statement.GrossMinor)
                                    .Set(s => s.RefundedMinor, statement.RefundedMinor)
                                    .Set(s => s.CommissionMinor, statement.CommissionMinor)
                                    .Set(s => s.IssuedAt, statement.IssuedAt)
                                    .Set(s => s.IssuedBySubject, statement.IssuedBySubject)
                                    .Set(s => s.Status, SalesStatementStatus.Issued),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    /// <inheritdoc />
    public async Task<bool> SettleAsync(
        string statementId, DateTime settledAt, string subject, string paymentRef, string? note, CancellationToken cancellationToken)
    {
        UpdateResult result = await db.SalesStatements.UpdateOneAsync(
            s => s.Id == statementId && s.Status == SalesStatementStatus.Issued,
            Builders<SalesStatement>.Update
                                    .Set(s => s.SettledAt, settledAt)
                                    .Set(s => s.SettledBySubject, subject)
                                    .Set(s => s.PaymentRef, paymentRef)
                                    .Set(s => s.SettleNote, note)
                                    .Set(s => s.Status, SalesStatementStatus.Settled),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.ModifiedCount == 1;
    }

    /// <inheritdoc />
    public async Task<(long Total, IReadOnlyList<SalesStatement> Items)> ListAsync(
        string? period, string? status, int page, int size, CancellationToken cancellationToken)
    {
        FilterDefinitionBuilder<SalesStatement> f = Builders<SalesStatement>.Filter;
        FilterDefinition<SalesStatement> filter = f.Empty;
        if (period is not null)
        {
            filter &= f.Eq(s => s.Period, period);
        }
        if (status is not null)
        {
            filter &= f.Eq(s => s.Status, status);
        }
        long total = await db.SalesStatements.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        List<SalesStatement> items = await db.SalesStatements.Find(filter)
                                             .SortByDescending(s => s.Period).ThenBy(s => s.Id)
                                             .Skip((page - 1) * size).Limit(size)
                                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        return (total, items);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesStatement>> ListPeriodAsync(string period, CancellationToken cancellationToken) =>
        await db.SalesStatements.Find(s => s.Period == period).SortBy(s => s.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

    private static FilterDefinition<SalesOrder> HasOpenLineBefore(DateTime periodEnd) =>
        OrderFilter.And(
            OrderFilter.Eq(o => o.VoidedAt, null),
            OrderFilter.ElemMatch(o => o.Lines, l => l.StatementId == null && l.PostedAt < periodEnd));

    private static string LineElement(string member) =>
        BsonClassMap.LookupClassMap(typeof(SalesLine)).GetMemberMap(member).ElementName;
}
