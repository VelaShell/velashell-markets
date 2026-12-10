namespace VelaShell.Market.Api.Services.Sales;

/// <summary>比例历史里的一条。</summary>
/// <param name="EffectiveFrom">生效时间(UTC)。</param>
/// <param name="RateBps">比例(万分之一)。</param>
public readonly record struct RatePoint(DateTime EffectiveFrom, int RateBps);

/// <summary>比例的取值规则。</summary>
public static class RateSchedule
{
    /// <summary>
    /// 某一刻该用哪个比例:生效时间不晚于那一刻的最新一条(生效那一刻本身就算已生效)。
    /// 一条都还没生效返回 null —— 「没设过」与「明说了不分成(设成 0)」是两回事,不能混成一个 0。
    /// </summary>
    /// <param name="points">比例历史,顺序随意。</param>
    /// <param name="at">时刻(UTC)。</param>
    public static int? Resolve(IEnumerable<RatePoint> points, DateTime at)
    {
        SalesPeriod.RequireUtc(at);
        RatePoint? best = null;
        foreach (RatePoint point in points)
        {
            SalesPeriod.RequireUtc(point.EffectiveFrom);
            if (point.EffectiveFrom <= at && (best is null || point.EffectiveFrom > best.Value.EffectiveFrom))
            {
                best = point;
            }
        }
        return best?.RateBps;
    }

    /// <summary>某一刻之后最先生效的一条;没有返回 null。</summary>
    /// <param name="points">比例历史,顺序随意。</param>
    /// <param name="at">时刻(UTC)。</param>
    public static RatePoint? Next(IEnumerable<RatePoint> points, DateTime at)
    {
        SalesPeriod.RequireUtc(at);
        RatePoint? next = null;
        foreach (RatePoint point in points)
        {
            SalesPeriod.RequireUtc(point.EffectiveFrom);
            if (point.EffectiveFrom > at && (next is null || point.EffectiveFrom < next.Value.EffectiveFrom))
            {
                next = point;
            }
        }
        return next;
    }
}
