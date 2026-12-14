using System.Security.Claims;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Api.Endpoints;

/// <summary>
/// 面向自动化发布的 <c>/api/publish/*</c> 端点组。
/// 只挂 <see cref="MarketPolicies.ApiKey" /> 认证方案,用户令牌与 GitHub OIDC 令牌一律 401。
/// </summary>
public static class PublishEndpoints
{
    private const int MaxVersionsLimit = 200;

    /// <summary>挂载 <c>/api/publish/*</c> 端点(仅在 API 密钥功能启用时调用)。</summary>
    public static void MapPublishEndpoints(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("/api/publish")
                                     .RequireAuthorization(MarketPolicies.ApiKey)
                                     .RequireRateLimiting(ApiKeyRateLimit.PolicyName)
                                     .WithTags("Publish");

        group.MapGet("/whoami", WhoAmI).WithSummary("查看当前 API 密钥的标识、名称、范围、权限与到期时间。");
        group.MapGet("/plugins", ListPluginsAsync).WithSummary("列出当前密钥范围内且归密钥所有者所有的插件。");
        group.MapGet("/plugins/{id}/versions", ListVersionsAsync).WithSummary("列出指定插件的全部版本(不含检测发现)。");
        group.MapGet("/plugins/{id}/versions/{version}", GetVersionAsync).WithSummary("查看单个版本的检测状态与完整检测报告。");
        group.MapPost("/plugins/{id}/versions/{version}/withdraw", WithdrawAsync)
             .WithSummary("撤回一个已发布版本:从正式桶物理删除并回退插件最新版本。");
    }

    private static IResult WhoAmI(ClaimsPrincipal user)
    {
        ApiKeyGrant? grant = ApiKeyGrant.From(user);
        ApiKeyAccessResult scope = ApiKeyAccess.CheckScope(grant, ApiKeyPermission.Read);
        if (!scope.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(scope);
        }
        return Results.Ok(new
        {
            keyId = grant!.KeyId,
            name = grant.Name,
            patterns = grant.Patterns,
            permissions = grant.Permissions,
            expiresAt = grant.ExpiresAtUtc
        });
    }

    private static async Task<IResult> ListPluginsAsync(
        ClaimsPrincipal user,
        MarketDbContext db,
        CancellationToken cancellationToken)
    {
        ApiKeyGrant? grant = ApiKeyGrant.From(user);
        ApiKeyAccessResult scope = ApiKeyAccess.CheckScope(grant, ApiKeyPermission.Read);
        if (!scope.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(scope);
        }

        List<Plugin> owned = await db.Plugins
                                     .Find(p => p.OwnerSubject == grant!.OwnerSubject)
                                     .SortByDescending(p => p.UpdatedAt)
                                     .ToListAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(owned
            .Where(p => ApiKeyPatterns.MatchesAny(grant!.Patterns, p.Id))
            .Select(p => new
            {
                id = p.Id,
                displayName = p.DisplayName,
                latestVersion = p.LatestVersion,
                isUnlisted = p.IsUnlisted,
                updatedAt = p.UpdatedAt
            }));
    }

    private static async Task<IResult> ListVersionsAsync(
        string id,
        ClaimsPrincipal user,
        MarketDbContext db,
        CancellationToken cancellationToken)
    {
        ApiKeyGrant? grant = ApiKeyGrant.From(user);
        ApiKeyAccessResult scope = ApiKeyAccess.CheckScope(grant, ApiKeyPermission.Read, id);
        if (!scope.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(scope);
        }

        Plugin? plugin = await db.Plugins.Find(p => p.Id == id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        ApiKeyAccessResult ownership = ApiKeyAccess.CheckOwnership(grant!, plugin);
        if (!ownership.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(ownership);
        }

        List<PluginVersion> versions = await db.Versions
                                               .Find(v => v.PluginId == id)
                                               .SortByDescending(v => v.UploadedAt)
                                               .Limit(MaxVersionsLimit)
                                               .ToListAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(versions.Select(v =>
        {
            PublishStateInfo state = PublishState.Of(v);
            return new
            {
                version = v.Version,
                status = v.Status.ToString(),
                state = state.State,
                final = state.Final,
                uploadedAt = v.UploadedAt,
                publishedAt = v.PublishedAt,
                packageSize = v.PackageSize,
                publishedVia = v.PublishedVia
            };
        }));
    }

    private static async Task<IResult> GetVersionAsync(
        string id,
        string version,
        ClaimsPrincipal user,
        MarketDbContext db,
        CancellationToken cancellationToken)
    {
        ApiKeyGrant? grant = ApiKeyGrant.From(user);
        ApiKeyAccessResult scope = ApiKeyAccess.CheckScope(grant, ApiKeyPermission.Read, id);
        if (!scope.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(scope);
        }

        Plugin? plugin = await db.Plugins.Find(p => p.Id == id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        ApiKeyAccessResult ownership = ApiKeyAccess.CheckOwnership(grant!, plugin);
        if (!ownership.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(ownership);
        }

        PluginVersion? found = await db.Versions
                                       .Find(v => v.PluginId == id && v.Version == version)
                                       .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return Results.NotFound(new { error = $"插件 '{id}' 下没有版本 '{version}'。", code = "version_not_found" });
        }

        PublishStateInfo state = PublishState.Of(found);
        return Results.Ok(new
        {
            pluginId = found.PluginId,
            version = found.Version,
            status = found.Status.ToString(),
            state = state.State,
            final = state.Final,
            uploadedAt = found.UploadedAt,
            publishedAt = found.PublishedAt,
            packageSize = found.PackageSize,
            fileSha256 = found.FileSha256,
            payloadSha256 = found.PayloadSha256,
            signature = found.SignatureState,
            publishedVia = found.PublishedVia,
            scan = found.Scan is null
                ? null
                : new
                {
                    verdict = found.Scan.Verdict.ToString(),
                    startedAt = found.Scan.StartedAt,
                    completedAt = found.Scan.CompletedAt,
                    engines = found.Scan.Engines,
                    findings = found.Scan.Findings.Select(f => new
                    {
                        code = f.Code,
                        severity = f.Severity.ToString(),
                        message = f.Message,
                        path = f.Path
                    })
                }
        });
    }

    private static async Task<IResult> WithdrawAsync(
        string id,
        string version,
        ClaimsPrincipal user,
        MarketDbContext db,
        PackageStorage storage,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        ApiKeyGrant? grant = ApiKeyGrant.From(user);
        ApiKeyAccessResult scope = ApiKeyAccess.CheckScope(grant, ApiKeyPermission.Withdraw, id);
        if (!scope.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(scope);
        }

        Plugin? plugin = await db.Plugins.Find(p => p.Id == id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        ApiKeyAccessResult ownership = ApiKeyAccess.CheckOwnership(grant!, plugin);
        if (!ownership.Allowed)
        {
            return ApiKeyAccess.ToHttpResult(ownership);
        }

        IResult result = await OwnerEndpoints.WithdrawPublishedAsync(id, version, db, storage, cancellationToken).ConfigureAwait(false);
        if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent })
        {
            loggerFactory.CreateLogger("ApiKeyWithdraw")
                         .LogInformation("API key {KeyId} withdrew {PluginId} {Version} for owner {Owner}.",
                             grant!.KeyId, id, version, plugin!.OwnerSubject);
        }
        return result;
    }
}
