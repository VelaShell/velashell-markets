using MongoDB.Driver;
using MongoDB.Driver.Linq;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Infrastructure.Persistence;

/// <summary>一个插件、一个币种还没进结算单的合计。作废的订单不算在内。</summary>
/// <param name="PluginId">插件 id。</param>
/// <param name="Currency">币种。</param>
/// <param name="SaleCount">销售笔数。</param>
/// <param name="RefundCount">退款笔数。</param>
/// <param name="GrossMinor">销售总额,恒不小于 0。</param>
/// <param name="RefundedMinor">退款总额,恒不小于 0。</param>
/// <param name="CommissionMinor">佣金净额,**可为负**。</param>
public sealed record SalesOpenTotals(
    string PluginId, string Currency, int SaleCount, int RefundCount, long GrossMinor, long RefundedMinor, long CommissionMinor);

/// <summary>一个币种已出、开发者还没付给平台的结算单合计。</summary>
/// <param name="Currency">币种。</param>
/// <param name="StatementCount">张数。</param>
/// <param name="CommissionMinor">应付给平台的佣金净额,**可为负**(账期内退款多于销售)。</param>
public sealed record SalesPayableTotals(string Currency, int StatementCount, long CommissionMinor);

/// <summary>一条账行,连同它所属订单上要一起给人看的几项。</summary>
/// <param name="OrderRef">订单号。</param>
/// <param name="Sku">商品编号。</param>
/// <param name="RateBps">订单的分成比例(万分之一)。</param>
/// <param name="Line">账行。</param>
public sealed record SalesBookedLine(string OrderRef, string? Sku, int RateBps, SalesLine Line);

/// <summary>一页结果。</summary>
/// <param name="Total">总条数(不是总页数)。</param>
/// <param name="Items">这一页。</param>
public sealed record SalesPage<T>(long Total, IReadOnlyList<T> Items);

/// <summary>销售分成的只读查询:给人看的那些列表与汇总。记账走 <see cref="ISalesLedgerStore" />,不走这里。</summary>
public interface ISalesQueryStore
{
    /// <summary>一个插件的全部上报公钥(含已吊销),先登记的在前。</summary>
    Task<IReadOnlyList<SalesReporter>> GetReportersAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>这些插件各自还没进结算单的合计,按币种分开;没有未结账行的插件不出现。</summary>
    Task<IReadOnlyList<SalesOpenTotals>> GetOpenTotalsAsync(IReadOnlyCollection<string> pluginIds, CancellationToken cancellationToken);

    /// <summary>插件归属人的身份主体;没有这个插件返回 null。</summary>
    Task<string?> FindOwnerAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>一个插件已出、还没付的结算单合计,按币种分开。</summary>
    Task<IReadOnlyList<SalesPayableTotals>> GetPayableTotalsAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>一个插件的订单,新的在前。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="open">true = 只要还有账行没进结算单的;false = 只要其余的(全进了单,或已作废);null = 都要。</param>
    /// <param name="skip">跳过几条。</param>
    /// <param name="take">取几条。</param>
    /// <param name="cancellationToken">取消。</param>
    Task<SalesPage<SalesOrder>> ListOrdersAsync(string pluginId, bool? open, int skip, int take, CancellationToken cancellationToken);

    /// <summary>一个插件的结算单,账期近的在前。</summary>
    Task<SalesPage<SalesStatement>> ListStatementsAsync(string pluginId, int skip, int take, CancellationToken cancellationToken);

    /// <summary>一个插件的某张结算单;没有,或者是别的插件的,返回 null。</summary>
    Task<SalesStatement?> FindStatementAsync(string pluginId, string statementId, CancellationToken cancellationToken);

    /// <summary>一张结算单收了哪些账行,先入账的在前。</summary>
    Task<SalesPage<SalesBookedLine>> ListStatementLinesAsync(
        string pluginId, string statementId, int skip, int take, CancellationToken cancellationToken);
}

