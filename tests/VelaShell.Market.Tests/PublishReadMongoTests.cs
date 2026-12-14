using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// <c>/api/publish/*</c> 只读端点的真 Mongo 集成测试。没设 <c>MARKET_TEST_MONGO</c> 时跳过(Inconclusive)。
/// </summary>
[TestClass]
public class PublishReadMongoTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static async Task<string> SeedKeyAsync(IApiKeyStore store, string owner, List<string> patterns, CancellationToken ct)
    {
        GeneratedApiKey g = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = g.KeyId,
            OwnerSubject = owner,
            Name = "reader",
            SecretHash = g.SecretHash,
            Patterns = patterns,
            Permissions = [ApiKeyPermission.Read],
            CreatedAt = created,
            ExpiresAt = expires,
            PurgeAt = expires.AddDays(180)
        }, ct));
        return g.Key;
    }

    [TestMethod]
    public async Task ListPlugins_FiltersByOwnerAndPatterns()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        DateTime t1 = BaseNow.UtcDateTime.AddHours(-2);
        DateTime t2 = BaseNow.UtcDateTime.AddHours(-1);
        await fixture.Db.Plugins.InsertManyAsync(
        [
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One", LatestVersion = "1.0.0", UpdatedAt = t1 },
            new Plugin { Id = "acme.two", OwnerSubject = PublishApiHost.Owner, DisplayName = "Two", LatestVersion = "2.0.0", IsUnlisted = true, UpdatedAt = t2 },
            new Plugin { Id = "other.x", OwnerSubject = PublishApiHost.Stranger, DisplayName = "Other", LatestVersion = "1.0.0", UpdatedAt = t2.AddMinutes(5) }
        ], cancellationToken: Ct);

        ApiKeyStore store = new(fixture.Db);
        string prefixKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["acme.*"], Ct);
        string exactKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["acme.one"], Ct);
        string starKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["*"], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));

        // acme.* -> 两条,按 updatedAt 倒序
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(prefixKey, HttpMethod.Get, "/api/publish/plugins", Ct))
        {
            JsonElement arr = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.OK, Ct);
            Assert.AreEqual(2, arr.GetArrayLength());
            SalesJson.AssertFields(arr[0], "id", "displayName", "latestVersion", "isUnlisted", "updatedAt");
            Assert.AreEqual("acme.two", arr[0].GetProperty("id").GetString());
            Assert.AreEqual("acme.one", arr[1].GetProperty("id").GetString());
        }

        // acme.one -> 仅一条
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(exactKey, HttpMethod.Get, "/api/publish/plugins", Ct))
        {
            JsonElement arr = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.OK, Ct);
            Assert.AreEqual(1, arr.GetArrayLength());
            Assert.AreEqual("acme.one", arr[0].GetProperty("id").GetString());
        }

        // * -> 仍不包含别人的 other.x
        using (HttpResponseMessage resp = await host.SendWithKeyAsync(starKey, HttpMethod.Get, "/api/publish/plugins", Ct))
        {
            JsonElement arr = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.OK, Ct);
            string[] ids = [.. arr.EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];
            CollectionAssert.AreEquivalent((string[])["acme.one", "acme.two"], ids);
        }
    }

    [TestMethod]
    public async Task VersionsAndSingleVersion_ReturnExactContractFieldsAndFindings()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin { Id = "acme.one", OwnerSubject = PublishApiHost.Owner, DisplayName = "One", LatestVersion = "1.0.0" },
            cancellationToken: Ct);
        DateTime t1 = BaseNow.UtcDateTime.AddHours(-2);
        DateTime t2 = BaseNow.UtcDateTime.AddHours(-1);
        await fixture.Db.Versions.InsertManyAsync(
        [
            new PluginVersion
            {
                Id = ObjectId.GenerateNewId(),
                PluginId = "acme.one",
                Version = "1.0.0",
                Status = PluginVersionStatus.Published,
                PayloadSha256 = new string('a', 64),
                FileSha256 = new string('b', 64),
                PackageSize = 1024,
                ObjectKey = "acme.one/1.0.0/acme.one-1.0.0.vpx",
                UploadedBySubject = PublishApiHost.Owner,
                UploadedAt = t1,
                PublishedAt = t1.AddMinutes(1),
                Scan = new() { Verdict = ScanVerdict.Passed, StartedAt = t1, CompletedAt = t1.AddMinutes(1) }
            },
            new PluginVersion
            {
                Id = ObjectId.GenerateNewId(),
                PluginId = "acme.one",
                Version = "1.1.0",
                Status = PluginVersionStatus.Quarantined,
                PayloadSha256 = new string('c', 64),
                FileSha256 = new string('d', 64),
                PackageSize = 2048,
                ObjectKey = "acme.one/1.1.0/acme.one-1.1.0.vpx",
                UploadedBySubject = PublishApiHost.Owner,
                PublishedVia = "apikey:0123456789ab",
                UploadedAt = t2,
                Scan = new()
                {
                    Verdict = ScanVerdict.NeedsReview,
                    StartedAt = t2,
                    CompletedAt = t2.AddSeconds(10),
                    Engines = new() { ["static"] = "1.0" },
                    Findings = [new("CONTENT_SCRIPT", ScanSeverity.Warning, "包含脚本", "setup.ps1")]
                }
            }
        ], cancellationToken: Ct);

        ApiKeyStore store = new(fixture.Db);
        string key = await SeedKeyAsync(store, PublishApiHost.Owner, ["acme.*"], Ct);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));

        using (HttpResponseMessage listResp = await host.SendWithKeyAsync(key, HttpMethod.Get, "/api/publish/plugins/acme.one/versions", Ct))
        {
            JsonElement arr = await PublishApiHost.ReadJsonAsync(listResp, HttpStatusCode.OK, Ct);
            Assert.AreEqual(2, arr.GetArrayLength());
            SalesJson.AssertFields(arr[0], "version", "status", "state", "final", "uploadedAt", "publishedAt", "packageSize", "publishedVia");
            Assert.AreEqual("1.1.0", arr[0].GetProperty("version").GetString());
            Assert.AreEqual("needs_review", arr[0].GetProperty("state").GetString());
            Assert.IsFalse(arr[0].GetProperty("final").GetBoolean());
            Assert.AreEqual("1.0.0", arr[1].GetProperty("version").GetString());
            Assert.AreEqual("published", arr[1].GetProperty("state").GetString());
            Assert.IsTrue(arr[1].GetProperty("final").GetBoolean());
        }

        using (HttpResponseMessage detailResp = await host.SendWithKeyAsync(key, HttpMethod.Get, "/api/publish/plugins/acme.one/versions/1.1.0", Ct))
        {
            JsonElement detail = await PublishApiHost.ReadJsonAsync(detailResp, HttpStatusCode.OK, Ct);
            SalesJson.AssertFields(detail,
                "pluginId", "version", "status", "state", "final", "uploadedAt", "publishedAt",
                "packageSize", "fileSha256", "payloadSha256", "signature", "publishedVia", "scan");
            JsonElement scan = detail.GetProperty("scan");
            SalesJson.AssertFields(scan, "verdict", "startedAt", "completedAt", "engines", "findings");
            JsonElement finding = scan.GetProperty("findings")[0];
            SalesJson.AssertFields(finding, "code", "severity", "message", "path");
            Assert.AreEqual("CONTENT_SCRIPT", finding.GetProperty("code").GetString());
            Assert.AreEqual("setup.ps1", finding.GetProperty("path").GetString());
        }

        using HttpResponseMessage missingVer = await host.SendWithKeyAsync(key, HttpMethod.Get, "/api/publish/plugins/acme.one/versions/9.9.9", Ct);
        JsonElement notFound = await PublishApiHost.ReadJsonAsync(missingVer, HttpStatusCode.NotFound, Ct);
        Assert.AreEqual("version_not_found", notFound.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task OtherOwnersPluginAndMissingPlugin_ReturnByteIdentical404()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await fixture.Db.Plugins.InsertOneAsync(
            new Plugin { Id = "other.x", OwnerSubject = PublishApiHost.Stranger, DisplayName = "Other" },
            cancellationToken: Ct);

        ApiKeyStore store = new(fixture.Db);
        string starKey = await SeedKeyAsync(store, PublishApiHost.Owner, ["*"], Ct);
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, db: fixture.Db, time: new SalesClock(BaseNow));

        using HttpResponseMessage foreignResp = await host.SendWithKeyAsync(starKey, HttpMethod.Get, "/api/publish/plugins/other.x/versions", Ct);
        string foreignBody = await foreignResp.Content.ReadAsStringAsync(Ct);
        using HttpResponseMessage missingResp = await host.SendWithKeyAsync(starKey, HttpMethod.Get, "/api/publish/plugins/nobody.y/versions", Ct);
        string missingBody = await missingResp.Content.ReadAsStringAsync(Ct);

        Assert.AreEqual(HttpStatusCode.NotFound, foreignResp.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, missingResp.StatusCode);
        Assert.AreEqual(missingBody, foreignBody, "他人插件与不存在插件必须返回逐字节相同的 404 应答体");
        Assert.AreEqual("plugin_not_found", JsonElement.Parse(foreignBody).GetProperty("code").GetString());
    }
}
