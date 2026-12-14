using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥认证方案、隔离边界、最后使用节流、日志脱敏与选项校验。</summary>
[TestClass]
public class ApiKeyAuthenticationTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static async Task<(GeneratedApiKey Generated, ApiKey Record)> SeedKeyAsync(
        InMemoryApiKeyStore store,
        CancellationToken ct,
        string owner = PublishApiHost.Owner,
        string name = "ci-bot",
        List<string>? patterns = null,
        List<string>? permissions = null,
        DateTime? expiresAt = null,
        DateTime? revokedAt = null)
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = expiresAt ?? created.AddDays(90);
        ApiKey record = new()
        {
            Id = generated.KeyId,
            OwnerSubject = owner,
            Name = name,
            SecretHash = generated.SecretHash,
            Patterns = patterns ?? ["acme.*"],
            Permissions = permissions ?? [ApiKeyPermission.Push],
            CreatedAt = created,
            ExpiresAt = expires,
            RevokedAt = revokedAt,
            PurgeAt = expires.AddDays(180)
        };
        Assert.IsTrue(await store.TryInsertAsync(record, ct));
        return (generated, record);
    }

    [TestMethod]
    public async Task ValidKey_WhoAmI_ReturnsExactContractFields()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        (GeneratedApiKey generated, ApiKey record) = await SeedKeyAsync(store, Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);
        using HttpResponseMessage response = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct);
        JsonElement json = await PublishApiHost.ReadJsonAsync(response, HttpStatusCode.OK, Ct);

        SalesJson.AssertFields(json, "keyId", "name", "patterns", "permissions", "expiresAt");
        Assert.AreEqual(generated.KeyId, json.GetProperty("keyId").GetString());
        Assert.AreEqual("ci-bot", json.GetProperty("name").GetString());
        CollectionAssert.AreEqual((string[])["acme.*"], json.GetProperty("patterns").EnumerateArray().Select(e => e.GetString()).ToArray());
        CollectionAssert.AreEqual((string[])["push"], json.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.AreEqual(record.ExpiresAt, SalesJson.Utc(json.GetProperty("expiresAt")));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("Basic dXNlcjpwYXNz")]
    [DataRow("Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig")]
    [DataRow("Bearer not-a-vela-key")]
    public async Task MissingOrNonVelaAuthorization_Returns401InvalidKeyWithoutQueryingStore(string? authorization)
    {
        InMemoryApiKeyStore store = new();
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store);

        using HttpResponseMessage response = await host.SendAsync(HttpMethod.Get, "/api/publish/whoami", Ct, authorization: authorization);
        JsonElement json = await PublishApiHost.ReadJsonAsync(response, HttpStatusCode.Unauthorized, Ct);

        Assert.AreEqual("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.AreEqual("invalid_key", json.GetProperty("code").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("error").GetString()));
        Assert.AreEqual(0, store.FindCalls);
    }

    [TestMethod]
    public async Task BadChecksumKey_Returns401WithoutQueryingStore()
    {
        InMemoryApiKeyStore store = new();
        (GeneratedApiKey generated, _) = await SeedKeyAsync(store, Ct);
        string corruptedCheck = generated.Key[..^1] + (generated.Key[^1] == '0' ? '1' : '0');

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store);
        using HttpResponseMessage response = await host.SendWithKeyAsync(corruptedCheck, HttpMethod.Get, "/api/publish/whoami", Ct);
        JsonElement json = await PublishApiHost.ReadJsonAsync(response, HttpStatusCode.Unauthorized, Ct);

        Assert.AreEqual("invalid_key", json.GetProperty("code").GetString());
        Assert.AreEqual(0, store.FindCalls, "校验位不通过时绝不查库");
    }

    [TestMethod]
    public async Task ExistingKeyIdWithWrongSecret_Returns401InvalidKey()
    {
        InMemoryApiKeyStore store = new();
        (GeneratedApiKey generated, _) = await SeedKeyAsync(store, Ct);
        // 构造同 keyId、不同 secret 且校验位合法的假串。
        GeneratedApiKey other = ApiKeyFormat.Generate();
        string forgedBody = $"vela_{generated.KeyId}_{other.Key.Substring(18, 64)}";
        string forgedCheck = ApiKeyFormat.Hash(forgedBody)[..6];
        string forgedKey = forgedBody + forgedCheck;
        Assert.IsTrue(ApiKeyFormat.TryParse(forgedKey, out string parsedId));
        Assert.AreEqual(generated.KeyId, parsedId);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store);
        using HttpResponseMessage response = await host.SendWithKeyAsync(forgedKey, HttpMethod.Get, "/api/publish/whoami", Ct);
        JsonElement json = await PublishApiHost.ReadJsonAsync(response, HttpStatusCode.Unauthorized, Ct);

        Assert.AreEqual("invalid_key", json.GetProperty("code").GetString());
        Assert.AreEqual(1, store.FindCalls);
    }

    [TestMethod]
    public async Task ExpiredAndRevokedKeys_AreRejectedWithSpecificCodes_AndRevocationIsImmediate()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        (GeneratedApiKey expiring, ApiKey expiringRecord) = await SeedKeyAsync(store, Ct);
        (GeneratedApiKey revocable, _) = await SeedKeyAsync(store, Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        // 先成功调用一次,立刻吊销,下一次立即 401 key_revoked
        using (HttpResponseMessage ok = await host.SendWithKeyAsync(revocable.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        }
        Assert.IsTrue(await store.RevokeAsync(revocable.KeyId, PublishApiHost.Owner, null, clock.Now.UtcDateTime, Ct));
        using (HttpResponseMessage revokedResp = await host.SendWithKeyAsync(revocable.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(revokedResp, HttpStatusCode.Unauthorized, Ct);
            Assert.AreEqual("key_revoked", json.GetProperty("code").GetString());
        }

        // 时钟拨到恰好等于 ExpiresAt -> 401 key_expired
        clock.Now = new DateTimeOffset(expiringRecord.ExpiresAt, TimeSpan.Zero);
        using (HttpResponseMessage expiredResp = await host.SendWithKeyAsync(expiring.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(expiredResp, HttpStatusCode.Unauthorized, Ct);
            Assert.AreEqual("key_expired", json.GetProperty("code").GetString());
        }
    }

    [TestMethod]
    public async Task LastUsedMetadata_IsWrittenAndThrottledForOneMinute()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        (GeneratedApiKey generated, _) = await SeedKeyAsync(store, Ct);
        string longAgent = "vela-plugin/" + new string('x', 250);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using (HttpResponseMessage r1 = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct, userAgent: longAgent))
        {
            Assert.AreEqual(HttpStatusCode.OK, r1.StatusCode);
        }
        Assert.AreEqual(1, store.TouchCalls);
        ApiKey? afterFirst = await store.FindAsync(generated.KeyId, Ct);
        Assert.IsNotNull(afterFirst);
        Assert.AreEqual(BaseNow.UtcDateTime, afterFirst.LastUsedAt);
        Assert.IsFalse(string.IsNullOrEmpty(afterFirst.LastUsedAddress));
        Assert.AreEqual(200, afterFirst.LastUsedAgent?.Length, "User-Agent 应截断到 200 字符");

        // 30 秒后同地址再次调用:不重写库
        clock.Now = BaseNow.AddSeconds(30);
        using (HttpResponseMessage r2 = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct, userAgent: "vela-plugin/2.0"))
        {
            Assert.AreEqual(HttpStatusCode.OK, r2.StatusCode);
        }
        Assert.AreEqual(1, store.TouchCalls);

        // 再前进 31 秒(距首次满 61 秒):再次写入
        clock.Now = BaseNow.AddSeconds(61);
        using (HttpResponseMessage r3 = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct, userAgent: "vela-plugin/2.0"))
        {
            Assert.AreEqual(HttpStatusCode.OK, r3.StatusCode);
        }
        Assert.AreEqual(2, store.TouchCalls);
        ApiKey? afterThird = await store.FindAsync(generated.KeyId, Ct);
        Assert.AreEqual(BaseNow.AddSeconds(61).UtcDateTime, afterThird?.LastUsedAt);
        Assert.AreEqual("vela-plugin/2.0", afterThird?.LastUsedAgent);
    }

    [TestMethod]
    public async Task UserSessionCannotCallPublishEndpoint_AndApiKeyPrincipalHasNoSubClaim()
    {
        InMemoryApiKeyStore store = new();
        (GeneratedApiKey generated, _) = await SeedKeyAsync(store, Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow), configureApp: app =>
        {
            app.MapGet("/test/claims", (ClaimsPrincipal user) => Results.Ok(user.Claims.Select(c => c.Type).ToArray()))
               .RequireAuthorization(MarketPolicies.ApiKey);
        });

        // 已登录用户不能调 /api/publish/whoami
        using (HttpResponseMessage userResp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, userResp.StatusCode);
        }

        // API 密钥主体不含 sub 或 NameIdentifier 声明
        using HttpResponseMessage probeResp = await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/test/claims", Ct);
        JsonElement claims = await PublishApiHost.ReadJsonAsync(probeResp, HttpStatusCode.OK, Ct);
        string[] claimTypes = [.. claims.EnumerateArray().Select(c => c.GetString()!)];
        CollectionAssert.DoesNotContain(claimTypes, "sub");
        CollectionAssert.DoesNotContain(claimTypes, ClaimTypes.NameIdentifier);
        CollectionAssert.Contains(claimTypes, ApiKeyDefaults.KeyIdClaim);
        CollectionAssert.Contains(claimTypes, ApiKeyDefaults.OwnerClaim);
    }

    [TestMethod]
    public async Task LogsContainKeyId_NeverPlaintextSecretOrHash()
    {
        InMemoryApiKeyStore store = new();
        SalesClock clock = new(BaseNow);
        (GeneratedApiKey generated, ApiKey record) = await SeedKeyAsync(store, Ct);
        string secretSegment = generated.Key.Substring(18, 64);

        // 构造同 keyId、错误 secret 的合法格式串触发哈希不匹配告警
        GeneratedApiKey wrong = ApiKeyFormat.Generate();
        string wrongBody = $"vela_{generated.KeyId}_{wrong.Key.Substring(18, 64)}";
        string wrongKey = wrongBody + ApiKeyFormat.Hash(wrongBody)[..6];

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: clock);

        using (await host.SendWithKeyAsync(wrongKey, HttpMethod.Get, "/api/publish/whoami", Ct)) { }
        using (await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct)) { }
        clock.Now = new DateTimeOffset(record.ExpiresAt, TimeSpan.Zero);
        using (await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct)) { }
        Assert.IsTrue(await store.RevokeAsync(generated.KeyId, PublishApiHost.Owner, null, clock.Now.UtcDateTime, Ct));
        using (await host.SendWithKeyAsync(generated.Key, HttpMethod.Get, "/api/publish/whoami", Ct)) { }

        string allLogs = host.Logs.Text;
        Assert.IsTrue(allLogs.Contains(generated.KeyId, StringComparison.Ordinal), "日志里应当记下 keyId 以便追溯");
        Assert.IsFalse(allLogs.Contains(secretSegment, StringComparison.Ordinal), "日志绝不能泄露密钥 secret 段");
        Assert.IsFalse(allLogs.Contains(wrong.Key.Substring(18, 64), StringComparison.Ordinal), "日志绝不能泄露错误密钥的 secret 段");
        Assert.IsFalse(allLogs.Contains(generated.SecretHash, StringComparison.Ordinal), "日志绝不能泄露 SecretHash");
    }

    [TestMethod]
    public async Task DisabledFeature_ExposesOnlySettingsEndpointWithEnabledFalse()
    {
        ApiKeyOptions disabled = new() { Enabled = false };
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, options: disabled);

        Assert.IsFalse(host.Routes.Any(r => r.Route.StartsWith("/api/publish", StringComparison.Ordinal)),
            "功能关闭时不得挂载任何 /api/publish 路由");

        using HttpResponseMessage resp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Get, "/api/me/api-keys/settings", Ct);
        JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.OK, Ct);
        SalesJson.AssertFields(json, "enabled", "maxLifetimeDays", "defaultLifetimeDays", "maxActiveKeys", "uploadPath");
        Assert.IsFalse(json.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("/api/publish/uploads", json.GetProperty("uploadPath").GetString());
    }

    [TestMethod]
    public void InvalidOptions_ThrowAtStartupWhenEnabled()
    {
        ApiKeyOptions[] bad =
        [
            new() { Enabled = true, MaxLifetimeDays = 0 },
            new() { Enabled = true, MaxLifetimeDays = 366 },
            new() { Enabled = true, MaxLifetimeDays = 30, DefaultLifetimeDays = 31 },
            new() { Enabled = true, DefaultLifetimeDays = 0 },
            new() { Enabled = true, MaxActiveKeysPerUser = 0 },
            new() { Enabled = true, RequestsPerMinute = 0 },
            new() { Enabled = true, PushesPerHour = 0 }
        ];

        foreach (ApiKeyOptions opt in bad)
        {
            ServiceCollection services = new();
            Assert.ThrowsExactly<InvalidOperationException>(() => services.AddApiKeys(opt));
        }
    }
}