/// <summary>只读查询的 Mongo 实现。</summary>
/// <remarks>
/// 凡是带时间的都取整个文档(或整条账行)而不是挑字段:挑字段会绕开类映射上的 Utc 标注,时间读出来变成本地时间。
/// </remarks>
public sealed class SalesQueryStore(MarketDbContext db) : ISalesQueryStore
{
    // 没作废、并且至少有一行还没进结算单的订单。
    private static FilterDefinition<SalesOrder> HasOpenLines =>
        Builders<SalesOrder>.Filter.Eq(o => o.VoidedAt, null)
        & Builders<SalesOrder>.Filter.ElemMatch(o => o.Lines, l => l.StatementId == null);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesReporter>> GetReportersAsync(string pluginId, CancellationToken cancellationToken) =>
        await db.SalesReporters.Find(r => r.PluginId == pluginId)
                .SortBy(r => r.AddedAt).ThenBy(r => r.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesOpenTotals>> GetOpenTotalsAsync(
        IReadOnlyCollection<string> pluginIds, CancellationToken cancellationToken)
    {
        FilterDefinition<SalesOrder> open = Builders<SalesOrder>.Filter.In(o => o.PluginId, pluginIds) & HasOpenLines;
        // 在库里汇总:未结的订单可能很多,不该全搬回来加。
        var groups = await db.SalesOrders.AsQueryable()
                             .Where(_ => open.Inject())
                             .SelectMany(o => o.Lines, (o, l) => new { o.PluginId, o.Currency, Line = l })
                             // 一张订单可以一部分行已进单(销售)、一部分还没有(后来的退款),所以拆开后还要再筛一遍。
                             .Where(x => x.Line.StatementId == null)
                             .GroupBy(x => new { x.PluginId, x.Currency, x.Line.Kind })
                             .Select(g => new
                             {
                                 g.Key,
                                 Count = g.Count(),
                                 Amount = g.Sum(x => x.Line.AmountMinor),
                                 Commission = g.Sum(x => x.Line.CommissionMinor)
                             })
                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            .. groups.GroupBy(g => (g.Key.PluginId, g.Key.Currency))
                     .Select(same =>
                     {
                         var sale = same.SingleOrDefault(g => g.Key.Kind == SalesLineKind.Sale);
                         var refund = same.SingleOrDefault(g => g.Key.Kind == SalesLineKind.Refund);
                         return new SalesOpenTotals(
                             same.Key.PluginId, same.Key.Currency,
                             sale?.Count ?? 0, refund?.Count ?? 0,
                             sale?.Amount ?? 0, -(refund?.Amount ?? 0),
                             same.Sum(g => g.Commission));
                     })
                     .OrderBy(t => t.PluginId, StringComparer.Ordinal)
                     .ThenBy(t => t.Currency, StringComparer.Ordinal)
        ];
    }

    /// <inheritdoc />
    public async Task<string?> FindOwnerAsync(string pluginId, CancellationToken cancellationToken) =>
        await db.Plugins.Find(p => p.Id == pluginId).Project(p => p.OwnerSubject)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<SalesPayableTotals>> GetPayableTotalsAsync(string pluginId, CancellationToken cancellationToken)
    {
        // 正在生成的合计还没写,已结的不再是应付,都不算。
        var groups = await db.SalesStatements.AsQueryable()
                             .Where(s => s.PluginId == pluginId && s.Status == SalesStatementStatus.Issued)
                             .GroupBy(s => s.Currency)
                             .Select(g => new { g.Key, Count = g.Count(), Commission = g.Sum(s => s.CommissionMinor) })
                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. groups.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new SalesPayableTotals(g.Key, g.Count, g.Commission))];
    }

    /// <inheritdoc />
    public async Task<SalesPage<SalesOrder>> ListOrdersAsync(
        string pluginId, bool? open, int skip, int take, CancellationToken cancellationToken)
    {
        FilterDefinitionBuilder<SalesOrder> f = Builders<SalesOrder>.Filter;
        FilterDefinition<SalesOrder> filter = f.Eq(o => o.PluginId, pluginId);
        if (open is not null)
        {
            filter &= open.Value ? HasOpenLines : f.Not(HasOpenLines);
        }
        long total = await db.SalesOrders.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        List<SalesOrder> items = await db.SalesOrders.Find(filter)
                                         // 入账时间会撞,不补一个主键的话,翻页时同一张可能出现两次、另一张一次都没有。
                                         .SortByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
                                         .Skip(skip).Limit(take)
                                         .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new(total, items);
    }

    /// <inheritdoc />
    public async Task<SalesPage<SalesStatement>> ListStatementsAsync(
        string pluginId, int skip, int take, CancellationToken cancellationToken)
    {
        FilterDefinition<SalesStatement> filter = Builders<SalesStatement>.Filter.Eq(s => s.PluginId, pluginId);
        long total = await db.SalesStatements.CountDocumentsAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        List<SalesStatement> items = await db.SalesStatements.Find(filter)
                                             .SortByDescending(s => s.Period).ThenBy(s => s.Id)
                                             .Skip(skip).Limit(take)
                                             .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new(total, items);
    }

    /// <inheritdoc />
    public async Task<SalesStatement?> FindStatementAsync(string pluginId, string statementId, CancellationToken cancellationToken) =>
        await db.SalesStatements.Find(s => s.Id == statementId && s.PluginId == pluginId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<SalesPage<SalesBookedLine>> ListStatementLinesAsync(
        string pluginId, string statementId, int skip, int take, CancellationToken cancellationToken)
    {
        var lines = db.SalesOrders.AsQueryable()
                      .Where(o => o.PluginId == pluginId && o.Lines.Any(l => l.StatementId == statementId))
                      .SelectMany(o => o.Lines, (o, l) => new { o.OrderRef, o.Sku, o.RateBps, Line = l })
                      .Where(x => x.Line.StatementId == statementId);
        int total = await lines.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await lines.OrderBy(x => x.Line.PostedAt).ThenBy(x => x.OrderRef).ThenBy(x => x.Line.Key)
                               .Skip(skip).Take(take)
                               .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new(total, [.. items.Select(x => new SalesBookedLine(x.OrderRef, x.Sku, x.RateBps, x.Line))]);
    }
}
