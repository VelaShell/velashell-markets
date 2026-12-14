using System.Net;
using System.Text.Json;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;
using VelaShell.PluginSdk.Packaging;

namespace VelaShell.Market.Tests;

/// <summary><c>POST /api/publish/uploads</c> 在查库之前的离线安全边界测试。</summary>
[TestClass]
public class PublishUploadTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
    private string _work = null!;

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestInitialize]
    public void Setup()
    {
        _work = Path.Combine(Path.GetTempPath(), "market-upload-tests", Guid.NewGuid().ToString("N"));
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

    internal static byte[] BuildMinimalVpx(string workDir, string id = "acme.one", string version = "1.0.0")
    {
        string stage = Path.Combine(workDir, "stage-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, "plugin.json"), $$"""
            { "id": "{{id}}", "version": "{{version}}", "displayName": "Acme Plugin", "entry": "Acme.dll" }
            """);
        File.WriteAllBytes(Path.Combine(stage, "Acme.dll"), [.. Enumerable.Range(0, 256).Select(i => (byte)i)]);
        string package = Path.Combine(workDir, $"{id}-{version}-{Guid.NewGuid():N}.vpx");
        VpxContainer.Pack(stage, package);
        return File.ReadAllBytes(package);
    }

    internal static MultipartFormDataContent MakeUploadForm(byte[] fileBytes, string fileName = "acme.one-1.0.0.vpx",
        string? releaseNotes = null, string? description = null, string? tags = null)
    {
        MultipartFormDataContent form = new();
        form.Add(new ByteArrayContent(fileBytes), "file", fileName);
        if (releaseNotes is not null)
        {
            form.Add(new StringContent(releaseNotes), "releaseNotes");
        }
        if (description is not null)
        {
            form.Add(new StringContent(description), "description");
        }
        if (tags is not null)
        {
            form.Add(new StringContent(tags), "tags");
        }
        return form;
    }

    private static async Task<string> SeedKeyAsync(InMemoryApiKeyStore store, List<string> patterns, List<string> permissions, CancellationToken ct)
    {
        GeneratedApiKey g = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);
        Assert.IsTrue(await store.TryInsertAsync(new()
        {
            Id = g.KeyId,
            OwnerSubject = PublishApiHost.Owner,
            Name = "ci-uploader",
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
    public async Task ReadOnlyKey_IsRejectedWith403MissingPermission_AndBucketsRemainEmpty()
    {
        InMemoryApiKeyStore store = new();
        string readKey = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Read], Ct);
        byte[] vpx = BuildMinimalVpx(_work, "acme.one", "1.0.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));
        using MultipartFormDataContent form = MakeUploadForm(vpx);
        using HttpResponseMessage resp = await host.SendWithKeyAsync(readKey, HttpMethod.Post, "/api/publish/uploads", Ct, content: form);
        JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Forbidden, Ct);

        Assert.AreEqual("missing_permission", json.GetProperty("code").GetString());
        Assert.AreEqual("", host.S3.Keys, "任何拒绝路径都不许写入隔离桶或正式桶");
    }

    [TestMethod]
    public async Task OutOfScopePackage_IsRejectedWith403OutOfScope_AndBucketsRemainEmpty()
    {
        InMemoryApiKeyStore store = new();
        string scopedKey = await SeedKeyAsync(store, ["acme.one"], [ApiKeyPermission.Push], Ct);
        byte[] vpx = BuildMinimalVpx(_work, "acme.two", "1.0.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));
        using MultipartFormDataContent form = MakeUploadForm(vpx, "acme.two-1.0.0.vpx");
        using HttpResponseMessage resp = await host.SendWithKeyAsync(scopedKey, HttpMethod.Post, "/api/publish/uploads", Ct, content: form);
        JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.Forbidden, Ct);

        Assert.AreEqual("out_of_scope", json.GetProperty("code").GetString());
        Assert.AreEqual("", host.S3.Keys);
    }

    [TestMethod]
    public async Task NonVpxFile_IsRejectedWith400_AndBucketsRemainEmpty()
    {
        InMemoryApiKeyStore store = new();
        string pushKey = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Push], Ct);

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));
        using MultipartFormDataContent form = MakeUploadForm("not a vpx file"u8.ToArray(), "bad.vpx");
        using HttpResponseMessage resp = await host.SendWithKeyAsync(pushKey, HttpMethod.Post, "/api/publish/uploads", Ct, content: form);
        JsonElement json = await PublishApiHost.ReadJsonAsync(resp, HttpStatusCode.BadRequest, Ct);

        Assert.IsFalse(string.IsNullOrWhiteSpace(json.GetProperty("error").GetString()));
        Assert.AreEqual("", host.S3.Keys);
    }

    [TestMethod]
    public async Task UserSession_CannotCallKeyUploadEndpoint_AndBucketsRemainEmpty()
    {
        InMemoryApiKeyStore store = new();
        byte[] vpx = BuildMinimalVpx(_work, "acme.one", "1.0.0");

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, time: new SalesClock(BaseNow));
        using MultipartFormDataContent form = MakeUploadForm(vpx);
        using HttpResponseMessage resp = await host.SendAsUserAsync(PublishApiHost.Owner, HttpMethod.Post, "/api/publish/uploads", Ct, content: form);

        Assert.AreEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.AreEqual("", host.S3.Keys);
    }

    [TestMethod]
    public async Task PushRateLimit_RejectsExceedingPushesPerHour()
    {
        InMemoryApiKeyStore store = new();
        string pushKey = await SeedKeyAsync(store, ["*"], [ApiKeyPermission.Push], Ct);
        ApiKeyOptions options = new() { Enabled = true, PushesPerHour = 1 };

        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, options: options, time: new SalesClock(BaseNow));

        using (MultipartFormDataContent form1 = MakeUploadForm("not a vpx"u8.ToArray(), "bad.vpx"))
        using (HttpResponseMessage r1 = await host.SendWithKeyAsync(pushKey, HttpMethod.Post, "/api/publish/uploads", Ct, content: form1))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, r1.StatusCode);
        }

        using MultipartFormDataContent form2 = MakeUploadForm("not a vpx"u8.ToArray(), "bad.vpx");
        using HttpResponseMessage r2 = await host.SendWithKeyAsync(pushKey, HttpMethod.Post, "/api/publish/uploads", Ct, content: form2);
        JsonElement json = await PublishApiHost.ReadJsonAsync(r2, HttpStatusCode.TooManyRequests, Ct);
        Assert.AreEqual("rate_limited", json.GetProperty("code").GetString());
        Assert.IsTrue(r2.Headers.Contains("Retry-After"));
    }
}
