using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.IdGenerators;

namespace VelaShell.Market.Domain;

/// <summary>
/// 用户在商店里生成的发布用 API 密钥。库里**只存整串密钥的 SHA-256 哈希**,明文只在生成那一次返回。
/// 密钥本身不授予新权限:每次使用时都要核对「插件存在且归密钥所有者」,范围条目只在其上做收窄。
/// </summary>
public sealed class ApiKey
{
    /// <summary>主键 = 公开的 keyId(12 位小写十六进制),出现在界面、日志与 <see cref="PluginVersion.PublishedVia" />。</summary>
    [BsonId(IdGenerator = typeof(StringObjectIdGenerator))]
    public required string Id { get; set; }

    /// <summary>生成者的身份主体(<c>sub</c>)。密钥只能操作归属该主体的插件。</summary>
    public required string OwnerSubject { get; set; }

    /// <summary>给人看的名字(去首尾空白后 1–64 字符,不含控制字符)。</summary>
    public required string Name { get; set; }

    /// <summary>整串密钥(<c>vela_…</c>)的 SHA-256 小写十六进制(64 字符)。</summary>
    public required string SecretHash { get; set; }

    /// <summary>允许操作的插件范围(1–20 条):<c>*</c>、精确 id 或 <c>前缀.*</c>。</summary>
    public List<string> Patterns { get; set; } = [];

    /// <summary>授予的权限,按 <c>read</c>、<c>push</c>、<c>withdraw</c> 固定顺序存放。</summary>
    public List<string> Permissions { get; set; } = [];

    /// <summary>创建时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime CreatedAt { get; set; }

    /// <summary>到期时间(UTC),必填 —— 不提供永不过期的密钥。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime ExpiresAt { get; set; }

    /// <summary>吊销时间(UTC);非空表示已吊销,不可恢复。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? RevokedAt { get; set; }

    /// <summary>执行吊销的身份主体(所有者自己或审核员)。</summary>
    public string? RevokedBySubject { get; set; }

    /// <summary>吊销原因。所有者自己吊销时为空,审核员吊销时必填且对所有者可见。</summary>
    public string? RevokeReason { get; set; }

    /// <summary>最后一次通过认证的时间(UTC)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime? LastUsedAt { get; set; }

    /// <summary>最后一次使用时的来源地址(还原转发头之后)。</summary>
    public string? LastUsedAddress { get; set; }

    /// <summary>最后一次使用时的 User-Agent(截断到 200 字符)。</summary>
    public string? LastUsedAgent { get; set; }

    /// <summary>记录自动清理时间(UTC,= <see cref="ExpiresAt" /> + 180 天,由 TTL 索引清理,生成时写定后不再改)。</summary>
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime PurgeAt { get; set; }

    /// <summary>
    /// 按给定 UTC 时刻计算当前状态。不把状态落库,避免与时间漂移。
    /// 吊销优先于过期;恰好等于 <see cref="ExpiresAt" /> 即算已过期。
    /// </summary>
    public string State(DateTime nowUtc) =>
        RevokedAt is not null ? ApiKeyState.Revoked
        : nowUtc >= ExpiresAt ? ApiKeyState.Expired
        : ApiKeyState.Active;
}

/// <summary>API 密钥权限常量。用字符串而不是枚举,将来扩展权限(如认领)无需迁移库。</summary>
public static class ApiKeyPermission
{
    /// <summary>只读:查看密钥信息、范围内插件列表、版本列表与检测报告。</summary>
    public const string Read = "read";

    /// <summary>推送:给范围内已有插件上传新版本(隐含 <see cref="Read" />)。</summary>
    public const string Push = "push";

    /// <summary>撤回:物理删除范围内已发布版本(隐含 <see cref="Read" />)。</summary>
    public const string Withdraw = "withdraw";
}

/// <summary>API 密钥的计算状态常量。</summary>
public static class ApiKeyState
{
    /// <summary>有效。</summary>
    public const string Active = "active";

    /// <summary>已过期。</summary>
    public const string Expired = "expired";

    /// <summary>已吊销。</summary>
    public const string Revoked = "revoked";
}
