using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Tests;

/// <summary>
/// <see cref="IApiKeyStore" /> 的实现无关契约断言。内存替身与真 Mongo 实现共用这一组,
/// 保证两边对主键冲突、列表排序、有效计数边界与原子吊销的口径一致。
/// </summary>
internal static class ApiKeyStoreContract
{
    private static readonly DateTime BaseTime = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    public static ApiKey MakeKey(string id, string owner = "sub-owner", string name = "ci",
        DateTime? createdAt = null, DateTime? expiresAt = null, DateTime? revokedAt = null)
    {
        DateTime created = createdAt ?? BaseTime;
        DateTime expires = expiresAt ?? created.AddDays(90);
        return new()
        {
            Id = id,
            OwnerSubject = owner,
            Name = name,
            SecretHash = new string('a', 64),
            Patterns = ["acme.*"],
            Permissions = [ApiKeyPermission.Push],
            CreatedAt = created,
            ExpiresAt = expires,
            RevokedAt = revokedAt,
            PurgeAt = expires.AddDays(180)
        };
    }

    public static async Task InsertFindAndDuplicateRejectionAsync(IApiKeyStore store, CancellationToken ct)
    {
        Assert.IsNull(await store.FindAsync("000000000001", ct));

        ApiKey first = MakeKey("000000000001", name: "first");
        Assert.IsTrue(await store.TryInsertAsync(first, ct));

        ApiKey duplicate = MakeKey("000000000001", name: "duplicate");
        Assert.IsFalse(await store.TryInsertAsync(duplicate, ct), "主键冲突必须返回 false");

        ApiKey? loaded = await store.FindAsync("000000000001", ct);
        Assert.IsNotNull(loaded);
        Assert.AreEqual("first", loaded.Name, "冲突插入不得覆盖已有记录");
        Assert.AreEqual(DateTimeKind.Utc, loaded.CreatedAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, loaded.ExpiresAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, loaded.PurgeAt.Kind);
    }

    public static async Task ListReturnsOwnerKeysNewestFirstAsync(IApiKeyStore store, CancellationToken ct)
    {
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("100000000001", "sub-a", "oldest", createdAt: BaseTime), ct));
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("100000000002", "sub-a", "middle", createdAt: BaseTime.AddMinutes(1)), ct));
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("100000000003", "sub-a", "newest", createdAt: BaseTime.AddMinutes(2)), ct));
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("100000000004", "sub-b", "other", createdAt: BaseTime.AddMinutes(3)), ct));

        IReadOnlyList<ApiKey> allForA = await store.ListAsync("sub-a", 10, ct);
        CollectionAssert.AreEqual((string[])["100000000003", "100000000002", "100000000001"],
            allForA.Select(k => k.Id).ToArray());

        IReadOnlyList<ApiKey> limited = await store.ListAsync("sub-a", 2, ct);
        CollectionAssert.AreEqual((string[])["100000000003", "100000000002"],
            limited.Select(k => k.Id).ToArray());

        IReadOnlyList<ApiKey> allForB = await store.ListAsync("sub-b", 10, ct);
        CollectionAssert.AreEqual((string[])["100000000004"], allForB.Select(k => k.Id).ToArray());
    }

    public static async Task CountActiveExcludesRevokedAndExpiredAsync(IApiKeyStore store, CancellationToken ct)
    {
        DateTime now = BaseTime.AddDays(10);
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("200000000001", "sub-a", expiresAt: now.AddSeconds(1)), ct)); // 有效
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("200000000002", "sub-a", expiresAt: now), ct));              // 恰好到期 -> 无效
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("200000000003", "sub-a", expiresAt: now.AddDays(-1)), ct));  // 已过期 -> 无效
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("200000000004", "sub-a", expiresAt: now.AddDays(30), revokedAt: BaseTime.AddDays(1)), ct)); // 已吊销 -> 无效
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("200000000005", "sub-b", expiresAt: now.AddDays(30)), ct));  // 别人的 -> 不计

        Assert.AreEqual(1, await store.CountActiveAsync("sub-a", now, ct));
    }

    public static async Task RevokeIsAtomicAndPreservesFirstMetadataAsync(IApiKeyStore store, CancellationToken ct)
    {
        Assert.IsFalse(await store.RevokeAsync("missing00001", "sub-owner", null, BaseTime, ct));

        Assert.IsTrue(await store.TryInsertAsync(MakeKey("300000000001", "sub-owner"), ct));
        DateTime firstRevoke = BaseTime.AddHours(1);
        DateTime secondRevoke = BaseTime.AddHours(2);

        Assert.IsTrue(await store.RevokeAsync("300000000001", "sub-mod", "leaked", firstRevoke, ct));
        Assert.IsFalse(await store.RevokeAsync("300000000001", "sub-owner", "second", secondRevoke, ct));

        ApiKey? loaded = await store.FindAsync("300000000001", ct);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(firstRevoke, loaded.RevokedAt);
        Assert.AreEqual("sub-mod", loaded.RevokedBySubject);
        Assert.AreEqual("leaked", loaded.RevokeReason);
    }

    public static async Task TouchUpdatesLastUsedFieldsAsync(IApiKeyStore store, CancellationToken ct)
    {
        Assert.IsTrue(await store.TryInsertAsync(MakeKey("400000000001", "sub-owner"), ct));
        DateTime usedAt = BaseTime.AddMinutes(30);

        await store.TouchAsync("400000000001", usedAt, "203.0.113.5", "vela-plugin/1.0.0", ct);

        ApiKey? loaded = await store.FindAsync("400000000001", ct);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(usedAt, loaded.LastUsedAt);
        Assert.AreEqual("203.0.113.5", loaded.LastUsedAddress);
        Assert.AreEqual("vela-plugin/1.0.0", loaded.LastUsedAgent);
    }
}
