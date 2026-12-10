using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 账期:一个自然月,写作 <c>yyyy-MM</c>。月份从哪一刻切开由时区偏移决定(<c>Sales:PeriodUtcOffsetHours</c>)。
/// </summary>
public sealed record SalesPeriod
{
    /// <summary>时区偏移的下限(小时)。</summary>
    public const int MinUtcOffsetHours = -12;

    /// <summary>时区偏移的上限(小时)。</summary>
    public const int MaxUtcOffsetHours = 14;

    // 两头各留出余地,免得加一个月或换算时区时越出 DateTime 的范围。
    private const int MinYear = 2000;
    private const int MaxYear = 9998;

    private SalesPeriod(int year, int month)
    {
        Year = year;
        Month = month;
    }

    /// <summary>年。</summary>
    public int Year { get; }

    /// <summary>月,1–12。</summary>
    public int Month { get; }

    /// <summary>解析 <c>yyyy-MM</c>。只认这一种写法:它会拼进结算单的主键,写法一多就会出现同一个月的两张单。</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SalesPeriod? period)
    {
        period = null;
        if (!DateTime.TryParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime month)
            || month.Year is < MinYear or > MaxYear)
        {
            return false;
        }
        period = new(month.Year, month.Month);
        return true;
    }

    /// <summary>账期的结束时刻(UTC,**不含**):下个月的第一刻。</summary>
    public DateTime End(int utcOffsetHours)
    {
        RequireOffset(utcOffsetHours);
        return new DateTime(Year, Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1).AddHours(-utcOffsetHours);
    }

    /// <summary>
    /// 这个账期现在能不能出单:账期已过完,并且又过了宽限时间。
    /// 必须等到「不可能再有入账时间落在账期内的新行」才许出,否则出完单之后还会冒出本该算进去的行。
    /// </summary>
    /// <param name="now">当前时刻(市场时钟,UTC)。</param>
    /// <param name="utcOffsetHours">时区偏移(小时)。</param>
    /// <param name="graceMinutes">宽限时间(分钟),不能为负。</param>
    public bool CanIssue(DateTime now, int utcOffsetHours, int graceMinutes)
    {
        RequireUtc(now);
        ArgumentOutOfRangeException.ThrowIfNegative(graceMinutes);
        return now >= End(utcOffsetHours).AddMinutes(graceMinutes);
    }

    /// <summary><c>yyyy-MM</c>。</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Year:D4}-{Month:D2}");

    /// <summary>
    /// 记账用的时刻必须是 UTC。DateTime 的比较不看 Kind,混进一个本地时间不会报错,
    /// 只会让账期或比例的边界静默错开几个小时 —— 宁可当场抛。
    /// </summary>
    internal static void RequireUtc(DateTime value, [CallerArgumentExpression(nameof(value))] string? name = null)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("记账用的时刻必须是 UTC。", name);
        }
    }

    private static void RequireOffset(int utcOffsetHours)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(utcOffsetHours, MinUtcOffsetHours);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(utcOffsetHours, MaxUtcOffsetHours);
    }
}
