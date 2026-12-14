using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary><see cref="PublishState.Of" /> 映射表逐行校验。</summary>
[TestClass]
public class PublishStateTests
{
    private static PluginVersion Version(PluginVersionStatus status, ScanVerdict? verdict) =>
        new()
        {
            PluginId = "acme.demo",
            Version = "1.0.0",
            Status = status,
            PayloadSha256 = new string('a', 64),
            FileSha256 = new string('b', 64),
            ObjectKey = "acme.demo/1.0.0/acme.demo-1.0.0.vpx",
            UploadedBySubject = "sub-owner",
            Scan = verdict is { } v ? new() { Verdict = v } : null
        };

    [TestMethod]
    [DataRow(PluginVersionStatus.Published, ScanVerdict.Passed, "published", true)]
    [DataRow(PluginVersionStatus.Published, null, "published", true)]
    [DataRow(PluginVersionStatus.Withdrawn, ScanVerdict.Passed, "withdrawn", true)]
    [DataRow(PluginVersionStatus.Rejected, ScanVerdict.Errored, "errored", true)]
    [DataRow(PluginVersionStatus.Rejected, ScanVerdict.Failed, "rejected", true)]
    [DataRow(PluginVersionStatus.Rejected, null, "rejected", true)]
    [DataRow(PluginVersionStatus.Quarantined, ScanVerdict.NeedsReview, "needs_review", false)]
    [DataRow(PluginVersionStatus.Quarantined, ScanVerdict.Pending, "pending", false)]
    [DataRow(PluginVersionStatus.Quarantined, null, "pending", false)]
    [DataRow(PluginVersionStatus.Scanning, ScanVerdict.Pending, "pending", false)]
    [DataRow(PluginVersionStatus.Scanning, null, "pending", false)]
    public void Of_MapsEveryStatusAndVerdict(PluginVersionStatus status, ScanVerdict? verdict, string expectedState, bool expectedFinal)
    {
        PublishStateInfo info = PublishState.Of(Version(status, verdict));
        Assert.AreEqual(expectedState, info.State);
        Assert.AreEqual(expectedFinal, info.Final);
    }
}
