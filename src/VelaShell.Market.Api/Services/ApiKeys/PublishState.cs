using VelaShell.Market.Domain;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>面向自动化客户端(CLI / CI)的简化发布状态与是否终态。</summary>
/// <param name="State">机器可读状态:published / withdrawn / errored / rejected / needs_review / pending。</param>
/// <param name="Final">是否已经到达终态(为 true 时轮询方应停止等待)。</param>
public sealed record PublishStateInfo(string State, bool Final);

/// <summary>将版本状态与检测结论映射为自动化友好的 <see cref="PublishStateInfo" />。</summary>
public static class PublishState
{
    /// <summary>按固定映射规则计算版本的 <c>state</c> 与 <c>final</c>。</summary>
    public static PublishStateInfo Of(PluginVersion version) =>
        version.Status switch
        {
            PluginVersionStatus.Published => new("published", true),
            PluginVersionStatus.Withdrawn => new("withdrawn", true),
            PluginVersionStatus.Rejected when version.Scan?.Verdict == ScanVerdict.Errored => new("errored", true),
            PluginVersionStatus.Rejected => new("rejected", true),
            PluginVersionStatus.Quarantined when version.Scan?.Verdict == ScanVerdict.NeedsReview => new("needs_review", false),
            _ => new("pending", false)
        };
}
