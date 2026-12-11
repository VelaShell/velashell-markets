using System.Net;
using System.Reflection;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using VelaShell.Market.Api.Endpoints;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;
using VelaShell.Market.Infrastructure.Storage;

namespace VelaShell.Market.Tests;

/// <summary>图标在对象存储里的去处:没放行之前只在隔离桶,放行与撤回都与包同进同退。</summary>
[TestClass]
public class PackageIconStorageTests
{
    private const string Sha = "0000000000000000000000000000000000000000000000000000000000000abc";
    private const string PackageKey = "acme.demo/1.0.0/acme.demo-1.0.0.vpx";
    private const string IconKey = $"acme.demo/1.0.0/icon-{Sha}.png";

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static PluginVersion Version(string? icon = Sha, string version = "1.0.0") => new()
    {
        PluginId = "acme.demo",
        Version = version,
        ApiLevel = 3,
        MinHostVersion = "1.2.0",
        PayloadSha256 = "",
        FileSha256 = "",
        ObjectKey = PackageStorage.BuildObjectKey("acme.demo", version),
        UploadedBySubject = "sub-owner",
        IconSha256 = icon
    };

    [TestMethod]
    public void KeysOf_CoversEveryObjectOfAVersion()
    {
        CollectionAssert.AreEqual((string[])[PackageKey, IconKey], PackageStorage.KeysOf(Version()).ToArray());
        CollectionAssert.AreEqual((string[])[PackageKey], PackageStorage.KeysOf(Version(icon: null)).ToArray());
    }

    [TestMethod]
    public async Task Icon_StaysInQuarantineUntilPromoted()
    {
        MemoryS3 s3 = MemoryS3.Create(out PackageStorage storage);
        await storage.PutQuarantineAsync(IconKey, new MemoryStream([1, 2, 3]), Ct);

        Assert.AreEqual("vpx-quarantine/" + IconKey, s3.Keys);
        Assert.AreEqual("application/octet-stream", s3.ContentType("vpx-quarantine", IconKey));
        Assert.IsNull(await storage.OpenPublicIconAsync("acme.demo", "1.0.0", Sha, Ct), "没放行的图标不该取得到");
    }

    [TestMethod]
    public async Task Promote_MovesPackageAndIconTogether()
    {
        MemoryS3 s3 = MemoryS3.Create(out PackageStorage storage);
        await storage.PutQuarantineAsync(PackageKey, new MemoryStream([9]), Ct);
        await storage.PutQuarantineAsync(IconKey, new MemoryStream([1, 2, 3]), Ct);

        await storage.PromoteAsync(Version(), Ct);

        Assert.AreEqual($"vpx-public/{PackageKey} vpx-public/{IconKey}", s3.Keys);
        Assert.AreEqual("image/png", s3.ContentType("vpx-public", IconKey));
        Assert.AreEqual("application/octet-stream", s3.ContentType("vpx-public", PackageKey));
        await using Stream? png = await storage.OpenPublicIconAsync("acme.demo", "1.0.0", Sha, Ct);
        Assert.IsNotNull(png);
    }

    [TestMethod]
    public async Task Promote_WithoutIcon_MovesOnlyThePackage()
    {
        MemoryS3 s3 = MemoryS3.Create(out PackageStorage storage);
        await storage.PutQuarantineAsync(PackageKey, new MemoryStream([9]), Ct);

        await storage.PromoteAsync(Version(icon: null), Ct);

        Assert.AreEqual("vpx-public/" + PackageKey, s3.Keys);
    }

    /// <summary>搬包那一步失败了,隔离桶里必须两样都还在 —— 否则再放行一次就会少东西。</summary>
    [TestMethod]
    public async Task Promote_FailingOnThePackage_CanBeRetried()
    {
        MemoryS3 s3 = MemoryS3.Create(out PackageStorage storage);
        await storage.PutQuarantineAsync(PackageKey, new MemoryStream([9]), Ct);
        await storage.PutQuarantineAsync(IconKey, new MemoryStream([1]), Ct);
        s3.FailCopyOf = PackageKey;
        await Assert.ThrowsExactlyAsync<AmazonS3Exception>(() => storage.PromoteAsync(Version(), Ct));

        s3.FailCopyOf = null;
        await storage.PromoteAsync(Version(), Ct);

        Assert.AreEqual($"vpx-public/{PackageKey} vpx-public/{IconKey}", s3.Keys);
    }

