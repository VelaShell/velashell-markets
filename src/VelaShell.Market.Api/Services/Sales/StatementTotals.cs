using VelaShell.Market.Domain;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>要计入结算单的一条账行。</summary>
/// <param name="Kind">种类,见 <see cref="SalesLineKind" />。</param>
/// <param name="AmountMinor">金额,销售为正、退款为负。</param>
/// <param name="CommissionMinor">佣金,与金额同号。</param>
public readonly record struct StatementLine(string Kind, long AmountMinor, long CommissionMinor);

/// <summary>结算单的合计。</summary>
/// <param name="SaleCount">销售笔数。</param>
/// <param name="RefundCount">退款笔数。</param>
/// <param name="GrossMinor">销售总额,恒不小于 0。</param>
/// <param name="RefundedMinor">退款总额,恒不小于 0(账行里退款是负数,这里取反)。</param>
/// <param name="CommissionMinor">佣金净额,**可为负**。</param>
public readonly record struct StatementTotals(int SaleCount, int RefundCount, long GrossMinor, long RefundedMinor, long CommissionMinor)
{
    /// <summary>
    /// 求和。遇到不认识的种类、符号不对的行或溢出都直接抛:合计写进结算单之后就不能改了,
    /// 出不了单可以查、可以重来,出了一张错的单不行。
    /// </summary>
    public static StatementTotals Sum(IEnumerable<StatementLine> lines)
    {
        int sales = 0, refunds = 0;
        long gross = 0, refunded = 0, commission = 0;
        checked
        {
            foreach (StatementLine line in lines)
            {
                switch (line.Kind)
                {
                    case SalesLineKind.Sale when line is { AmountMinor: > 0, CommissionMinor: >= 0 }:
                        sales++;
                        gross += line.AmountMinor;
                        break;
                    case SalesLineKind.Refund when line is { AmountMinor: < 0, CommissionMinor: <= 0 }:
                        refunds++;
                        refunded -= line.AmountMinor;
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"账行不合法:种类 {line.Kind},金额 {line.AmountMinor},佣金 {line.CommissionMinor}。");
                }
                commission += line.CommissionMinor;
            }
        }
        return new(sales, refunds, gross, refunded, commission);
    }
}
