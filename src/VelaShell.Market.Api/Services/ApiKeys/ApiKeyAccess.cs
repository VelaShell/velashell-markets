using VelaShell.Market.Domain;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>API 密钥访问判定的结论。所有拒绝结果都带稳定的 HTTP 状态码与机器可读错误码。</summary>
/// <param name="Allowed">是否放行。</param>
/// <param name="StatusCode">拒绝时的 HTTP 状态码(403 或 404)。</param>
/// <param name="Code">机器可读错误码。</param>
/// <param name="Error">面向人的中文说明。</param>
public sealed record ApiKeyAccessResult(bool Allowed, int StatusCode, string? Code, string? Error)
{
    /// <summary>放行。</summary>
    public static readonly ApiKeyAccessResult Ok = new(true, StatusCodes.Status200OK, null, null);

    /// <summary>缺少所需权限(403)。</summary>
    public static ApiKeyAccessResult MissingPermission(string error) =>
        new(false, StatusCodes.Status403Forbidden, "missing_permission", error);

    /// <summary>目标插件不在密钥允许范围内(403)。</summary>
    public static ApiKeyAccessResult OutOfScope(string pluginId) =>
        new(false, StatusCodes.Status403Forbidden, "out_of_scope", $"插件 '{pluginId}' 不在当前 API 密钥的允许范围内。");

    /// <summary>
    /// 插件不存在或归属他人(404)。两种情况返回完全一致的结果对象与文案,避免泄露他人插件是否存在。
    /// </summary>
    public static readonly ApiKeyAccessResult PluginNotFound = new(
        false,
        StatusCodes.Status404NotFound,
        "plugin_not_found",
        "商店里没有归你所有的该插件。如果它还没上架,请先登录商店手动上传首个版本;如果这个 id 已被别人认领,请改用你自己的发布者前缀。");
}

/// <summary>
/// <c>/api/publish/*</c> 端点的纯函数授权判定。
/// 固定判定顺序:先判权限(不碰库)→ 再判范围(不碰库)→ 最后判插件存在且归密钥所有者,
/// 保证任何拒绝应答都不泄露他人插件是否存在。
/// </summary>
public static class ApiKeyAccess
{
    /// <summary>在不查库的前提下判定密钥的权限与(可选的)插件范围。</summary>
    public static ApiKeyAccessResult CheckScope(ApiKeyGrant? grant, string requiredPermission, string? pluginId = null)
    {
        if (grant is null)
        {
            return ApiKeyAccessResult.MissingPermission("无法识别 API 密钥授权信息。");
        }
        if (!ApiKeyPermissions.Allows(grant.Permissions, requiredPermission))
        {
            return ApiKeyAccessResult.MissingPermission($"当前 API 密钥缺少 {requiredPermission} 权限。");
        }
        if (pluginId is not null && !ApiKeyPatterns.MatchesAny(grant.Patterns, pluginId))
        {
            return ApiKeyAccessResult.OutOfScope(pluginId);
        }
        return ApiKeyAccessResult.Ok;
    }

    /// <summary>
    /// 判定插件存在且归属密钥所有者。不存在与归属他人产出完全相同的结果(<see cref="ApiKeyAccessResult.PluginNotFound" />)。
    /// </summary>
    public static ApiKeyAccessResult CheckOwnership(ApiKeyGrant grant, Plugin? plugin) =>
        plugin is not null && string.Equals(plugin.OwnerSubject, grant.OwnerSubject, StringComparison.Ordinal)
            ? ApiKeyAccessResult.Ok
            : ApiKeyAccessResult.PluginNotFound;

    /// <summary>把拒绝结果转成带 <c>{ error, code }</c> 的 HTTP 应答。</summary>
    public static IResult ToHttpResult(ApiKeyAccessResult result) =>
        result.Allowed
            ? throw new InvalidOperationException("Cannot convert an allowed access result into an error HTTP result.")
            : Results.Json(new { error = result.Error, code = result.Code }, statusCode: result.StatusCode);
}
