using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Tests;

/// <summary>
/// <c>POST /api/publish/uploads</c> 的真 Mongo 集成测试。没设 <c>MARKET_TEST_MONGO</c> 时跳过(Inconclusive)。
/// </summary>
[TestClass]
public class PublishUploadMongoTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
    private string _work = null!;

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestInitialize]
    public void Setup()
    {
        _work = Path.Combine(Path.GetTempPath(), "market-upload-mongo-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_work);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // 清理失败不影响断言。
        }
    }

    private static async Task<GeneratedApiKey> SeedKeyAsync(IApiKeyStore store, string owner, List<string> patterns, CancellationToken ct)
    {
        GeneratedApiKey g = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = g.KeyId,
            OwnerSubject = owner,
            Name = "ci-push",
            SecretHash = g.SecretHash,
            Patterns = patterns,
            Permissions = [ApiKeyPermission.Push],
            CreatedAt = created,
            ExpiresAt = expires,
            PurgeAt = expires.AddDays(180)
        }, ct));
        return g;
    }

    [TestMethod]
    public async Task Upload_ExistingOwnedPlugin_EntersQuarantineAndIsQueryableViaStatus()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin
            {
                Id = "acme.one",
                OwnerSubject = PublishApiHost.Owner,
                DisplayName = "Acme One",
                DescriptionMarkdown = "original desc",
                Tags = ["original"]
            }, cancellationToken: Ct);

        GeneratedApiKey key = await SeedKeyAsync(new ApiKeyStore(fixture.Db), PublishApiHost.Owner, ["acme.*"], Ct);
        byte[] vpx = PublishUploadTests.BuildMinimalVpx(_work, "acme.one", "1.2.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));

        // 即使表单夹带 description 与 tags,也不改插件页
        using (MultipartFormDataContent form = PublishUploadTests.MakeUploadForm(
            vpx, "acme.one-1.2.0.vpx", releaseNotes: "bug fixes", description: "hacked", tags: "evil"))
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(key.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: form))
        {
            JsonElement accepted = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Accepted, Ct);
            Assert.AreEqual("acme.one", accepted.GetProperty("pluginId").GetString());
            Assert.AreEqual("1.2.0", accepted.GetProperty("version").GetString());
            Assert.AreEqual("Quarantined", accepted.GetProperty("status").GetString());
        }

        PluginVersion? stored = await fixture.Db.Versions.Find(v => v.PluginId == "acme.one" && v.Version == "1.2.0").FirstOrDefaultAsync(Ct);
        Assert.IsNotNull(stored);
        Assert.AreEqual(PluginVersionStatus.Quarantined, stored.Status);
        Assert.AreEqual(ScanVerdict.Pending, stored.Scan?.Verdict);
        Assert.AreEqual(PublishApiHost.Owner, stored.UploadedBySubject);
        Assert.AreEqual($"apikey:{key.KeyId}", stored.PublishedVia);
        Assert.AreEqual("bug fixes", stored.ReleaseNotesMarkdown);

        string expectedKey = PackageStorage.BuildObjectKey("acme.one", "1.2.0");
        Assert.AreEqual($"vpx-quarantine/{expectedKey}", host.S3.Keys, "包只能落隔离桶,绝不进正式桶");

        using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(2));
        ObjectId? queuedId = null;
        await foreach (ObjectId item in host.Queue.ReadAllAsync(readCts.Token))
        {
            queuedId = item;
            break;
        }
        Assert.AreEqual(stored.Id, queuedId, "版本 id 必须入扫描队列");

        Plugin pluginAfter = await fixture.Db.Plugins.Find(p => p.Id == "acme.one").FirstAsync(Ct);
        Assert.AreEqual("original desc", pluginAfter.DescriptionMarkdown);
        CollectionAssert.AreEqual((string[])["original"], pluginAfter.Tags);

        // M5 与 M6 衔接:用同一把密钥查单版本状态 -> pending
        using HttpResponseMessage statusResp = await host.SendWithKeyAsync(key.Key, HttpMethod.Get, "/api/publish/plugins/acme.one/versions/1.2.0", Ct);
        JsonElement status = await PublishApiHost.ReadJsonAsync(statusResp, HttpStatusCode.OK, Ct);
        Assert.AreEqual("pending", status.GetProperty("state").GetString());
        Assert.IsFalse(status.GetProperty("final").GetBoolean());
        Assert.AreEqual($"apikey:{key.KeyId}", status.GetProperty("publishedVia").GetString());
    }

    [TestMethod]
    public async Task MissingPluginAndForeignPlugin_ReturnIdentical404_NeverClaimAndNeverWriteStorage()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin
            {
                Id = "other.x",
                OwnerSubject = PublishApiHost.Stranger,
                DisplayName = "Other",
                DescriptionMarkdown = "stranger desc"
            }, cancellationToken: Ct);

        GeneratedApiKey starKey = await SeedKeyAsync(new ApiKeyStore(fixture.Db), PublishApiHost.Owner, ["*"], Ct);
        byte[] missingVpx = PublishUploadTests.BuildMinimalVpx(_work, "acme.unclaimed", "1.0.0");
        byte[] foreignVpx = PublishUploadTests.BuildMinimalVpx(_work, "other.x", "2.0.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));

        string missingBody;
        using (MultipartFormDataContent form = PublishUploadTests.MakeUploadForm(missingVpx, "acme.unclaimed-1.0.0.vpx"))
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(starKey.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: form))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, resp.StatusCode);
            missingBody = await resp.Content.ReadAsStringAsync(Ct);
        }

        string foreignBody;
        using (MultipartFormDataContent form = PublishUploadTests.MakeUploadForm(foreignVpx, "other.x-2.0.0.vpx"))
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(starKey.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: form))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, resp.StatusCode);
            foreignBody = await resp.Content.ReadAsStringAsync(Ct);
        }

        Assert.AreEqual(missingBody, foreignBody, "不存在与归属他人必须返回逐字节相同的 404");
        Assert.AreEqual("plugin_not_found", JsonElement.Parse(missingBody).GetProperty("code").GetString());
        Assert.IsNull(await fixture.Db.Plugins.Find(p => p.Id == "acme.unclaimed").FirstOrDefaultAsync(Ct), "绝不能认领新插件 id");
        Assert.AreEqual(0, await fixture.Db.Versions.CountDocumentsAsync(_ => true, cancellationToken: Ct));
        Assert.AreEqual("", host.S3.Keys);

        Plugin otherAfter = await fixture.Db.Plugins.Find(p => p.Id == "other.x").FirstAsync(Ct);
        Assert.AreEqual("stranger desc", otherAfter.DescriptionMarkdown);
    }

    [TestMethod]
    public async Task PublishedVersionDuplicate_Returns409AndLeavesExistingIntact()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One", LatestVersion = "1.0.0" },
            cancellationToken: Ct);
        string objectKey = PackageStorage.BuildObjectKey("acme.one", "1.0.0");
        await fixture.Db.Versions.InsertOneAsync(new PluginVersion
        {
            Id = ObjectId.GenerateNewId(),
            PluginId = "acme.one",
            Version = "1.0.0",
            Status = PluginVersionStatus.Published,
            PayloadSha256 = new string('a', 64),
            FileSha256 = new string('b', 64),
            ObjectKey = objectKey,
            UploadedBySubject = PublishApiHost.Owner
        }, cancellationToken: Ct);

        GeneratedApiKey key = await SeedKeyAsync(new ApiKeyStore(fixture.Db), PublishApiHost.Owner, ["acme.*"], Ct);
        byte[] vpx = PublishUploadTests.BuildMinimalVpx(_work, "acme.one", "1.0.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));
        await host.Storage.PutQuarantineAsync(objectKey, new MemoryStream([1, 2, 3]), Ct);
        await host.Storage.PromoteAsync(new PluginVersion
        {
            PluginId = "acme.one",
            Version = "1.0.0",
            PayloadSha256 = "",
            FileSha256 = "",
            ObjectKey = objectKey,
            UploadedBySubject = PublishApiHost.Owner
        }, Ct);

        using MultipartFormDataContent form = PublishUploadTests.MakeUploadForm(vpx);
        using HttpResponseMessage resp = await host.SendWithKeyAsync(key.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: form);
        await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Conflict, Ct);

        Assert.AreEqual($"vpx-public/{objectKey}", host.S3.Keys);
        PluginVersion versionAfter = await fixture.Db.Versions.Find(v => v.PluginId == "acme.one" && v.Version == "1.0.0").FirstAsync(Ct);
        Assert.AreEqual(PluginVersionStatus.Published, versionAfter.Status);
        Assert.AreEqual(new string('b', 64), versionAfter.FileSha256);
    }

    [TestMethod]
    public async Task PushesPerHourLimit_RejectsSecondUploadWith429()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One" },
            cancellationToken: Ct);

        GeneratedApiKey key = await SeedKeyAsync(new ApiKeyStore(fixture.Db), PublishApiHost.Owner, ["acme.*"], Ct);
        byte[] v1 = PublishUploadTests.BuildMinimalVpx(_work, "acme.one", "1.0.0");
        byte[] v2 = PublishUploadTests.BuildMinimalVpx(_work, "acme.one", "1.0.1");

        ApiKeyOptions options = new() { Enabled = true, PushesPerHour = 1 };
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, options: options, time: new SalesClock(BaseNow));

        using (MultipartFormDataContent f1 = PublishUploadTests.MakeUploadForm(v1, "acme.one-1.0.0.vpx"))
        using (HttpResponseMessage r1 = await host.SendWithKeyAsync(key.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: f1))
        {
            Assert.AreEqual(HttpStatusCode.Accepted, r1.StatusCode);
        }

        using MultipartFormDataContent f2 = PublishUploadTests.MakeUploadForm(v2, "acme.one-1.0.1.vpx");
        using HttpResponseMessage r2 = await host.SendWithKeyAsync(key.Key, HttpMethod.Post, "/api/publish/uploads", Ct, content: f2);
        JsonElement json = await PublishApiHost.ReadJsonAsync(r2, HttpStatusCode.TooManyRequests, Ct);
        Assert.AreEqual("rate_limited", json.GetProperty("code").GetString());
        Assert.IsTrue(r2.Headers.Contains("Retry-After"));
    }
}
