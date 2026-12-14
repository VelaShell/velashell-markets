namespace VelaShell.Market.Api.Options;

/// <summary>
/// 发布用 API 密钥的配置。默认关闭:不开时除 <c>/api/me/api-keys/settings</c> 外不注册认证方案、不挂端点、也不建索引。
/// </summary>
public sealed class ApiKeyOptions
{
    /// <summary>配置节名。</summary>
    public const string SectionName = "ApiKeys";

    /// <summary>密钥有效期的硬上限(天)。不提供永不过期的密钥。</summary>
    public const int HardMaxLifetimeDays = 365;

    /// <summary>是否启用 API 密钥与 <c>/api/publish/*</c> 接口。</summary>
    public bool Enabled { get; set; }

    /// <summary>允许设置的密钥最大有效期(天),范围 1–365。</summary>
    public int MaxLifetimeDays { get; set; } = HardMaxLifetimeDays;

    /// <summary>未指定有效期时的默认天数,范围 1–<see cref="MaxLifetimeDays" />。</summary>
    public int DefaultLifetimeDays { get; set; } = 90;

    /// <summary>每个用户同时有效的密钥数软上限。</summary>
    public int MaxActiveKeysPerUser { get; set; } = 20;

    /// <summary><c>/api/publish/*</c>(上传除外)每把密钥每个来源地址每分钟最多请求次数。</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary><c>POST /api/publish/uploads</c> 每把密钥每小时最多推送次数。</summary>
    public int PushesPerHour { get; set; } = 60;
}
