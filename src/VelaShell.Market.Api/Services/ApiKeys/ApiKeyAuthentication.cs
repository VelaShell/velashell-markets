using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>API 密钥认证方案名与声明类型常量。刻意不使用 <c>sub</c>,防止误挂到用户端点时以所有者身份通过。</summary>
public static class ApiKeyDefaults
{
    /// <summary>认证方案名。</summary>
    public const string Scheme = "ApiKey";

    /// <summary>公开密钥标识(keyId)。</summary>
    public const string KeyIdClaim = "vela:key_id";

    /// <summary>密钥所有者的身份主体(<c>OwnerSubject</c>)。</summary>
    public const string OwnerClaim = "vela:key_owner";

    /// <summary>密钥名称。</summary>
    public const string NameClaim = "vela:key_name";

    /// <summary>到期时间(ISO 8601 UTC)。</summary>
    public const string ExpiresClaim = "vela:key_expires";

    /// <summary>插件范围条目(可多值)。</summary>
    public const string PatternClaim = "vela:key_pattern";

    /// <summary>授予的权限(可多值)。</summary>
    public const string PermissionClaim = "vela:key_perm";
}

/// <summary>从已通过 <see cref="ApiKeyDefaults.Scheme" /> 认证的主体中还原出的密钥授权信息。</summary>
/// <param name="KeyId">公开密钥标识。</param>
/// <param name="OwnerSubject">密钥所有者的身份主体。</param>
/// <param name="Name">密钥名称。</param>
/// <param name="ExpiresAtUtc">到期时间(UTC)。</param>
/// <param name="Patterns">允许的插件范围。</param>
/// <param name="Permissions">授予的权限。</param>
public sealed record ApiKeyGrant(
    string KeyId,
    string OwnerSubject,
    string Name,
    DateTime ExpiresAtUtc,
    IReadOnlyList<string> Patterns,
    IReadOnlyList<string> Permissions)
{
    /// <summary>从声明还原授权信息;缺少任一必需声明或格式异常时返回 null(调用方应按失败即关闭返回 403)。</summary>
    public static ApiKeyGrant? From(ClaimsPrincipal user)
    {
        string? keyId = user.FindFirstValue(ApiKeyDefaults.KeyIdClaim);
        string? owner = user.FindFirstValue(ApiKeyDefaults.OwnerClaim);
        string? name = user.FindFirstValue(ApiKeyDefaults.NameClaim);
        string? expiresText = user.FindFirstValue(ApiKeyDefaults.ExpiresClaim);
        if (string.IsNullOrEmpty(keyId)
            || string.IsNullOrEmpty(owner)
            || string.IsNullOrEmpty(name)
            || !DateTimeOffset.TryParse(expiresText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset expires))
        {
            return null;
        }
        List<string> patterns = [.. user.FindAll(ApiKeyDefaults.PatternClaim).Select(c => c.Value).Where(v => v.Length > 0)];
        List<string> permissions = [.. user.FindAll(ApiKeyDefaults.PermissionClaim).Select(c => c.Value).Where(v => v.Length > 0)];
        if (patterns.Count == 0 || permissions.Count == 0)
        {
            return null;
        }
        return new(keyId, owner, name, expires.UtcDateTime, patterns, permissions);
    }
}

