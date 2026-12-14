using System.Text.RegularExpressions;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>
/// API 密钥的插件范围校验、归一与匹配。
/// 范围只在「插件存在且归密钥所有者」之上做收窄,不做授权来源。
/// </summary>
public static partial class ApiKeyPatterns
{
    /// <summary>单把密钥最多允许的范围条目数。</summary>
    public const int MaxCount = 20;

    /// <summary>单条范围的最大字符长度(最长 128 字符前缀 + <c>.*</c>)。</summary>
    public const int MaxPatternLength = 130;

    /// <summary>匹配所有者名下全部插件的通配符。</summary>
    public const string WildcardAll = "*";

    // 用 \z 而不是 $: .NET 正则里 $ 会放行末尾的 \n。
    [GeneratedRegex(@"^[a-z0-9][a-z0-9.-]{0,127}\z")]
    private static partial Regex ExactIdRegex();

    /// <summary>校验单条范围写法(按去首尾空白并转小写后的形态)。合法返回 null,否则返回给人看的原因。</summary>
    public static string? Explain(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "插件范围条目不能为空。";
        }
        string normalized = pattern.Trim().ToLowerInvariant();
        if (normalized.Length > MaxPatternLength)
        {
            return $"插件范围条目最多 {MaxPatternLength} 个字符。";
        }
        if (normalized == WildcardAll)
        {
            return null;
        }
        if (normalized.EndsWith(".*", StringComparison.Ordinal))
        {
            string prefix = normalized[..^2];
            if (prefix.Length > 0 && !prefix.EndsWith('.') && ExactIdRegex().IsMatch(prefix))
            {
                return null;
            }
            return $"插件范围 “{pattern}” 的前缀通配写法不合法(应形如 acme.*,且前缀不以 . 结尾)。";
        }
        if (ExactIdRegex().IsMatch(normalized))
        {
            return null;
        }
        return $"插件范围 “{pattern}” 不合法(只支持 *、精确插件 id 或 前缀.*)。";
    }

    /// <summary>对整组范围做去首尾空白、转小写、校验、去重与条数限制(1–20 条)。</summary>
    public static (List<string>? Patterns, string? Error) Normalize(IEnumerable<string?>? rawPatterns)
    {
        if (rawPatterns is null)
        {
            return (null, "至少需要填写一条插件范围。");
        }
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string? raw in rawPatterns)
        {
            string? problem = Explain(raw);
            if (problem is not null)
            {
                return (null, problem);
            }
            string normalized = raw!.Trim().ToLowerInvariant();
            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }
        if (result.Count == 0)
        {
            return (null, "至少需要填写一条插件范围。");
        }
        if (result.Count > MaxCount)
        {
            return (null, $"插件范围最多 {MaxCount} 条。");
        }
        return (result, null);
    }

    /// <summary>判定单条已归一的范围是否匹配给定的插件 id(区分精确匹配与 <c>前缀.</c> 边界)。</summary>
    public static bool Matches(string pattern, string pluginId)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(pluginId))
        {
            return false;
        }
        if (pattern == WildcardAll)
        {
            return true;
        }
        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            // 连同前缀后的点一起比对:acme.* 只能匹配以 "acme." 开头的 id,不能误放行 acme 或 acmex.y。
            string prefixWithDot = pattern[..^1];
            return prefixWithDot.Length > 1
                   && pluginId.Length > prefixWithDot.Length
                   && pluginId.StartsWith(prefixWithDot, StringComparison.Ordinal);
        }
        return string.Equals(pattern, pluginId, StringComparison.Ordinal);
    }

    /// <summary>判定一组范围中是否至少有一条匹配给定插件 id。</summary>
    public static bool MatchesAny(IEnumerable<string> patterns, string pluginId) =>
        patterns.Any(p => Matches(p, pluginId));
}

/// <summary>API 密钥权限的归一与判定。<c>push</c> 与 <c>withdraw</c> 均隐含 <c>read</c>。</summary>
public static class ApiKeyPermissions
{
    private static readonly string[] CanonicalOrder =
    [
        ApiKeyPermission.Read,
        ApiKeyPermission.Push,
        ApiKeyPermission.Withdraw
    ];

    /// <summary>校验并归一权限列表:至少一种,未知值拒收,去重并按 read / push / withdraw 固定顺序排列。</summary>
    public static (List<string>? Permissions, string? Error) Normalize(IEnumerable<string?>? rawPermissions)
    {
        if (rawPermissions is null)
        {
            return (null, "至少需要选择一种权限。");
        }
        HashSet<string> set = new(StringComparer.Ordinal);
        foreach (string? raw in rawPermissions)
        {
            string? value = raw?.Trim().ToLowerInvariant();
            if (value is not (ApiKeyPermission.Read or ApiKeyPermission.Push or ApiKeyPermission.Withdraw))
            {
                return (null, $"未知权限 “{raw}”(只支持 read、push、withdraw)。");
            }
            set.Add(value);
        }
        if (set.Count == 0)
        {
            return (null, "至少需要选择一种权限。");
        }
        return ([.. CanonicalOrder.Where(set.Contains)], null);
    }

    /// <summary>判定密钥持有的权限集合是否满足 <paramref name="required" />。</summary>
    public static bool Allows(IEnumerable<string> permissions, string required) =>
        required switch
        {
            ApiKeyPermission.Read => permissions.Any(p => p is ApiKeyPermission.Read or ApiKeyPermission.Push or ApiKeyPermission.Withdraw),
            ApiKeyPermission.Push or ApiKeyPermission.Withdraw => permissions.Contains(required, StringComparer.Ordinal),
            _ => false
        };
}
