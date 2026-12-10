using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>一次上报是记账、算重复,还是拒绝。</summary>
[TestClass]
public class SalesDecisionTests
{
    private static SaleState Order(long gross = 1000, int rate = 1000, long refunded = 0, bool voided = false, string currency = "USD") =>
        new(currency, gross, rate, refunded, voided);

    // ---- 销售 ----

    [TestMethod]
    public void Sale_New_IsRecordedWithItsCommission()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, 995, 100), SaleDecision.DecideSale(null, 995, "USD", 1000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, 995, 0), SaleDecision.DecideSale(null, 995, "USD", 0), "比例是 0 也照样记账");
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, 995, 995), SaleDecision.DecideSale(null, 995, "USD", 10000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, 1_000_000_000_000, 100_000_000_000),
            SaleDecision.DecideSale(null, SalesMath.MaxAmountMinor, "USD", 1000), "上限本身可以");
    }

    /// <summary>重复的判据是金额与币种,**不看比例** —— 重试期间改过比例,也仍是同一笔。</summary>
    [TestMethod]
    public void Sale_SameAmountAndCurrency_IsDuplicate()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Duplicate), SaleDecision.DecideSale(Order(), 1000, "USD", 1000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Duplicate), SaleDecision.DecideSale(Order(), 1000, "USD", 9000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Duplicate), SaleDecision.DecideSale(Order(refunded: 1000), 1000, "USD", 1000), "退完之后重发销售也还是重复");
    }

    [TestMethod]
    public void Sale_DifferentAmountOrCurrency_Conflicts()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.AmountConflict), SaleDecision.DecideSale(Order(), 999, "USD", 1000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.AmountConflict), SaleDecision.DecideSale(Order(), 1001, "USD", 1000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.AmountConflict), SaleDecision.DecideSale(Order(), 1000, "EUR", 1000));
    }

    [TestMethod]
    public void Sale_OnAVoidedOrder_IsRejected_EvenWhenIdentical()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.OrderVoided), SaleDecision.DecideSale(Order(voided: true), 1000, "USD", 1000));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.OrderVoided), SaleDecision.DecideSale(Order(voided: true), 5, "EUR", 1000));
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(-1L)]
    [DataRow(long.MinValue)]
    [DataRow(1_000_000_000_001L)]
    [DataRow(long.MaxValue)]
    public void OutOfRangeAmounts_Throw(long amount)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideSale(null, amount, "USD", 1000));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideSale(Order(), amount, "USD", 1000));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideRefund(null, null, amount, "USD"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideRefund(Order(), null, amount, "USD"));
    }

    /// <summary>已入账的退款额要的是正数。把账行上的负数原样传进来必须当场抛,不能静默判成「金额冲突」——那会让上报方放弃这一笔。</summary>
    [TestMethod]
    [DataRow(0L)]
    [DataRow(-400L)]
    [DataRow(long.MinValue)]
    public void BookedRefund_MustBePositive(long booked)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideRefund(Order(refunded: 400), booked, 400, "USD"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideRefund(null, booked, 400, "USD"));
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(10001)]
    public void OutOfRangeRate_Throws(int rate)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SaleDecision.DecideSale(null, 100, "USD", rate));
    }

    // ---- 退款 ----

    [TestMethod]
    public void Refund_WithoutASale_IsNotFound()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.SaleNotFound), SaleDecision.DecideRefund(null, null, 100, "USD"));
    }

    [TestMethod]
    public void Refund_IsRecordedAsANegativeLine()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -1000, -100), SaleDecision.DecideRefund(Order(), null, 1000, "USD"), "全额");
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -400, -40), SaleDecision.DecideRefund(Order(), null, 400, "USD"), "部分");
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -600, -60), SaleDecision.DecideRefund(Order(refunded: 400), null, 600, "USD"), "剩下的");
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -1, 0), SaleDecision.DecideRefund(Order(), null, 1, "USD"), "小到佣金取整为 0");
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -1000, 0), SaleDecision.DecideRefund(Order(rate: 0), null, 1000, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Record, -1000, -1000), SaleDecision.DecideRefund(Order(rate: 10000), null, 1000, "USD"));
    }

    /// <summary>冲回按累计之差算:同样退 1 分,前面退过多少决定这一笔冲多少。</summary>
    [TestMethod]
    public void Refund_CommissionDependsOnWhatWasRefundedBefore()
    {
        Assert.AreEqual(-1, SaleDecision.DecideRefund(Order(gross: 3, rate: 5000, refunded: 0), null, 1, "USD").CommissionMinor);
        Assert.AreEqual(0, SaleDecision.DecideRefund(Order(gross: 3, rate: 5000, refunded: 1), null, 1, "USD").CommissionMinor);
        Assert.AreEqual(-1, SaleDecision.DecideRefund(Order(gross: 3, rate: 5000, refunded: 2), null, 1, "USD").CommissionMinor);
    }

    /// <summary>从销售开始,一分一分退到退满:佣金净额归零,再退就拒。</summary>
    [TestMethod]
    [DataRow(1L, 5000)]
    [DataRow(7L, 1234)]
    [DataRow(99L, 3333)]
    [DataRow(100L, 0)]
    [DataRow(100L, 10000)]
    [DataRow(1000L, 1)]
    public void Refund_InSingleUnits_NetsToZero(long gross, int rate)
    {
        SaleVerdict sale = SaleDecision.DecideSale(null, gross, "USD", rate);
        long net = sale.CommissionMinor;
        for (long refunded = 0; refunded < gross; refunded++)
        {
            SaleVerdict refund = SaleDecision.DecideRefund(Order(gross, rate, refunded), null, 1, "USD");
            Assert.AreEqual(SaleOutcome.Record, refund.Outcome);
            Assert.AreEqual(-1, refund.AmountMinor);
            Assert.IsLessThanOrEqualTo(0L, refund.CommissionMinor, "与金额同号");
            net += refund.CommissionMinor;
        }
        Assert.AreEqual(0, net);
        Assert.AreEqual(SaleOutcome.RefundExceedsSale, SaleDecision.DecideRefund(Order(gross, rate, gross), null, 1, "USD").Outcome);
    }

    [TestMethod]
    public void Refund_BeyondTheSale_IsRejected()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.RefundExceedsSale), SaleDecision.DecideRefund(Order(), null, 1001, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.RefundExceedsSale), SaleDecision.DecideRefund(Order(refunded: 400), null, 601, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.RefundExceedsSale),
            SaleDecision.DecideRefund(Order(gross: SalesMath.MaxAmountMinor, refunded: SalesMath.MaxAmountMinor), null, SalesMath.MaxAmountMinor, "USD"), "上限处也不溢出");
    }

    /// <summary>退满之后把最后那笔重发一遍:是重复,不是超退 —— 否则上报方会把一笔已经成功的退款当成失败。</summary>
    [TestMethod]
    public void Refund_SameRefAndAmount_IsDuplicate_EvenWhenFullyRefunded()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Duplicate), SaleDecision.DecideRefund(Order(refunded: 400), 400, 400, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.Duplicate), SaleDecision.DecideRefund(Order(refunded: 1000), 1000, 1000, "USD"));
    }

    [TestMethod]
    public void Refund_SameRefWithADifferentAmount_Conflicts()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.AmountConflict), SaleDecision.DecideRefund(Order(refunded: 400), 400, 401, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.AmountConflict), SaleDecision.DecideRefund(Order(refunded: 400), 400, 5000, "USD"), "冲突先于超退");
    }

    [TestMethod]
    public void Refund_InAnotherCurrency_IsRejected()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.CurrencyMismatch), SaleDecision.DecideRefund(Order(), null, 100, "EUR"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.CurrencyMismatch), SaleDecision.DecideRefund(Order(), null, 100, "usd"), "币种按原样比");
    }

    [TestMethod]
    public void Refund_OnAVoidedOrder_IsRejected_EvenWhenIdentical()
    {
        Assert.AreEqual(new SaleVerdict(SaleOutcome.OrderVoided), SaleDecision.DecideRefund(Order(voided: true), null, 100, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.OrderVoided), SaleDecision.DecideRefund(Order(refunded: 100, voided: true), 100, 100, "USD"));
        Assert.AreEqual(new SaleVerdict(SaleOutcome.OrderVoided), SaleDecision.DecideRefund(Order(voided: true), null, 100, "EUR"));
    }
}
