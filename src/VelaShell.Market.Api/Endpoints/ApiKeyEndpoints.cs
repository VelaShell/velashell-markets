using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>生成 API 密钥的请求体。</summary>
/// <param name="Name">给人看的名字(1–64 字符,不含控制字符)。</param>
/// <param name="Patterns">允许操作的插件范围(1–20 条)。</param>
/// <param name="Permissions">授予的权限(read / push / withdraw,至少一种)。</param>
/// <param name="ExpiresInDays">有效期天数;省略时使用服务端默认天数。</param>
public sealed record ApiKeyCreateRequest(
    string? Name,
    List<string?>? Patterns,
    List<string?>? Permissions,
    int? ExpiresInDays);

/// <summary>审核员吊销 API 密钥的请求体。</summary>
/// <param name="Reason">面向所有者展示的吊销原因,必填。</param>
public sealed record ApiKeyRevokeRequest(string? Reason);

/// <summary>API 密钥管理端点(用户令牌与审核员吊销)。</summary>
public static class ApiKeyEndpoints
{
    /// <summary>发布上传接口的固定路径,供前端生成示例片段。</summary>
    public const string UploadPath = "/api/publish/uploads";

    private const int MaxListLimit = 200;
    private const int MaxNameLength = 64;
    private const int PurgeRetentionDays = 180;
    private const int MaxInsertAttempts = 3;

    /// <summary>
    /// 挂载设置端点。功能关着时它也在:前端靠它决定「我的插件」页要不要露出「API 密钥」按钮。
    /// </summary>
    public static void MapApiKeySettingsEndpoint(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/me/api-keys/settings", Settings)
           .RequireAuthorization()
           .WithTags("ApiKeys")
           .WithSummary("商店是否启用了 API 密钥及其有效期与数量配置。");

    /// <summary>挂载用户管理端点与审核员吊销端点(仅在功能启用时调用)。</summary>
    public static void MapApiKeyManagementEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder userGroup = app.MapGroup("/api/me/api-keys")
                                         .RequireAuthorization()
                                         .WithTags("ApiKeys");

        userGroup.MapGet("/", ListAsync).WithSummary("列出我生成过的 API 密钥(最新在前,最多 200 条,不含明文与哈希)。");
        userGroup.MapPost("/", CreateAsync).WithSummary("生成一把新的 API 密钥。明文只在本次 201 应答中返回一次。");
        userGroup.MapDelete("/{keyId}", DeleteAsync).WithSummary("吊销自己的一把 API 密钥(不可恢复)。");

        app.MapPost("/api/moderation/api-keys/{keyId}/revoke", ModeratorRevokeAsync)
           .RequireAuthorization(MarketPolicies.Moderator)
           .WithTags("Moderation")
           .WithSummary("审核员按 keyId 吊销任意用户的 API 密钥(必须填写原因)。");
    }

    private static IResult Settings(IOptions<ApiKeyOptions> options)
    {
        ApiKeyOptions cfg = options.Value;
        return Results.Ok(new
        {
            enabled = cfg.Enabled,
            maxLifetimeDays = cfg.MaxLifetimeDays,
            defaultLifetimeDays = cfg.DefaultLifetimeDays,
            maxActiveKeys = cfg.MaxActiveKeysPerUser,
            uploadPath = UploadPath
        });
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        IApiKeyStore store,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        string subject = user.Subject();
        DateTime nowUtc = time.GetUtcNow().UtcDateTime;
        IReadOnlyList<ApiKey> keys = await store.ListAsync(subject, MaxListLimit, cancellationToken).ConfigureAwait(false);
        return Results.Ok(keys.Select(k => new
        {
            id = k.Id,
            name = k.Name,
            patterns = k.Patterns,
            permissions = k.Permissions,
            createdAt = k.CreatedAt,
            expiresAt = k.ExpiresAt,
            revokedAt = k.RevokedAt,
            revokeReason = k.RevokeReason,
            lastUsedAt = k.LastUsedAt,
            lastUsedAddress = k.LastUsedAddress,
            lastUsedAgent = k.LastUsedAgent,
            state = k.State(nowUtc)
        }));
    }

    private static async Task<IResult> CreateAsync(
        [FromBody] ApiKeyCreateRequest request,
        ClaimsPrincipal user,
        IApiKeyStore store,
        IOptions<ApiKeyOptions> options,
        TimeProvider time,
        HttpContext httpContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ApiKeyOptions cfg = options.Value;

        string name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > MaxNameLength || name.Any(char.IsControl))
        {
            return InvalidRequest($"密钥名称不能为空,长度须在 1–{MaxNameLength} 字符之间且不含控制字符。");
        }

        (List<string>? patterns, string? patternError) = ApiKeyPatterns.Normalize(request.Patterns);
        if (patternError is not null || patterns is null)
        {
            return InvalidRequest(patternError ?? "插件范围不合法。");
        }

