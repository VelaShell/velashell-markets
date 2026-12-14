using System.Net;
using System.Text.Json;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥管理端点(用户生成/列表/吊销)与审核员吊销端点的离线测试。</summary>
[TestClass]
public class ApiKeyEndpointTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task Create_ReturnsPlaintextOnce_StoresOnlyHash_AndWorksWithWhoAmI()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using HttpResponseMessage createResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "  CI Release  ", patterns = new[] { "ACME.*" }, permissions = new[] { "withdraw", "push" }, expiresInDays = 30 });
        JsonElement created = await PublishApiHost.ReadJsonAsync(createResp, HttpStatusCode.Created, Ct);

        Assert.IsTrue(createResp.Headers.CacheControl?.NoStore == true, "201 必须带 Cache-Control: no-store");
        SalesJson.AssertFields(created, "id", "name", "patterns", "permissions", "createdAt", "expiresAt", "state", "key");

        string keyId = created.GetProperty("id").GetString()!;
        string key = created.GetProperty("key").GetString()!;
        Assert.AreEqual("CI Release", created.GetProperty("name").GetString());
        CollectionAssert.AreEqual((string[])["acme.*"], created.GetProperty("patterns").EnumerateArray().Select(e => e.GetString()).ToArray());
        CollectionAssert.AreEqual((string[])["push", "withdraw"], created.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.AreEqual(BaseNow.UtcDateTime, SalesJson.Utc(created.GetProperty("createdAt")));
        Assert.AreEqual(BaseNow.UtcDateTime.AddDays(30), SalesJson.Utc(created.GetProperty("expiresAt")));
        Assert.AreEqual(ApiKeyState.Active, created.GetProperty("state").GetString());

        Assert.IsTrue(ApiKeyFormat.TryParse(key, out string parsedId));
        Assert.AreEqual(keyId, parsedId);

        ApiKey? stored = await store.FindAsync(keyId, Ct);
        Assert.IsNotNull(stored);
        Assert.AreEqual(ApiKeyFormat.Hash(key), stored.SecretHash);
        Assert.AreNotEqual(key, stored.SecretHash);
        Assert.AreEqual(BaseNow.UtcDateTime.AddDays(30 + 180), stored.PurgeAt);

        // 生成出来的明文密钥可以直接调 /api/publish/whoami
        using HttpResponseMessage whoamiResp = await host.SendWithKeyAsync(key, HttpMethod.Get, "/api/publish/whoami", Ct);
        JsonElement whoami = await PublishApiHost.ReadJsonAsync(whoamiResp, HttpStatusCode.OK, Ct);
        Assert.AreEqual(keyId, whoami.GetProperty("keyId").GetString());
        Assert.AreEqual("CI Release", whoami.GetProperty("name").GetString());

        // 日志里含 keyId 但不含明文 secret 段
        string logs = host.Logs.Text;
        Assert.IsTrue(logs.Contains(keyId, StringComparison.Ordinal));
        Assert.IsFalse(logs.Contains(key.Substring(18, 64), StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task List_ReturnsOwnKeysOnlyWithExactFieldsAndNoSecret()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using (await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "first", patterns = new[] { "acme.a" }, permissions = new[] { "read" } })) { }
        clock.Now = BaseNow.AddMinutes(5);
        using (await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "second", patterns = new[] { "acme.b" }, permissions = new[] { "push" } })) { }
        using (await host.SendAsUserAsync(PublishApiHost.Stranger, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "stranger-key", patterns = new[] { "*" }, permissions = new[] { "read" } })) { }

        using HttpResponseMessage listResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, "/api/me/api-keys", Ct);
        JsonElement list = await PublishApiHost.ReadJsonAsync(listResp, HttpStatusCode.OK, Ct);
        JsonElement[] items = [.. list.EnumerateArray()];
        Assert.AreEqual(2, items.Length);
        Assert.AreEqual("second", items[0].GetProperty("name").GetString());
        Assert.AreEqual("first", items[1].GetProperty("name").GetString());

        foreach (JsonElement item in items)
        {
            SalesJson.AssertFields(item,
                "id", "name", "patterns", "permissions", "createdAt", "expiresAt",
                "revokedAt", "revokeReason", "lastUsedAt", "lastUsedAddress", "lastUsedAgent", "state");
            Assert.IsFalse(item.TryGetProperty("key", out _));
            Assert.IsFalse(item.TryGetProperty("secretHash", out _));
        }

        // 另一个用户只能看到自己的
        using HttpResponseMessage otherResp = await host.SendAsUserAsync(PublishApiHost.Stranger, HttpMethod.Get, "/api/me/api-keys", Ct);
        JsonElement otherList = await PublishApiHost.ReadJsonAsync(otherResp, HttpStatusCode.OK, Ct);
        Assert.AreEqual(1, otherList.GetArrayLength());
        Assert.AreEqual("stranger-key", otherList[0].GetProperty("name").GetString());
    }

    [TestMethod]
    public async Task Create_ValidatesAllInputsAndUsesDefaultLifetimeWhenOmitted()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        ApiKeyOptions options = new() { Enabled = true, MaxLifetimeDays = 180, DefaultLifetimeDays = 45 };
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, options: options, time: clock);

        object[] invalidBodies =
        [
            new { name = "", patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = "   ", patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = new string('a', 65), patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = "bad\nname", patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = "ok", patterns = Array.Empty<string>(), permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = "ok", patterns = new[] { "acme..*" }, permissions = new[] { "push" }, expiresInDays = (int?)30 },
            new { name = "ok", patterns = new[] { "*" }, permissions = Array.Empty<string>(), expiresInDays = (int?)30 },
            new { name = "ok", patterns = new[] { "*" }, permissions = new[] { "admin" }, expiresInDays = (int?)30 },
            new { name = "ok", patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)0 },
            new { name = "ok", patterns = new[] { "*" }, permissions = new[] { "push" }, expiresInDays = (int?)181 }
        ];

        foreach (object body in invalidBodies)
        {
            using HttpResponseMessage resp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct, jsonBody: body);
            JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.BadRequest, Ct);
            Assert.AreEqual("invalid_request", json.GetProperty("code").GetString());
        }

        // 不传 expiresInDays -> 使用 DefaultLifetimeDays (45)
        using HttpResponseMessage okResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "default-ttl", patterns = new[] { "acme.demo" }, permissions = new[] { "push" } });
        JsonElement ok = await PublishApiHost.ReadJsonAsync(okResp, HttpStatusCode.Created, Ct);
        Assert.AreEqual(BaseNow.UtcDateTime.AddDays(45), SalesJson.Utc(ok.GetProperty("expiresAt")));
    }

    [TestMethod]
    public async Task ActiveLimit_EnforcesMaxActiveKeys_AndRevokingFreesASlot()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        ApiKeyOptions options = new() { Enabled = true, MaxActiveKeysPerUser = 2 };
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, options: options, time: clock);

        using HttpResponseMessage r1 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "k1", patterns = new[] { "*" }, permissions = new[] { "read" } });
        string firstId = (await PublishApiHost.ReadJsonAsync(r1, HttpStatusCode.Created, Ct)).GetProperty("id").GetString()!;

        using HttpResponseMessage r2 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "k2", patterns = new[] { "*" }, permissions = new[] { "read" } });
        await PublishApiHost.ReadJsonAsync(r2, HttpStatusCode.Created, Ct);

        using HttpResponseMessage r3 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "k3", patterns = new[] { "*" }, permissions = new[] { "read" } });
        JsonElement conflict = await PublishApiHost.ReadJsonAsync(r3, HttpStatusCode.Conflict, Ct);
        Assert.AreEqual("too_many_keys", conflict.GetProperty("code").GetString());

        // 吊销第一把后又能再建一把
        using (HttpResponseMessage del = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Delete, $"/api/me/api-keys/{firstId}", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, del.StatusCode);
        }
        using HttpResponseMessage r4 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "k4", patterns = new[] { "*" }, permissions = new[] { "read" } });
        await PublishApiHost.ReadJsonAsync(r4, HttpStatusCode.Created, Ct);
    }

    [TestMethod]
    public async Task OwnerDelete_IsIdempotentAndDoesNotLeakOtherUsersKeys()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using HttpResponseMessage createResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "mine", patterns = new[] { "*" }, permissions = new[] { "push" } });
        string keyId = (await PublishApiHost.ReadJsonAsync(createResp, HttpStatusCode.Created, Ct)).GetProperty("id").GetString()!;

        // 陌生人删别人的 vs 删不存在的 -> 同样的 404 与同样的应答体
        using HttpResponseMessage otherDel = await host.SendAsUserAsync(PublishApiHost.Stranger, HttpMethod.Delete, $"/api/me/api-keys/{keyId}", Ct);
        string otherBody = await otherDel.Content.ReadAsStringAsync(Ct);
        using HttpResponseMessage missingDel = await host.SendAsUserAsync(PublishApiHost.Stranger, HttpMethod.Delete, "/api/me/api-keys/000000000000", Ct);
        string missingBody = await missingDel.Content.ReadAsStringAsync(Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, otherDel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, missingDel.StatusCode);
        Assert.AreEqual(missingBody, otherBody);

        // 所有者删自己的 -> 204,再删一次仍 204,列表里 state=revoked
        using (HttpResponseMessage del1 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Delete, $"/api/me/api-keys/{keyId}", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, del1.StatusCode);
        }
        using (HttpResponseMessage del2 = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Delete, $"/api/me/api-keys/{keyId}", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, del2.StatusCode);
        }
        using HttpResponseMessage listResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, "/api/me/api-keys", Ct);
        JsonElement list = await PublishApiHost.ReadJsonAsync(listResp, HttpStatusCode.OK, Ct);
        Assert.AreEqual(ApiKeyState.Revoked, list[0].GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, list[0].GetProperty("revokeReason").ValueKind);
    }

    [TestMethod]
    public async Task ModeratorRevoke_RequiresModeratorAndReason_AndShowsReasonToOwner()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using HttpResponseMessage createResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "compromised", patterns = new[] { "*" }, permissions = new[] { "push" } });
        string keyId = (await PublishApiHost.ReadJsonAsync(createResp, HttpStatusCode.Created, Ct)).GetProperty("id").GetString()!;

        // 非审核员 -> 403
        using (HttpResponseMessage nonMod = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, $"/api/moderation/api-keys/{keyId}/revoke", Ct,
            jsonBody: new { reason = "test" }))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, nonMod.StatusCode);
        }

        // 审核员不填原因 -> 400
        using (HttpResponseMessage noReason = await host.SendAsUserAsync(PublishApiHost.Moderator, HttpMethod.Post, $"/api/moderation/api-keys/{keyId}/revoke", Ct,
            jsonBody: new { reason = "   " }))
        {
            await PublishApiHost.ReadJsonAsync(noReason, HttpStatusCode.BadRequest, Ct);
        }

        // 不存在的 keyId -> 404
        using (HttpResponseMessage missing = await host.SendAsUserAsync(PublishApiHost.Moderator, HttpMethod.Post, "/api/moderation/api-keys/000000000000/revoke", Ct,
            jsonBody: new { reason = "leaked in public log" }))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // 成功吊销 -> 204,所有者在列表里看到原因
        using (HttpResponseMessage ok = await host.SendAsUserAsync(PublishApiHost.Moderator, HttpMethod.Post, $"/api/moderation/api-keys/{keyId}/revoke", Ct,
            jsonBody: new { reason = "密钥疑似泄露" }))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, ok.StatusCode);
        }

        using HttpResponseMessage listResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, "/api/me/api-keys", Ct);
        JsonElement list = await PublishApiHost.ReadJsonAsync(listResp, HttpStatusCode.OK, Ct);
        Assert.AreEqual(ApiKeyState.Revoked, list[0].GetProperty("state").GetString());
        Assert.AreEqual("密钥疑似泄露", list[0].GetProperty("revokeReason").GetString());
    }

    [TestMethod]
    public async Task ManagementEndpoints_RejectApiKeysAndAnonymousRequests()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using HttpResponseMessage createResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "bot", patterns = new[] { "*" }, permissions = new[] { "read", "push", "withdraw" } });
        JsonElement created = await PublishApiHost.ReadJsonAsync(createResp, HttpStatusCode.Created, Ct);
        string keyId = created.GetProperty("id").GetString()!;
        string key = created.GetProperty("key").GetString()!;

        // API 密钥不能调任何管理接口或审核员接口 -> 401
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendWithKeyAsync(key, HttpMethod.Get, "/api/me/api-keys", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendWithKeyAsync(key, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "x", patterns = new[] { "*" }, permissions = new[] { "read" } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendWithKeyAsync(key, HttpMethod.Delete, $"/api/me/api-keys/{keyId}", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendWithKeyAsync(key, HttpMethod.Post, $"/api/moderation/api-keys/{keyId}/revoke", Ct,
            jsonBody: new { reason = "x" })).StatusCode);

        // 未登录 -> 401
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsUserAsync(null, HttpMethod.Get, "/api/me/api-keys", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsUserAsync(null, HttpMethod.Get, "/api/me/api-keys/settings", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.SendAsUserAsync(null, HttpMethod.Post, "/api/me/api-keys", Ct,
            jsonBody: new { name = "x", patterns = new[] { "*" }, permissions = new[] { "read" } })).StatusCode);
    }
}
