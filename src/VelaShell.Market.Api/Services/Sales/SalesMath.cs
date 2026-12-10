namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 佣金的算法。全程 64 位整数、最小货币单位,没有浮点。
///
/// 越界的输入一律抛异常而不是凑合着算:上报的数字在进到这里之前已经校验过,
/// 走到这里还越界就是程序错了或库里的数据坏了,这时候算出来的账不如不算。
/// </summary>
public static class SalesMath
{
    /// <summary>单笔金额上限(最小货币单位)。乘上最大比例仍远在 64 位之内,不会溢出。</summary>
    public const long MaxAmountMinor = 1_000_000_000_000;

    /// <summary>比例上限:10000 = 100%。</summary>
    public const int MaxRateBps = 10_000;

    /// <summary>按比例算佣金,四舍五入到最小货币单位。</summary>
    /// <param name="amountMinor">金额,0–<see cref="MaxAmountMinor" />。</param>
    /// <param name="rateBps">比例(万分之一),0–<see cref="MaxRateBps" />。</param>
    public static long Commission(long amountMinor, int rateBps)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amountMinor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amountMinor, MaxAmountMinor);
        ArgumentOutOfRangeException.ThrowIfNegative(rateBps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rateBps, MaxRateBps);
        return (amountMinor * rateBps + MaxRateBps / 2) / MaxRateBps;
    }

    /// <summary>
    /// 一笔退款要冲回多少佣金。刻意**不**按这一笔的金额单算 —— 逐笔取整会攒误差,
    /// 一张单拆成许多笔退完,冲回的总和会与当初的佣金差出几分。
    /// 改成「退后累计的佣金 − 退前累计的佣金」,中间项两两相消,退满时总和恰好等于原佣金。
    /// </summary>
    /// <param name="refundedBeforeMinor">这一笔之前的累计已退。</param>
    /// <param name="refundedAfterMinor">这一笔之后的累计已退,不小于之前。</param>
    /// <param name="rateBps">订单入账时快照的比例。</param>
    public static long RefundCommission(long refundedBeforeMinor, long refundedAfterMinor, int rateBps)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(refundedAfterMinor, refundedBeforeMinor);
        return Commission(refundedAfterMinor, rateBps) - Commission(refundedBeforeMinor, rateBps);
    }
}
