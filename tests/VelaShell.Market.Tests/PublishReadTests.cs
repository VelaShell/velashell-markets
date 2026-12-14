using System.Net;
using System.Text.Json;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary><c>/api/publish/*</c> 只读端点在查库之前的离线拒绝测试。</summary>
[TestClass]
public class PublishReadTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task OutOfScopePluginId_IsRejectedBeforeTouchingDatabase()
    {
        InMemoryApiKeyStore store = new();
        GeneratedApiKey generated = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = generated.KeyId,
            OwnerSubject = PublishApiHost.Owner,
            Name = "scoped-reader",
            SecretHash = generated.SecretHash,
            Patterns = ["acme.one"],
            Permissions = [ApiKeyPermission.Read],
            CreatedAt = created,
            ExpiresAt = expires,
            PurgeAt = expires.AddDays(180)
        }, Ct));

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));

        foreach (string path in (string[])["/api/publish/plugins/acme.two/versions", "/api/publish/plugins/acme.two/versions/1.0.0"])
        {
            using HttpResponseMessage resp = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, path, Ct);
            JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Forbidden, Ct);
            Assert.AreEqual("out_of_scope", json.GetProperty("code").GetString(), path);
        }
    }

    [TestMethod]
    public async Task UserSession_CannotAccessPublishReadEndpoints()
    {
        InMemoryApiKeyStore store = new();
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));

        foreach (string path in (string[])["/api/publish/plugins", "/api/publish/plugins/acme.one/versions", "/api/publish/plugins/acme.one/versions/1.0.0"])
        {
            using HttpResponseMessage resp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, path, Ct);
            Assert.AreEqual(HttpStatusCode.Unauthorized, resp.StatusCode, path);
        }
    }
}
