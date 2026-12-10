namespace VelaShell.Market.Api.Services.Sales;

/// <summary>一次上报该怎么处理。</summary>
public enum SaleOutcome
{
    /// <summary>记一条新账行。</summary>
    Record,

    /// <summary>已经记过同样的一条,不再记(重复上报)。</summary>
    Duplicate,

    /// <summary>同一个编号已经按别的金额或币种入账,不可改写。</summary>
    AmountConflict,

    /// <summary>订单已作废。</summary>
    OrderVoided,

    /// <summary>退款对应的销售还没有上报。</summary>
    SaleNotFound,

    /// <summary>退款的币种与订单不同。</summary>
    CurrencyMismatch,

    /// <summary>累计退款会超过订单全额。</summary>
    RefundExceedsSale
}

/// <summary>判定所需的订单现状。</summary>
/// <param name="Currency">订单币种。</param>
/// <param name="GrossMinor">订单全额。</param>
/// <param name="RateBps">入账时快照的比例。</param>
/// <param name="RefundedMinor">累计已退。</param>
/// <param name="IsVoided">是否已作废。</param>
public readonly record struct SaleState(string Currency, long GrossMinor, int RateBps, long RefundedMinor, bool IsVoided);

/// <summary>判定结果。</summary>
/// <param name="Outcome">怎么处理。</param>
/// <param name="AmountMinor">要记的账行金额(销售为正、退款为负);不是 <see cref="SaleOutcome.Record" /> 时为 0。</param>
/// <param name="CommissionMinor">要记的账行佣金,与金额同号;不是 <see cref="SaleOutcome.Record" /> 时为 0。</param>
public readonly record struct SaleVerdict(SaleOutcome Outcome, long AmountMinor = 0, long CommissionMinor = 0);

/// <summary>
/// 一次上报是记账、算重复,还是拒绝 —— 全部规则都在这里,与怎么读写库无关。
/// </summary>
public static class SaleDecision
{
    /// <summary>判定一次销售。</summary>
    /// <param name="existing">同一订单号已有的订单;没有为 null。</param>
    /// <param name="amountMinor">订单全额,1–<see cref="SalesMath.MaxAmountMinor" />。</param>
    /// <param name="currency">币种。</param>
    /// <param name="rateBps">入账这一刻该用的比例。</param>
    public static SaleVerdict DecideSale(SaleState? existing, long amountMinor, string currency, int rateBps)
    {
        RequireAmount(amountMinor);
        if (existing is not { } order)
        {
            return new(SaleOutcome.Record, amountMinor, SalesMath.Commission(amountMinor, rateBps));
        }
        if (order.IsVoided)
        {
            return new(SaleOutcome.OrderVoided);
        }
        return order.GrossMinor == amountMinor && string.Equals(order.Currency, currency, StringComparison.Ordinal)
            ? new(SaleOutcome.Duplicate)
            : new(SaleOutcome.AmountConflict);
    }

    /// <summary>判定一次退款。</summary>
    /// <param name="existing">对应的订单;没有为 null。</param>
    /// <param name="bookedRefundMinor">
    /// 同一退款编号已经入账的金额(**正数**,即账行金额取反);这个编号还没入过账为 null。
    /// </param>
    /// <param name="amountMinor">本次退款额,1–<see cref="SalesMath.MaxAmountMinor" />。</param>
    /// <param name="currency">币种。</param>
    public static SaleVerdict DecideRefund(SaleState? existing, long? bookedRefundMinor, long amountMinor, string currency)
    {
        RequireAmount(amountMinor);
        if (bookedRefundMinor is <= 0)
        {
            // 多半是忘了取反,把账行上的负数原样传了进来。不抛的话会判成「金额冲突」,上报方就此放弃这一笔。
            throw new ArgumentOutOfRangeException(nameof(bookedRefundMinor), bookedRefundMinor, "已入账的退款额必须是正数。");
        }
        if (existing is not { } order)
        {
            return new(SaleOutcome.SaleNotFound);
        }
        if (order.IsVoided)
        {
            return new(SaleOutcome.OrderVoided);
        }
        if (!string.Equals(order.Currency, currency, StringComparison.Ordinal))
        {
            return new(SaleOutcome.CurrencyMismatch);
        }
        // 先认重复,再看有没有超退:把退满那一笔重发一遍,必须还是「重复」而不是「超退」。
        if (bookedRefundMinor is { } booked)
        {
            return new(booked == amountMinor ? SaleOutcome.Duplicate : SaleOutcome.AmountConflict);
        }
        long refundedAfter = order.RefundedMinor + amountMinor;
        if (refundedAfter > order.GrossMinor)
        {
            return new(SaleOutcome.RefundExceedsSale);
        }
        // 比例用订单上的快照:之后改过比例,退的也是当初按旧比例分出去的那一份。
        return new(SaleOutcome.Record, -amountMinor, -SalesMath.RefundCommission(order.RefundedMinor, refundedAfter, order.RateBps));
    }

    private static void RequireAmount(long amountMinor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amountMinor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(amountMinor, SalesMath.MaxAmountMinor);
    }
}
