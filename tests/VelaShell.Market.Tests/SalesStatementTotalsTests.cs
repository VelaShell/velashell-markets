using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>结算单的合计。</summary>
[TestClass]
public class SalesStatementTotalsTests
{
    [TestMethod]
    public void NoLines_SumToZero()
    {
        Assert.AreEqual(new StatementTotals(0, 0, 0, 0, 0), StatementTotals.Sum([]));
    }

    [TestMethod]
    public void SalesAndRefunds_AreCountedApart_AndCommissionIsNet()
    {
        Assert.AreEqual(new StatementTotals(SaleCount: 2, RefundCount: 1, GrossMinor: 1500, RefundedMinor: 400, CommissionMinor: 110),
            StatementTotals.Sum([new("sale", 1000, 100), new("refund", -400, -40), new("sale", 500, 50)]));
    }

    /// <summary>销售已经进了上一张单、这个账期只有退款:合计是负的,照出。</summary>
    [TestMethod]
    public void OnlyRefunds_SumToANegativeCommission()
    {
        Assert.AreEqual(new StatementTotals(0, 2, 0, 1000, -100),
            StatementTotals.Sum([new("refund", -400, -40), new("refund", -600, -60)]));
    }

    [TestMethod]
    public void ZeroCommissionLines_AreStillCounted()
    {
        Assert.AreEqual(new StatementTotals(1, 1, 1000, 1, 0), StatementTotals.Sum([new("sale", 1000, 0), new("refund", -1, 0)]));
    }

    [TestMethod]
    public void LargeSums_AreExact()
    {
        StatementTotals totals = StatementTotals.Sum(Enumerable.Repeat(new StatementLine("sale", SalesMath.MaxAmountMinor, SalesMath.MaxAmountMinor - 1), 1_000));
        Assert.AreEqual(new StatementTotals(1_000, 0, 1_000_000_000_000_000, 0, 999_999_999_999_000), totals);
    }

    [TestMethod]
    [DataRow("sale", -1L, 0L, DisplayName = "销售金额为负")]
    [DataRow("sale", 0L, 0L, DisplayName = "销售金额为零")]
    [DataRow("sale", 100L, -1L, DisplayName = "销售佣金为负")]
    [DataRow("refund", 1L, 0L, DisplayName = "退款金额为正")]
    [DataRow("refund", 0L, 0L, DisplayName = "退款金额为零")]
    [DataRow("refund", -100L, 1L, DisplayName = "退款佣金为正")]
    [DataRow("adjustment", 100L, 10L, DisplayName = "不认识的种类")]
    [DataRow("Sale", 100L, 10L, DisplayName = "大小写不对")]
    [DataRow("", 100L, 10L, DisplayName = "种类为空")]
    public void MalformedLines_Throw(string kind, long amount, long commission)
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => StatementTotals.Sum([new("sale", 1000, 100), new(kind, amount, commission)]));
    }

    [TestMethod]
    public void Overflow_Throws_InsteadOfWrapping()
    {
        Assert.ThrowsExactly<OverflowException>(() => StatementTotals.Sum([new("sale", long.MaxValue, 0), new("sale", 1, 0)]));
        Assert.ThrowsExactly<OverflowException>(() => StatementTotals.Sum([new("refund", long.MinValue, 0)]));
    }
}