        (List<string>? permissions, string? permissionError) = ApiKeyPermissions.Normalize(request.Permissions);
        if (permissionError is not null || permissions is null)
        {
            return InvalidRequest(permissionError ?? "权限不合法。");
        }

        int lifetimeDays = request.ExpiresInDays ?? cfg.DefaultLifetimeDays;
        if (lifetimeDays < 1 || lifetimeDays > cfg.MaxLifetimeDays)
        {
            return InvalidRequest($"有效期天数必须在 1 到 {cfg.MaxLifetimeDays} 之间。");
        }

        string subject = user.Subject();
        DateTime nowUtc = time.GetUtcNow().UtcDateTime;
        int activeCount = await store.CountActiveAsync(subject, nowUtc, cancellationToken).ConfigureAwait(false);
        if (activeCount >= cfg.MaxActiveKeysPerUser)
        {
            return Results.Conflict(new
            {
                error = $"有效 API 密钥数已达上限({cfg.MaxActiveKeysPerUser}),请先吊销不再使用的密钥。",
                code = "too_many_keys"
            });
        }

        DateTime expiresAt = nowUtc.AddDays(lifetimeDays);
        DateTime purgeAt = expiresAt.AddDays(PurgeRetentionDays);

        GeneratedApiKey? generated = null;
        ApiKey? entity = null;
        for (int attempt = 0; attempt < MaxInsertAttempts; attempt++)
        {
            GeneratedApiKey candidate = ApiKeyFormat.Generate();
            ApiKey record = new()
            {
                Id = candidate.KeyId,
                OwnerSubject = subject,
                Name = name,
                SecretHash = candidate.SecretHash,
                Patterns = patterns,
                Permissions = permissions,
                CreatedAt = nowUtc,
                ExpiresAt = expiresAt,
                PurgeAt = purgeAt
            };
            if (await store.TryInsertAsync(record, cancellationToken).ConfigureAwait(false))
            {
                generated = candidate;
                entity = record;
                break;
            }
        }

        if (generated is null || entity is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
                detail: "生成密钥标识时发生冲突,请重试。");
        }

        ILogger logger = loggerFactory.CreateLogger("ApiKeys");
        logger.LogInformation(
            "User {Subject} created API key {KeyId} (patterns: {Patterns}, permissions: {Permissions}, expiresAt: {ExpiresAt:O}).",
            subject, entity.Id, string.Join(',', entity.Patterns), string.Join(',', entity.Permissions), entity.ExpiresAt);

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Created($"/api/me/api-keys/{entity.Id}", new
        {
            id = entity.Id,
            name = entity.Name,
            patterns = entity.Patterns,
            permissions = entity.Permissions,
            createdAt = entity.CreatedAt,
            expiresAt = entity.ExpiresAt,
            state = ApiKeyState.Active,
            key = generated.Key
        });
    }

    private static async Task<IResult> DeleteAsync(
        string keyId,
        ClaimsPrincipal user,
        IApiKeyStore store,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        string subject = user.Subject();
        ApiKey? existing = await store.FindAsync(keyId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !string.Equals(existing.OwnerSubject, subject, StringComparison.Ordinal))
        {
            return NotFoundKey();
        }
        if (existing.RevokedAt is null)
        {
            DateTime nowUtc = time.GetUtcNow().UtcDateTime;
            bool revoked = await store.RevokeAsync(keyId, subject, reason: null, nowUtc, cancellationToken).ConfigureAwait(false);
            if (revoked)
            {
                loggerFactory.CreateLogger("ApiKeys")
                             .LogInformation("User {Subject} revoked API key {KeyId}.", subject, keyId);
            }
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ModeratorRevokeAsync(
        string keyId,
        [FromBody] ApiKeyRevokeRequest request,
        ClaimsPrincipal user,
        IApiKeyStore store,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        string? reason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason))
        {
            return InvalidRequest("审核员吊销 API 密钥必须填写原因。");
        }
        ApiKey? existing = await store.FindAsync(keyId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return NotFoundKey();
        }
        DateTime nowUtc = time.GetUtcNow().UtcDateTime;
        string moderator = user.Subject();
        bool revoked = await store.RevokeAsync(keyId, moderator, reason, nowUtc, cancellationToken).ConfigureAwait(false);
        if (revoked)
        {
            loggerFactory.CreateLogger("ApiKeys")
                         .LogWarning("Moderator {Moderator} revoked API key {KeyId} owned by {Owner}, reason: {Reason}.",
                             moderator, keyId, existing.OwnerSubject, reason);
        }
        return Results.NoContent();
    }

    private static IResult InvalidRequest(string error) =>
        Results.BadRequest(new { error, code = "invalid_request" });

    private static IResult NotFoundKey() =>
        Results.NotFound(new { error = "未找到该 API 密钥。" });
}