/// <summary>
/// API 密钥认证处理器:只认 <c>Authorization: Bearer vela_…</c>,每次现查库(不缓存,吊销立即生效),
/// 哈希比对通过后才区分已吊销与已过期,日志中绝不出现明文或哈希。
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IApiKeyStore store,
    TimeProvider time)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string FailureItemKey = "VelaShell.Market.Api.ApiKeyAuthFailure";
    private const int MaxUserAgentLength = 200;
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private sealed record FailureInfo(string Error, string Code);

    /// <inheritdoc />
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authorization = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(authorization)
            || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }
        string token = authorization["Bearer ".Length..];
        if (!token.StartsWith(ApiKeyFormat.Prefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        // 先验语法与 6 位校验位,截断或贴错的串不碰库。
        if (!ApiKeyFormat.TryParse(token, out string keyId))
        {
            return Fail("API 密钥格式不正确或已被截断。", "invalid_key");
        }

        string address = Context.Connection.RemoteIpAddress?.ToString() ?? "";
        ApiKey? record = await store.FindAsync(keyId, Context.RequestAborted).ConfigureAwait(false);
        if (record is null)
        {
            return Fail("API 密钥无效。", "invalid_key");
        }

        // 先核对整串哈希(恒定时间),比对通过后才透露吊销/过期状态,不给猜测者多余信息。
        if (!ApiKeyFormat.VerifyHash(token, record.SecretHash))
        {
            Logger.LogWarning("API key {KeyId} failed hash verification from {Address}.", keyId, address);
            return Fail("API 密钥无效。", "invalid_key");
        }

        DateTime nowUtc = time.GetUtcNow().UtcDateTime;
        if (record.RevokedAt is not null)
        {
            Logger.LogWarning("Revoked API key {KeyId} was presented from {Address}.", keyId, address);
            return Fail("该 API 密钥已被吊销。", "key_revoked");
        }
        if (nowUtc >= record.ExpiresAt)
        {
            Logger.LogWarning("Expired API key {KeyId} was presented from {Address}.", keyId, address);
            return Fail("该 API 密钥已过期。", "key_expired");
        }

        await TouchIfNeededAsync(record, nowUtc, address, Context.RequestAborted).ConfigureAwait(false);

        List<Claim> claims =
        [
            new(ApiKeyDefaults.KeyIdClaim, record.Id),
            new(ApiKeyDefaults.OwnerClaim, record.OwnerSubject),
            new(ApiKeyDefaults.NameClaim, record.Name),
            new(ApiKeyDefaults.ExpiresClaim, record.ExpiresAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))
        ];
        foreach (string pattern in record.Patterns)
        {
            claims.Add(new(ApiKeyDefaults.PatternClaim, pattern));
        }
        foreach (string permission in record.Permissions)
        {
            claims.Add(new(ApiKeyDefaults.PermissionClaim, permission));
        }

        ClaimsIdentity identity = new(claims, ApiKeyDefaults.Scheme);
        return AuthenticateResult.Success(new(new(identity), ApiKeyDefaults.Scheme));
    }

    /// <inheritdoc />
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        FailureInfo failure = Context.Items.TryGetValue(FailureItemKey, out object? raw) && raw is FailureInfo info
            ? info
            : new("需要有效的 API 密钥。", "invalid_key");
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        await Response.WriteAsJsonAsync(new { error = failure.Error, code = failure.Code }, Context.RequestAborted)
                      .ConfigureAwait(false);
    }

    private AuthenticateResult Fail(string error, string code)
    {
        Context.Items[FailureItemKey] = new FailureInfo(error, code);
        return AuthenticateResult.Fail(code);
    }

    private async Task TouchIfNeededAsync(ApiKey record, DateTime nowUtc, string address, CancellationToken cancellationToken)
    {
        bool shouldTouch = record.LastUsedAt is null
                           || (nowUtc - record.LastUsedAt.Value) >= TouchInterval
                           || !string.Equals(record.LastUsedAddress, address, StringComparison.Ordinal);
        if (!shouldTouch)
        {
            return;
        }
        string? agent = TruncateAgent(Request.Headers.UserAgent.ToString());
        try
        {
            await store.TouchAsync(record.Id, nowUtc, string.IsNullOrEmpty(address) ? null : address, agent, cancellationToken)
                       .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 记录最后使用失败不影响本次请求,只记日志。
            Logger.LogWarning(ex, "Failed to update last-used metadata for API key {KeyId}.", record.Id);
        }
    }

    private static string? TruncateAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return null;
        }
        string trimmed = userAgent.Trim();
        return trimmed.Length <= MaxUserAgentLength ? trimmed : trimmed[..MaxUserAgentLength];
    }
}
