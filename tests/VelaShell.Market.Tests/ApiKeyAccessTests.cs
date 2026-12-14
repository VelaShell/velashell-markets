using Microsoft.AspNetCore.Http;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary><see cref="ApiKeyAccess" /> 权限、范围与归属判定的完整矩阵与优先级测试。</summary>
[TestClass]
public class ApiKeyAccessTests
{
    private static readonly DateTime Expires = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ApiKeyGrant Grant(string[] patterns, string[] permissions, string owner = "sub-a") =>
        new("0123456789ab", owner, "ci", Expires, patterns, permissions);

    private static Plugin Plugin(string id, string owner) =>
        new() { Id = id, OwnerSubject = owner, DisplayName = id };

    [TestMethod]
    public void CheckScope_NullGrant_Returns403MissingPermission()
    {
        ApiKeyAccessResult result = ApiKeyAccess.CheckScope(null, ApiKeyPermission.Read, "acme.one");
        Assert.IsFalse(result.Allowed);
        Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
        Assert.AreEqual("missing_permission", result.Code);
    }

    [TestMethod]
    public void CheckScope_MissingPermissionTakesPrecedenceOverOutOfScope()
    {
        // 既缺 push 权限又不在范围内 -> 必须先报 missing_permission
        ApiKeyGrant readOnly = Grant(["acme.one"], [ApiKeyPermission.Read]);
        ApiKeyAccessResult result = ApiKeyAccess.CheckScope(readOnly, ApiKeyPermission.Push, "other.two");

        Assert.IsFalse(result.Allowed);
        Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
        Assert.AreEqual("missing_permission", result.Code);
    }

    [TestMethod]
    [DataRow(new[] { "read" }, "read", "acme.one", true, null)]
    [DataRow(new[] { "read" }, "push", "acme.one", false, "missing_permission")]
    [DataRow(new[] { "read" }, "withdraw", "acme.one", false, "missing_permission")]
    [DataRow(new[] { "push" }, "read", "acme.one", true, null)]
    [DataRow(new[] { "push" }, "push", "acme.one", true, null)]
    [DataRow(new[] { "push" }, "withdraw", "acme.one", false, "missing_permission")]
    [DataRow(new[] { "withdraw" }, "read", "acme.one", true, null)]
    [DataRow(new[] { "withdraw" }, "push", "acme.one", false, "missing_permission")]
    [DataRow(new[] { "withdraw" }, "withdraw", "acme.one", true, null)]
    [DataRow(new[] { "push" }, "push", "other.one", false, "out_of_scope")]
    [DataRow(new[] { "read" }, "read", "acmex.one", false, "out_of_scope")]
    public void CheckScope_Matrix(string[] perms, string required, string pluginId, bool allowed, string? expectedCode)
    {
        ApiKeyGrant grant = Grant(["acme.*"], perms);
        ApiKeyAccessResult result = ApiKeyAccess.CheckScope(grant, required, pluginId);

        Assert.AreEqual(allowed, result.Allowed);
        Assert.AreEqual(expectedCode, result.Code);
        Assert.AreEqual(allowed ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden, result.StatusCode);
    }

    [TestMethod]
    public void CheckOwnership_NullAndOtherOwnerProduceIdenticalNotFoundResult()
    {
        ApiKeyGrant grant = Grant(["*"], [ApiKeyPermission.Read], owner: "sub-a");

        ApiKeyAccessResult owned = ApiKeyAccess.CheckOwnership(grant, Plugin("acme.one", "sub-a"));
        Assert.IsTrue(owned.Allowed);

        ApiKeyAccessResult missing = ApiKeyAccess.CheckOwnership(grant, null);
        ApiKeyAccessResult foreign = ApiKeyAccess.CheckOwnership(grant, Plugin("other.x", "sub-b"));

        Assert.IsFalse(missing.Allowed);
        Assert.AreEqual(StatusCodes.Status404NotFound, missing.StatusCode);
        Assert.AreEqual("plugin_not_found", missing.Code);
        Assert.AreEqual(missing, foreign, "插件不存在与归属他人必须产出完全相等的结果对象");
    }
}
