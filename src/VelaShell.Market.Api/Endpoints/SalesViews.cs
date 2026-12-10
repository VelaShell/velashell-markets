using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>审核台与归属人页共用的应答形状。</summary>
internal static class SalesViews
{
    /// <summary>还没生效的下一条比例;没有为 null。</summary>
    public static object? NextRate(RatePoint? point) => point is { } p ? new { p.RateBps, p.EffectiveFrom } : null;

    /// <summary>一页。</summary>
    public static object Page<T>(SalesPage<T> page, SalesPaging paging, Func<T, object> view) =>
        new { page.Total, paging.Page, paging.Size, items = page.Items.Select(view) };

    /// <summary>一个币种还没进结算单的合计。</summary>
    public static object Open(SalesOpenTotals totals) =>
        new { totals.Currency, totals.SaleCount, totals.RefundCount, totals.GrossMinor, totals.RefundedMinor, totals.CommissionMinor };
}

/// <summary>翻页参数。</summary>
/// <param name="Page">第几页,从 1 起。</param>
/// <param name="Size">一页几条。</param>
internal readonly record struct SalesPaging(int Page, int Size)
{
    private const int MaxSize = 100;

    /// <summary>要跳过几条。页码大得离谱时封顶,不许溢出成负数。</summary>
    public int Skip => (int)Math.Min((Page - 1L) * Size, int.MaxValue);

    /// <summary>把请求里的值收进合理范围。</summary>
    public static SalesPaging Of(int page, int size) => new(Math.Max(1, page), Math.Clamp(size, 1, MaxSize));
}