    /// <summary>条目上的图标只跟最新版本走:新版本没带就清掉,一个版本都不剩也清掉。</summary>
    [TestMethod]
    public void PluginIcon_FollowsTheLatestVersion()
    {
        Assert.AreEqual($"latestversion=1.0.0 latestapilevel=3 latestminhostversion=1.2.0 iconsha256={Sha}", Render(PluginLatest.Follow(Version())));
        Assert.EndsWith(" iconsha256=BsonNull", Render(PluginLatest.Follow(Version(icon: null))));
        Assert.AreEqual("latestversion=BsonNull latestapilevel=BsonNull latestminhostversion=BsonNull iconsha256=BsonNull", Render(PluginLatest.Follow(null)));
    }

    [TestMethod]
    public void IconUrl_CarriesTheContentHash()
    {
        Plugin plugin = new() { Id = "acme.demo", OwnerSubject = "sub-owner", DisplayName = "Demo" };
        Assert.IsNull(PluginEndpoints.IconUrl(plugin));

        plugin.IconSha256 = Sha;
        Assert.AreEqual($"/api/plugins/acme.demo/icons/{Sha}.png", PluginEndpoints.IconUrl(plugin));
    }

    /// <summary>字段名一律转小写:首字母大小写由连库时注册的约定决定,这里不连库。</summary>
    private static string Render(UpdateDefinition<Plugin> update) =>
        string.Join(' ', update.Render(new(BsonSerializer.LookupSerializer<Plugin>(), BsonSerializer.SerializerRegistry))
                               .AsBsonDocument["$set"].AsBsonDocument
                               .Select(e => $"{e.Name.ToLowerInvariant()}={e.Value}"));
}

/// <summary>内存里的 S3:只认 <see cref="PackageStorage" /> 会调的那几个方法,别的一律抛。</summary>
public class MemoryS3 : DispatchProxy
{
    private readonly SortedDictionary<string, (byte[] Content, string ContentType)> _objects = new(StringComparer.Ordinal);

    /// <summary>复制这个键时失败。</summary>
    public string? FailCopyOf { get; set; }

    /// <summary>现有的全部对象:<c>桶/键</c>,按字母序。</summary>
    public string Keys => string.Join(' ', _objects.Keys);

    /// <summary>对象的类型。</summary>
    public string ContentType(string bucket, string key) => _objects[$"{bucket}/{key}"].ContentType;

    /// <summary>建一个,连同用它的 <see cref="PackageStorage" />。</summary>
    public static MemoryS3 Create(out PackageStorage storage)
    {
        IAmazonS3 s3 = DispatchProxy.Create<IAmazonS3, MemoryS3>();
        storage = new(s3, s3, Options.Create(new ObjectStorageOptions()), NullLogger<PackageStorage>.Instance);
        return (MemoryS3)(object)s3;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name, args?[0], args?[1])
        {
            case (nameof(IAmazonS3.PutObjectAsync), PutObjectRequest put, _):
                using (MemoryStream content = new())
                {
                    put.InputStream.CopyTo(content);
                    _objects[$"{put.BucketName}/{put.Key}"] = (content.ToArray(), put.ContentType);
                }
                return Task.FromResult(new PutObjectResponse());
            case (nameof(IAmazonS3.CopyObjectAsync), CopyObjectRequest copy, _):
                if (copy.SourceKey == FailCopyOf || !_objects.TryGetValue($"{copy.SourceBucket}/{copy.SourceKey}", out var source))
                {
                    return Task.FromException<CopyObjectResponse>(new AmazonS3Exception("copy failed"));
                }
                string type = copy.MetadataDirective == S3MetadataDirective.REPLACE ? copy.ContentType : source.ContentType;
                _objects[$"{copy.DestinationBucket}/{copy.DestinationKey}"] = (source.Content, type);
                return Task.FromResult(new CopyObjectResponse());
            case (nameof(IAmazonS3.DeleteObjectAsync), string bucket, string key):
                _objects.Remove($"{bucket}/{key}");
                return Task.FromResult(new DeleteObjectResponse());
            case (nameof(IAmazonS3.GetObjectAsync), string bucket, string key):
                return _objects.TryGetValue($"{bucket}/{key}", out var found)
                           ? Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(found.Content) })
                           : Task.FromException<GetObjectResponse>(new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
            default:
                throw new NotSupportedException(targetMethod?.ToString());
        }
    }
}
