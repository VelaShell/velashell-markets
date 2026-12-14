using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Tests;

/// <summary>
/// 网页撤回回归与 API 密钥撤回的真 Mongo 集成测试。没设 <c>MARKET_TEST_MONGO</c> 时跳过(Inconclusive)。
/// </summary>
[TestClass]
public class PublishWithdrawMongoTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static async Task SeedPublishedVersionAsync(PublishApiHost host, MarketDbContext db, string pluginId, string version, CancellationToken ct)
    {
        string objectKey = PackageStorage.BuildObjectKey(pluginId, version);
        PluginVersion doc = new()
        {
            Id = ObjectId.GenerateNewId(),
            PluginId = pluginId,
            Version = version,
            Status = PluginVersionStatus.Published,
            ApiLevel = 3,
            PayloadSha256 = new string('a', 64),
            FileSha256 = new string('b', 64),
            ObjectKey = objectKey,
            UploadedBySubject = PublishApiHost.Owner
        };
        await db.Versions.InsertOneAsync(doc, cancellationToken: ct);
        await host.Storage.PutQuarantineAsync(objectKey, new MemoryStream([1, 2, 3]), ct);
        await host.Storage.PromoteAsync(doc, ct);
    }

    private static async Task<string> SeedKeyAsync(IApiKeyStore store, string owner, List<string> patterns, List<string> permissions, CancellationToken ct)
    {
        GeneratedApiKey g = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = g.KeyId,
            OwnerSubject = owner,
            Name = "ci-withdraw",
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
    public async Task WebWithdrawRegression_PreservesOwnerModeratorStrangerAndRollbackBehavior()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One", LatestVersion = "2.0.0" },
            cancellationToken: Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow),
            configureApp: app => app.MapOwnerEndpoints());
        await SeedPublishedVersionAsync(host, fixture.Db, "acme.one", "1.0.0", Ct);
        await SeedPublishedVersionAsync(host, fixture.Db, "acme.one", "2.0.0", Ct);
        await fixture.Db.Versions.InsertOneAsync(new PluginVersion
        {
            Id = ObjectId.GenerateNewId(),
            PluginId = "acme.one",
            Version = "3.0.0",
            Status = PluginVersionStatus.Quarantined,
            PayloadSha256 = new string('c', 64),
            FileSha256 = new string('d', 64),
            ObjectKey = PackageStorage.BuildObjectKey("acme.one", "3.0.0"),
            UploadedBySubject = PublishApiHost.Owner
        }, cancellationToken: Ct);

        // 陌生人 -> 403
        using (HttpResponseMessage r = await host.SendAsUserAsync(PublishApiHost.Stranger, HttpMethod.Post, "/api/plugins/acme.one/versions/2.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, r.StatusCode);
        }

        // 非 Published 版本 -> 404
        using (HttpResponseMessage r = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/plugins/acme.one/versions/3.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
        }

        // 所有者撤回 2.0.0 -> 204,回退到 1.0.0
        using (HttpResponseMessage r = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/plugins/acme.one/versions/2.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, r.StatusCode);
        }
        Assert.AreEqual(PluginVersionStatus.Withdrawn, (await fixture.Db.Versions.Find(v => v.PluginId == "acme.one" && v.Version == "2.0.0").FirstAsync(Ct)).Status);
        Assert.AreEqual("1.0.0", (await fixture.Db.Plugins.Find(p => p.Id == "acme.one").FirstAsync(Ct)).LatestVersion);
        Assert.AreEqual($"vpx-public/{PackageStorage.BuildObjectKey("acme.one", "1.0.0")}", host.S3.Keys);

        // 审核员撤回剩下的 1.0.0 -> 204,LatestVersion 变空
        using (HttpResponseMessage r = await host.SendAsUserAsync(PublishApiHost.Moderator, HttpMethod.Post, "/api/plugins/acme.one/versions/1.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, r.StatusCode);
        }
        Assert.IsNull((await fixture.Db.Plugins.Find(p => p.Id == "acme.one").FirstAsync(Ct)).LatestVersion);
        Assert.AreEqual("", host.S3.Keys);
    }

    [TestMethod]
    public async Task KeyWithdraw_MatchesWebWithdrawAndEnforcesPermissionsScopeAndOwnership()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertManyAsync(
        [
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One", LatestVersion = "2.0.0" },
            new Plugin { Id = "other.x", OwnerSubject = PublishApiHost.Stranger, DisplayName = "Other", LatestVersion = "1.0.0" }
        ], cancellationToken: Ct);

        ApiKeyStore store = new(fixture.Db);
        string withdrawKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["acme.*"], [ApiKeyPermission.Withdraw], Ct);
        string pushOnlyKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["acme.*"], [ApiKeyPermission.Push], Ct);
        string starWithdrawKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["*"], [ApiKeyPermission.Withdraw], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));
        await SeedPublishedVersionAsync(host, fixture.Db, "acme.one", "1.0.0", Ct);
        await SeedPublishedVersionAsync(host, fixture.Db, "acme.one", "2.0.0", Ct);
        await SeedPublishedVersionAsync(host, fixture.Db, "other.x", "1.0.0", Ct);

        // 只有 push -> 403,状态与桶不变
        using (HttpResponseMessage r = await host.SendWithKeyAsync(pushOnlyKey, HttpMethod.Post, "/api/publish/plugins/acme.one/versions/2.0.0/withdraw", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(r, HttpStatusCode.Forbidden, Ct);
            Assert.AreEqual("missing_permission", json.GetProperty("code").GetString());
        }

        // 越范围 -> 403
        using (HttpResponseMessage r = await host.SendWithKeyAsync(withdrawKey, HttpMethod.Post, "/api/publish/plugins/other.x/versions/1.0.0/withdraw", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(r, HttpStatusCode.Forbidden, Ct);
            Assert.AreEqual("out_of_scope", json.GetProperty("code").GetString());
        }

        // 归别人(范围 *) -> 404 plugin_not_found,别人的版本与桶不变
        using (HttpResponseMessage r = await host.SendWithKeyAsync(starWithdrawKey, HttpMethod.Post, "/api/publish/plugins/other.x/versions/1.0.0/withdraw", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(r, HttpStatusCode.NotFound, Ct);
            Assert.AreEqual("plugin_not_found", json.GetProperty("code").GetString());
        }
        Assert.AreEqual(PluginVersionStatus.Published, (await fixture.Db.Versions.Find(v => v.PluginId == "other.x" && v.Version == "1.0.0").FirstAsync(Ct)).Status);

        // 带 withdraw 权限撤回 acme.one@2.0.0 -> 204,与网页撤回完全同终态
        using (HttpResponseMessage r = await host.SendWithKeyAsync(withdrawKey, HttpMethod.Post, "/api/publish/plugins/acme.one/versions/2.0.0/withdraw", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NoContent, r.StatusCode);
        }
        Assert.AreEqual(PluginVersionStatus.Withdrawn, (await fixture.Db.Versions.Find(v => v.PluginId == "acme.one" && v.Version == "2.0.0").FirstAsync(Ct)).Status);
        Assert.AreEqual("1.0.0", (await fixture.Db.Plugins.Find(p => p.Id == "acme.one").FirstAsync(Ct)).LatestVersion);
        Assert.IsFalse(host.S3.Keys.Contains(PackageStorage.BuildObjectKey("acme.one", "2.0.0"), StringComparison.Ordinal));

        // 再次撤回已撤回(非 Published)的版本 -> 404
        using HttpResponseMessage repeat = await host.SendWithKeyAsync(withdrawKey, HttpMethod.Post, "/api/publish/plugins/acme.one/versions/2.0.0/withdraw", Ct);
        Assert.AreEqual(HttpStatusCode.NotFound, repeat.StatusCode);
    }
}
