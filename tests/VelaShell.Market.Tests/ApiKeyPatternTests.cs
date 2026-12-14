using VelaShell.Market.Api.Services.ApiKeys;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥插件范围的校验、归一与匹配规则。</summary>
[TestClass]
public class ApiKeyPatternTests
{
    [TestMethod]
    [DataRow("*", true)]
    [DataRow("acme.snippets", true)]
    [DataRow("acme.*", true)]
    [DataRow("acme.tools.*", true)]
    [DataRow("ACME.Snippets", true)]
    [DataRow("  acme.tools.*  ", true)]
    [DataRow("", false)]
    [DataRow("   ", false)]
    [DataRow("a*", false)]
    [DataRow("*.acme", false)]
    [DataRow("acme.*.x", false)]
    [DataRow("acme..*", false)]
    [DataRow(".*", false)]
    [DataRow("acme snippets", false)]
    [DataRow("acme_snippets", false)]
    [DataRow(".acme", false)]
    [DataRow("-acme", false)]
    [DataRow("acme.snippets?", false)]
    public void Explain_ValidatesPatternSyntax(string pattern, bool expectedValid)
    {
        Assert.AreEqual(expectedValid, ApiKeyPatterns.Explain(pattern) is null, $"pattern='{pattern}'");
    }

    [TestMethod]
    public void Normalize_LowercasesTrimsDeduplicatesAndEnforcesLimits()
    {
        (List<string>? normalized, string? error) = ApiKeyPatterns.Normalize(["  ACME.Snippets ", "acme.snippets", "Acme.*", "  *  "]);
        Assert.IsNull(error);
        Assert.IsNotNull(normalized);
        CollectionAssert.AreEqual((string[])["acme.snippets", "acme.*", "*"], normalized);

        // 0 条拒绝
        Assert.IsNotNull(ApiKeyPatterns.Normalize([]).Error);
        Assert.IsNotNull(ApiKeyPatterns.Normalize(null).Error);

        // 20 条通过、21 条拒绝
        string[] twenty = [.. Enumerable.Range(1, 20).Select(i => $"acme.p{i}")];
        Assert.IsNull(ApiKeyPatterns.Normalize(twenty).Error);

        string[] twentyOne = [.. Enumerable.Range(1, 21).Select(i => $"acme.p{i}")];
        Assert.IsNotNull(ApiKeyPatterns.Normalize(twentyOne).Error);

        // 长度超过 130 拒绝
        string tooLong = new string('a', 129) + ".*";
        Assert.IsNotNull(ApiKeyPatterns.Explain(tooLong));
    }

    [TestMethod]
    [DataRow("acme.*", "acme.snippets", true)]
    [DataRow("acme.*", "acme.tools.redis", true)]
    [DataRow("acme.*", "acme", false)]
    [DataRow("acme.*", "acme.", false)]
    [DataRow("acme.*", "acmex.snippets", false)]
    [DataRow("acme.*", "xacme.y", false)]
    [DataRow("*", "acme.snippets", true)]
    [DataRow("*", "anything", true)]
    [DataRow("acme.snip", "acme.snip", true)]
    [DataRow("acme.snip", "acme.snippets", false)]
    [DataRow("acme.snippets", "acme.snip", false)]
    public void Matches_EnforcesExactAndPrefixBoundaries(string pattern, string pluginId, bool expected)
    {
        Assert.AreEqual(expected, ApiKeyPatterns.Matches(pattern, pluginId), $"pattern='{pattern}', id='{pluginId}'");
    }
}
