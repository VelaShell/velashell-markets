using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Api.Services;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Scanning;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Tests;

/// <summary>
/// 图标从放行到对外可见的整条路,跑在真 Mongo 上(对象存储用内存里的)。
/// 需要 <c>MARKET_TEST_MONGO</c>,见 <see cref="SalesMongoFixture" />。
/// </summary>
[TestClass]
public class PluginIconMongoTests
{
    private const string PluginId = "acme.demo";
    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000abc";

    private static readonly byte[] Png = [1, 2, 3];

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task Icon_IsPublicOnlyAfterItsVersionIsPublished()
    {
        await using SalesMongoFixture mongo = SalesMongoFixture.Open();
        MemoryS3.Create(out PackageStorage storage);
        await using WebApplication app = await StartAsync(mongo.Db, storage);
        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
        await mongo.Db.Plugins.InsertOneAsync(
            new() { Id = PluginId, OwnerSubject = "sub-owner", DisplayName = "Demo" }, cancellationToken: Ct);
        PluginVersion first = await UploadAsync(mongo.Db, storage, "1.0.0", Sha);

        using (HttpResponseMessage pending = await client.GetAsync($"/api/plugins/{PluginId}/icons/{Sha}.png", Ct))
        {
            Assert.AreEqual(HttpStatusCode.NotFound, pending.StatusCode, "还在隔离区的图标,知道哈希也不该取得到");
        }

        await PublishAsync(mongo.Db, storage, first);

        string url = $"/api/plugins/{PluginId}/icons/{Sha}.png";
        JsonElement list = JsonElement.Parse(await client.GetStringAsync("/api/plugins", Ct));
        Assert.AreEqual(url, list.GetProperty("items")[0].GetProperty("iconUrl").GetString());
        JsonElement detail = JsonElement.Parse(await client.GetStringAsync($"/api/plugins/{PluginId}", Ct));
        Assert.AreEqual(url, detail.GetProperty("iconUrl").GetString());
        using (HttpResponseMessage icon = await client.GetAsync(url, Ct))
        {
            Assert.AreEqual(HttpStatusCode.OK, icon.StatusCode);
            Assert.AreEqual("image/png", icon.Content.Headers.ContentType?.ToString());
            Assert.AreEqual("nosniff", icon.Headers.GetValues("X-Content-Type-Options").Single());
            CollectionAssert.AreEqual(Png, await icon.Content.ReadAsByteArrayAsync(Ct));
        }

        // 新版本没带图标:条目上的图标跟着清掉。
        await PublishAsync(mongo.Db, storage, await UploadAsync(mongo.Db, storage, "1.1.0", icon: null));

        detail = JsonElement.Parse(await client.GetStringAsync($"/api/plugins/{PluginId}", Ct));
        Assert.AreEqual(JsonValueKind.Null, detail.GetProperty("iconUrl").ValueKind);
    }

    /// <summary>一个过完检测、等着放行的版本。</summary>
    private async Task<PluginVersion> UploadAsync(MarketDbContext db, PackageStorage storage, string version, string? icon)
    {
        PluginVersion uploaded = new()
        {
            Id = ObjectId.GenerateNewId(),
            PluginId = PluginId,
            Version = version,
            PayloadSha256 = "",
            FileSha256 = "",
            ObjectKey = PackageStorage.BuildObjectKey(PluginId, version),
            UploadedBySubject = "sub-owner",
            IconSha256 = icon
        };
        foreach (string key in PackageStorage.KeysOf(uploaded))
        {
            await storage.PutQuarantineAsync(key, new MemoryStream(Png), Ct);
        }
        await db.Versions.InsertOneAsync(uploaded, cancellationToken: Ct);
        return uploaded;
    }

    private Task PublishAsync(MarketDbContext db, PackageStorage storage, PluginVersion version) =>
        PackageReviewWorker.PublishAsync(db, storage, version, new([], null, null, 0, 0), new(), Ct);

    private async Task<WebApplication> StartAsync(MarketDbContext db, PackageStorage storage)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(storage);
        builder.Services.AddSingleton<MarkdownRenderer>();
        WebApplication app = builder.Build();
        app.MapPluginEndpoints();
        await app.StartAsync(Ct);
        return app;
    }
}
