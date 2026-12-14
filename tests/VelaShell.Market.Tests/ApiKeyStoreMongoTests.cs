using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// <see cref="ApiKeyStore" /> 与 <see cref="ApiKeyIndexInitializer" /> 对真 Mongo 的集成测试。
/// 没配 <c>MARKET_TEST_MONGO</c> 时跳过(Inconclusive)。
/// </summary>
[TestClass]
public class ApiKeyStoreMongoTests
{
    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task InsertFindAndDuplicateRejection()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await ApiKeyStoreContract.InsertFindAndDuplicateRejectionAsync(new ApiKeyStore(fixture.Db), Ct);
    }

    [TestMethod]
    public async Task ListReturnsOwnerKeysNewestFirst()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await ApiKeyStoreContract.ListReturnsOwnerKeysNewestFirstAsync(new ApiKeyStore(fixture.Db), Ct);
    }

    [TestMethod]
    public async Task CountActiveExcludesRevokedAndExpired()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await ApiKeyStoreContract.CountActiveExcludesRevokedAndExpiredAsync(new ApiKeyStore(fixture.Db), Ct);
    }

    [TestMethod]
    public async Task RevokeIsAtomicAndPreservesFirstMetadata()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await ApiKeyStoreContract.RevokeIsAtomicAndPreservesFirstMetadataAsync(new ApiKeyStore(fixture.Db), Ct);
    }

    [TestMethod]
    public async Task TouchUpdatesLastUsedFields()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        await ApiKeyStoreContract.TouchUpdatesLastUsedFieldsAsync(new ApiKeyStore(fixture.Db), Ct);
    }

    [TestMethod]
    public async Task IndexInitializer_CreatesOwnerAndTtlPurgeIndexes()
    {
        await using SalesMongoFixture fixture = SalesMongoFixture.Open();
        ApiKeyIndexInitializer initializer = new(fixture.Db, NullLogger<ApiKeyIndexInitializer>.Instance);
        await initializer.StartAsync(Ct);

        using IAsyncCursor<BsonDocument> cursor = await fixture.Db.ApiKeys.Indexes.ListAsync(Ct);
        List<BsonDocument> indexes = await cursor.ToListAsync(Ct);

        BsonDocument? ownerCreated = indexes.FirstOrDefault(i => i["name"].AsString == "ix_owner_created");
        Assert.IsNotNull(ownerCreated, "缺少 ix_owner_created 索引");
        Assert.AreEqual(1, ownerCreated["key"]["ownerSubject"].ToInt32());
        Assert.AreEqual(-1, ownerCreated["key"]["createdAt"].ToInt32());

        BsonDocument? ttlPurge = indexes.FirstOrDefault(i => i["name"].AsString == "ttl_purge");
        Assert.IsNotNull(ttlPurge, "缺少 ttl_purge TTL 索引");
        Assert.AreEqual(1, ttlPurge["key"]["purgeAt"].ToInt32());
        Assert.AreEqual(0, ttlPurge["expireAfterSeconds"].ToInt64());
    }
}
