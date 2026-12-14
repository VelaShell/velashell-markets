namespace VelaShell.Market.Tests;

/// <summary>内存替身 <see cref="InMemoryApiKeyStore" /> 的离线契约测试。</summary>
[TestClass]
public class ApiKeyStoreTests
{
    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public Task InsertFindAndDuplicateRejection() =>
        ApiKeyStoreContract.InsertFindAndDuplicateRejectionAsync(new InMemoryApiKeyStore(), Ct);

    [TestMethod]
    public Task ListReturnsOwnerKeysNewestFirst() =>
        ApiKeyStoreContract.ListReturnsOwnerKeysNewestFirstAsync(new InMemoryApiKeyStore(), Ct);

    [TestMethod]
    public Task CountActiveExcludesRevokedAndExpired() =>
        ApiKeyStoreContract.CountActiveExcludesRevokedAndExpiredAsync(new InMemoryApiKeyStore(), Ct);

    [TestMethod]
    public Task RevokeIsAtomicAndPreservesFirstMetadata() =>
        ApiKeyStoreContract.RevokeIsAtomicAndPreservesFirstMetadataAsync(new InMemoryApiKeyStore(), Ct);

    [TestMethod]
    public async Task TouchUpdatesLastUsedFields_AndTracksCounters()
    {
        InMemoryApiKeyStore store = new();
        await ApiKeyStoreContract.TouchUpdatesLastUsedFieldsAsync(store, Ct);
        Assert.AreEqual(1, store.FindCalls);
        Assert.AreEqual(1, store.TouchCalls);

        store.ResetCounters();
        Assert.AreEqual(0, store.FindCalls);
        Assert.AreEqual(0, store.TouchCalls);
    }
}
