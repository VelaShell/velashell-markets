namespace VelaShell.Market.Api.Options;

/// <summary>
/// 销售分成的配置。默认关闭:不开时除 <c>/api/me/sales/settings</c> 外不挂任何端点,也不建索引。
/// </summary>
public sealed class SalesOptions
{
    /// <summary>配置节名。</summary>
    public const string SectionName = "Sales";

    /// <summary><see cref="CloseGraceMinutes" /> 的下限:要比一次写库最多可能拖的时间大出一个量级。</summary>
    public const int MinCloseGraceMinutes = 5;

    /// <summary>是否启用销售分成。</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// 账期按自然月切分时所用的时区偏移(小时)。0 = 按 UTC 切月。
    /// 只影响之后新出的结算单;已出的单存着自己的结束时刻,不会跟着变。
    /// </summary>
    public int PeriodUtcOffsetHours { get; set; }

    /// <summary>
    /// 账期结束后要再等多少分钟才许出单。留这段时间是为了让「月末最后一刻收到、还没写完库」的上报落定 ——
    /// 出单之后不能再有入账时间落在该账期里的新行。不许小于 <see cref="MinCloseGraceMinutes" />,启动时校验。
    /// </summary>
    public int CloseGraceMinutes { get; set; } = 60;

    /// <summary>上报的时间戳与市场时钟最多允许相差多少秒,超出即拒绝。</summary>
    public int ClockSkewSeconds { get; set; } = 300;

    /// <summary>每个插件、每个来源地址、每把上报公钥每分钟最多上报多少次,超出返回 429。</summary>
    public int ReportsPerMinute { get; set; } = 120;
}
