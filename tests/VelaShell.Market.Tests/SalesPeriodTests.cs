using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>账期的解析、边界与可否出单。</summary>
[TestClass]
public class SalesPeriodTests
{
    private static SalesPeriod Period(string text) =>
        SalesPeriod.TryParse(text, out SalesPeriod? period) ? period : throw new AssertFailedException($"{text} 应当能解析");

    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [TestMethod]
    [DataRow("2026-01", 2026, 1)]
    [DataRow("2026-12", 2026, 12)]
    [DataRow("2000-01", 2000, 1)]
    [DataRow("9998-12", 9998, 12)]
    public void TryParse_AcceptsYearMonth_AndPrintsItBack(string text, int year, int month)
    {
        SalesPeriod period = Period(text);
        Assert.AreEqual(year, period.Year);
        Assert.AreEqual(month, period.Month);
        Assert.AreEqual(text, period.ToString(), "账期会拼进主键,写法必须唯一");
        Assert.AreEqual(Period(text), period);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("2026-1")]
    [DataRow("2026-001")]
    [DataRow("2026-00")]
    [DataRow("2026-13")]
    [DataRow("2026/01")]
    [DataRow("202601")]
    [DataRow("26-01")]
    [DataRow("-026-01")]
    [DataRow("+026-01")]
    [DataRow(" 2026-01")]
    [DataRow("2026-01 ")]
    [DataRow("2026-1 ")]
    [DataRow("2026-01-01")]
    [DataRow("2026-01\0")]
    [DataRow("2026-1\0")]
    [DataRow("２０２６-０１")]
    [DataRow("1999-12")]
    [DataRow("9999-12")]
    [DataRow("0001-01")]
    public void TryParse_RejectsEverythingElse(string? text)
    {
        Assert.IsFalse(SalesPeriod.TryParse(text, out SalesPeriod? period));
        Assert.IsNull(period);
    }

    [TestMethod]
    public void End_IsTheFirstMomentOfTheNextMonth()
    {
        Assert.AreEqual(Utc(2026, 2, 1), Period("2026-01").End(0));
        Assert.AreEqual(Utc(2026, 3, 1), Period("2026-02").End(0));
        Assert.AreEqual(Utc(2028, 3, 1), Period("2028-02").End(0), "闰年");
        Assert.AreEqual(Utc(2027, 1, 1), Period("2026-12").End(0), "跨年");
        Assert.AreEqual(Utc(9999, 1, 1, 12), Period("9998-12").End(-12), "最远的账期也不越界");
        Assert.AreEqual(DateTimeKind.Utc, Period("2026-01").End(8).Kind);
    }

    /// <summary>东八区的月界比 UTC 早 8 小时,西五区晚 5 小时。</summary>
    [TestMethod]
    public void End_HonoursTheUtcOffset()
    {
        Assert.AreEqual(Utc(2026, 1, 31, 16), Period("2026-01").End(8));
        Assert.AreEqual(Utc(2026, 12, 31, 16), Period("2026-12").End(8), "跨年");
        Assert.AreEqual(Utc(2026, 2, 1, 5), Period("2026-01").End(-5));
        Assert.AreEqual(Utc(2026, 1, 31, 10), Period("2026-01").End(14));
    }

    /// <summary>结束时刻不含在本账期内:最后一刻还算本期,整点就是下一期的了。</summary>
    [TestMethod]
    public void Boundary_SplitsTheLastTickFromTheNextMonth()
    {
        DateTime end = Period("2026-01").End(8);
        DateTime lastLocalTick = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.FromHours(8)).AddTicks(-1).UtcDateTime;
        DateTime firstLocalTick = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.FromHours(8)).UtcDateTime;
        Assert.IsTrue(lastLocalTick < end);
        Assert.IsFalse(firstLocalTick < end);
        Assert.IsTrue(firstLocalTick < Period("2026-02").End(8));
    }

    [TestMethod]
    public void CanIssue_OnlyAfterTheGracePeriod()
    {
        SalesPeriod period = Period("2026-12");
        DateTime open = Utc(2027, 1, 1, 1);
        Assert.IsFalse(period.CanIssue(Utc(2026, 12, 15), 0, 60), "账期还没过完");
        Assert.IsFalse(period.CanIssue(Utc(2027, 1, 1), 0, 60), "刚过完,还在宽限期里");
        Assert.IsFalse(period.CanIssue(open.AddTicks(-1), 0, 60));
        Assert.IsTrue(period.CanIssue(open, 0, 60));
        Assert.IsTrue(period.CanIssue(Utc(2027, 6, 1), 0, 60));

        Assert.IsFalse(period.CanIssue(Utc(2026, 12, 31, 16, 59), 8, 60), "东八区:月界 16:00 再加一小时");
        Assert.IsTrue(period.CanIssue(Utc(2026, 12, 31, 17), 8, 60));

        Assert.IsTrue(period.CanIssue(Utc(2027, 1, 1), 0, 0), "宽限 0 = 过完即可");
        Assert.IsFalse(period.CanIssue(Utc(2027, 1, 1).AddTicks(-1), 0, 0));
    }

    [TestMethod]
    public void RejectsNonUtcTimes_AndOutOfRangeSettings()
    {
        SalesPeriod period = Period("2026-01");
        Assert.ThrowsExactly<ArgumentException>(() => period.CanIssue(new(2027, 1, 1, 0, 0, 0, DateTimeKind.Local), 0, 60));
        Assert.ThrowsExactly<ArgumentException>(() => period.CanIssue(new(2027, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), 0, 60));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => period.CanIssue(Utc(2027, 1, 1), 0, -1), "负的宽限等于账期没过完就能出单");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => period.End(15));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => period.End(-13));
    }
}
