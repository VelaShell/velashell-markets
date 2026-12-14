using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥权限的归一与隐含关系真值表。</summary>
[TestClass]
public class ApiKeyPermissionTests
{
    [TestMethod]
    public void Normalize_DeduplicatesSortsAndRejectsInvalid()
    {
        (List<string>? perms, string? error) = ApiKeyPermissions.Normalize(["WITHDRAW", " read ", "push", "withdraw"]);
        Assert.IsNull(error);
        Assert.IsNotNull(perms);
        CollectionAssert.AreEqual((string[])[ApiKeyPermission.Read, ApiKeyPermission.Push, ApiKeyPermission.Withdraw], perms);

        Assert.IsNotNull(ApiKeyPermissions.Normalize([]).Error);
        Assert.IsNotNull(ApiKeyPermissions.Normalize(null).Error);
        Assert.IsNotNull(ApiKeyPermissions.Normalize(["admin"]).Error);
        Assert.IsNotNull(ApiKeyPermissions.Normalize(["push", "claim"]).Error);
    }

    [TestMethod]
    [DataRow(new[] { "read" }, "read", true)]
    [DataRow(new[] { "read" }, "push", false)]
    [DataRow(new[] { "read" }, "withdraw", false)]
    [DataRow(new[] { "push" }, "read", true)]
    [DataRow(new[] { "push" }, "push", true)]
    [DataRow(new[] { "push" }, "withdraw", false)]
    [DataRow(new[] { "withdraw" }, "read", true)]
    [DataRow(new[] { "withdraw" }, "push", false)]
    [DataRow(new[] { "withdraw" }, "withdraw", true)]
    [DataRow(new[] { "push", "withdraw" }, "read", true)]
    [DataRow(new[] { "push", "withdraw" }, "push", true)]
    [DataRow(new[] { "push", "withdraw" }, "withdraw", true)]
    [DataRow(new[] { "push", "withdraw" }, "unknown", false)]
    public void Allows_FollowsPermissionTruthTable(string[] granted, string required, bool expected)
    {
        Assert.AreEqual(expected, ApiKeyPermissions.Allows(granted, required));
    }
}
