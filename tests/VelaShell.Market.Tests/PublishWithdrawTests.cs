using System.Net;
using System.Text.Json;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary><c>POST /api/publish/plugins/{id}/versions/{version}/withdraw</c> 离线安全边界测试。</summary>
[TestClass]
public class PublishWithdrawTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static async Task<string> SeedKeyAsync(InMemoryApiKeyStore store, List<string> patterns, List<string> permissions, CancellationToken ct)
    {
        GeneratedApiKey g = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = g.KeyId,
            OwnerSubject = PublishApiHost.Owner,
            Name = "ci",
            SecretHash = g.SecretHash,
            Patterns = patterns,
            Permissions = permissions,
            CreatedAt = created,
            ExpiresAt = expires,
            PurgeAt = expires.AddDays(180)
        }, ct));
        return g.Key;
    }

    [TestMethod]
    public async Task MissingWithdrawPermission_IsRejectedWith403BeforeDatabase()
    {
        InMemoryApiKeyStore store = new();
        string pushOnly = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Push], Ct);
        string readOnly = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Read], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));

        foreach (string key in (string[])[pushOnly, readOnly])
        {
            using HttpResponseMessage resp = await host.SendWithKeyAsync(key, HttpMethod.Post, "/api/publish/plugins/acme.one/versions/1.0.0/withdraw", Ct);
            JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Forbidden, Ct);
            Assert.AreEqual("missing_permission", json.GetProperty("code").GetString());
        }
    }

    [TestMethod]
    public async Task OutOfScopePlugin_IsRejectedWith403BeforeDatabase()
    {
        InMemoryApiKeyStore store = new();
        string scopedWithdraw = await SeedKeyAsync(store, ["acme.one"], [ApiKeyPermission.Withdraw], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));
        using HttpResponseMessage resp = await host.SendWithKeyAsync(scopedWithdraw, HttpMethod.Post, "/api/publish/plugins/acme.two/versions/1.0.0/withdraw", Ct);
        JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Forbidden, Ct);

        Assert.AreEqual("out_of_scope", json.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task SchemeIsolation_UserCannotCallPublishWithdraw_AndApiKeyCannotCallOwnerWithdraw()
    {
        InMemoryApiKeyStore store = new();
        string withdrawKey = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Withdraw], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow),
            configureApp: app => app.MapOwnerEndpoints());

        using (HttpResponseMessage userOnPublish = await host.SendAsUserAsync(
            PublishApiHost.Owner, HttpMethod.Post, "/api/publish/plugins/acme.one/versions/1.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, userOnPublish.StatusCode);
        }

        using HttpResponseMessage keyOnWeb = await host.SendWithKeyAsync(
            withdrawKey, HttpMethod.Post, "/api/plugins/acme.one/versions/1.0.0/withdraw", Ct);
        Assert.AreEqual(HttpStatusCode.Unauthorized, keyOnWeb.StatusCode);
    }
}
