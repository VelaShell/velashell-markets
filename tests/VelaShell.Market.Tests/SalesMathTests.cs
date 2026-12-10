using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>佣金的取整与退款冲回。</summary>
[TestClass]
public class SalesMathTests
{
    /// <summary>四舍五入到最小货币单位,恰好一半时进位。</summary>
    [TestMethod]
    // 恰好一半 / 差一点点 / 多一点点
    [DataRow(1L, 5000, 1L)]
    [DataRow(1L, 4999, 0L)]
    [DataRow(1L, 5001, 1L)]
    [DataRow(4L, 1000, 0L)]
    [DataRow(5L, 1000, 1L)]
    [DataRow(15L, 1000, 2L)]
    [DataRow(14999L, 1, 1L)]
    [DataRow(15000L, 1, 2L)]
    // 除不尽的比例
    [DataRow(3L, 3333, 1L)]
    [DataRow(100L, 3333, 33L)]
    [DataRow(9999L, 1234, 1234L)]
    // 0 金额
    [DataRow(0L, 0, 0L)]
    [DataRow(0L, 10000, 0L)]
    public void Commission_RoundsHalfUp(long amount, int rate, long expected)
    {
        Assert.AreEqual(expected, SalesMath.Commission(amount, rate));
    }

    [TestMethod]
    [DataRow(1L)]
    [DataRow(99L)]
    [DataRow(1_000_000_000_000L)]
    public void Commission_AtTheRateBounds(long amount)
    {
        Assert.AreEqual(0, SalesMath.Commission(amount, 0), "比例 0 = 不分成");
        Assert.AreEqual(amount, SalesMath.Commission(amount, 10000), "比例 100% = 全额,一分不差");
    }

    /// <summary>金额到上限仍然精确(乘积超出 32 位与双精度的整数范围)。</summary>
    [TestMethod]
    [DataRow(1_000_000_000_000L, 9999, 999_900_000_000L)]
    [DataRow(1_000_000_000_000L, 1, 100_000_000L)]
    [DataRow(999_999_999_999L, 9999, 999_899_999_999L)]
    [DataRow(999_999_999_999L, 3333, 333_300_000_000L)]
    public void Commission_IsExactForLargeAmounts(long amount, int rate, long expected)
    {
        Assert.AreEqual(expected, SalesMath.Commission(amount, rate));
    }

    [TestMethod]
    [DataRow(-1L, 1000)]
    [DataRow(long.MinValue, 1000)]
    [DataRow(1_000_000_000_001L, 1000)]
    [DataRow(long.MaxValue, 1000)]
    [DataRow(100L, -1)]
    [DataRow(100L, 10001)]
    [DataRow(100L, int.MaxValue)]
    public void Commission_RejectsOutOfRangeInput(long amount, int rate)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SalesMath.Commission(amount, rate));
    }

    [TestMethod]
    public void RefundCommission_RejectsOutOfRangeInput()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SalesMath.RefundCommission(10, 9, 1000), "累计已退不会变小");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SalesMath.RefundCommission(-1, 5, 1000));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SalesMath.RefundCommission(0, SalesMath.MaxAmountMinor + 1, 1000));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SalesMath.RefundCommission(0, 5, 10001));
    }

    /// <summary>
    /// 逐笔单算会出错的最小例子:3 分、五成,佣金 2 分。每笔退 1 分,单算每笔都冲 1 分,
    /// 合计 3 分,比当初分出去的还多。按累计之差算则是 1、0、1。
    /// </summary>
    [TestMethod]
    public void RefundCommission_IsTheDifferenceOfCumulatives()
    {
        Assert.AreEqual(2, SalesMath.Commission(3, 5000));
        Assert.AreEqual(1, SalesMath.RefundCommission(0, 1, 5000));
        Assert.AreEqual(0, SalesMath.RefundCommission(1, 2, 5000));
        Assert.AreEqual(1, SalesMath.RefundCommission(2, 3, 5000));
    }

    /// <summary>小金额的**每一种**拆法 × 一组比例:退满后冲回的总和恰等于原佣金。</summary>
    [TestMethod]
    public void FullRefund_ReversesExactlyTheCommission_ForEverySplit()
    {
        int checkedSplits = 0;
        for (int gross = 1; gross <= 11; gross++)
        {
            // 在 gross-1 个缝里任选切点,每个位掩码对应一种拆法。
            for (int cuts = 0; cuts < 1 << (gross - 1); cuts++)
            {
                List<long> parts = [];
                long part = 0;
                for (int i = 0; i < gross; i++)
                {
                    part++;
                    if (i == gross - 1 || (cuts >> i & 1) == 1)
                    {
                        parts.Add(part);
                        part = 0;
                    }
                }
                foreach (int rate in (int[])[0, 1, 499, 500, 1000, 1234, 3333, 4999, 5000, 5001, 6667, 9999, 10000])
                {
                    AssertFullyReversed(gross, parts, rate);
                }
                checkedSplits++;
            }
        }
        Assert.AreEqual(2047, checkedSplits);
    }

    /// <summary>大金额的随机拆法(种子固定,失败可复现)。</summary>
    [TestMethod]
    public void FullRefund_ReversesExactlyTheCommission_ForLargeRandomSplits()
    {
        Random random = new(20260131);
        for (int round = 0; round < 2000; round++)
        {
            long gross = random.NextInt64(1, SalesMath.MaxAmountMinor + 1);
            int rate = random.Next(0, SalesMath.MaxRateBps + 1);
            List<long> parts = [];
            long left = gross;
            while (left > 0)
            {
                long part = parts.Count == 40 ? left : random.NextInt64(1, left + 1);
                parts.Add(part);
                left -= part;
            }
            AssertFullyReversed(gross, parts, rate);
        }
    }

    private static void AssertFullyReversed(long gross, List<long> parts, int rate)
    {
        long commission = SalesMath.Commission(gross, rate);
        long refunded = 0, reversed = 0;
        foreach (long part in parts)
        {
            long line = SalesMath.RefundCommission(refunded, refunded + part, rate);
            refunded += part;
            reversed += line;
            string where = $"全额 {gross},比例 {rate},拆成 {string.Join('+', parts)},退到 {refunded}";
            Assert.IsGreaterThanOrEqualTo(0L, line, where);
            Assert.IsLessThanOrEqualTo(part, line, where);
            Assert.IsLessThanOrEqualTo(commission, reversed, where);
        }
        Assert.AreEqual(gross, refunded);
        Assert.AreEqual(commission, reversed, $"全额 {gross},比例 {rate},拆成 {string.Join('+', parts)}");
    }
}
