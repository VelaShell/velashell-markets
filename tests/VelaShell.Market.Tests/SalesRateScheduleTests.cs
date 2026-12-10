using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>某一刻该用哪个比例。</summary>
[TestClass]
public class SalesRateScheduleTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>「没设过」是 null,不是 0 —— 0 是「明确说了不分成」。</summary>
    [TestMethod]
    public void NoHistory_IsNotZero()
    {
        Assert.IsNull(RateSchedule.Resolve([], T0));
        Assert.AreEqual(0, RateSchedule.Resolve([new(T0, 0)], T0));
    }

    [TestMethod]
    public void BeforeTheFirstEntry_IsNotZero()
    {
        Assert.IsNull(RateSchedule.Resolve([new(T0, 1000)], T0.AddTicks(-1)));
    }

    /// <summary>生效那一刻本身就用新比例,早一刻还是旧的。</summary>
    [TestMethod]
    public void TheEffectiveMomentItself_UsesTheNewRate()
    {
        RatePoint[] points = [new(T0, 1000), new(T0.AddDays(1), 2000)];
        Assert.AreEqual(1000, RateSchedule.Resolve(points, T0));
        Assert.AreEqual(1000, RateSchedule.Resolve(points, T0.AddDays(1).AddTicks(-1)));
        Assert.AreEqual(2000, RateSchedule.Resolve(points, T0.AddDays(1)));
        Assert.AreEqual(2000, RateSchedule.Resolve(points, T0.AddYears(10)));
    }

    /// <summary>取的是「最新一条」,不是最大的比例,也不是列表里的最后一条。</summary>
    [TestMethod]
    public void PicksTheLatestEntry_RegardlessOfOrderOrSize()
    {
        RatePoint[] points = [new(T0.AddDays(2), 500), new(T0, 3000), new(T0.AddDays(9), 9000), new(T0.AddDays(1), 2000)];
        Assert.AreEqual(500, RateSchedule.Resolve(points, T0.AddDays(5)));
        Array.Reverse(points);
        Assert.AreEqual(500, RateSchedule.Resolve(points, T0.AddDays(5)));
    }

    [TestMethod]
    public void RateCanBeSetBackToZero()
    {
        Assert.AreEqual(0, RateSchedule.Resolve([new(T0, 1000), new(T0.AddDays(1), 0)], T0.AddDays(2)));
    }

    /// <summary>接下来最先生效的一条;已经生效的(含恰好这一刻的)不算。</summary>
    [TestMethod]
    public void Next_IsTheEarliestStillToCome()
    {
        RatePoint[] points = [new(T0.AddDays(9), 9000), new(T0, 3000), new(T0.AddDays(2), 500)];
        Assert.IsNull(RateSchedule.Next([], T0));
        Assert.AreEqual(points[1], RateSchedule.Next(points, T0.AddTicks(-1)));
        Assert.AreEqual(points[2], RateSchedule.Next(points, T0));
        Assert.AreEqual(points[0], RateSchedule.Next(points, T0.AddDays(2)));
        Assert.IsNull(RateSchedule.Next(points, T0.AddDays(9)));
        Assert.ThrowsExactly<ArgumentException>(() => RateSchedule.Next(points, DateTime.SpecifyKind(T0, DateTimeKind.Unspecified)));
    }

    [TestMethod]
    public void RejectsNonUtcTimes()
    {
        DateTime local = DateTime.SpecifyKind(T0, DateTimeKind.Local);
        DateTime unspecified = DateTime.SpecifyKind(T0, DateTimeKind.Unspecified);
        Assert.ThrowsExactly<ArgumentException>(() => RateSchedule.Resolve([], local));
        Assert.ThrowsExactly<ArgumentException>(() => RateSchedule.Resolve([], unspecified));
        Assert.ThrowsExactly<ArgumentException>(() => RateSchedule.Resolve([new(local, 1000)], T0));
    }
}
