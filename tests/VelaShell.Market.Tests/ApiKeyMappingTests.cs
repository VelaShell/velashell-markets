using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>
/// <see cref="ApiKey" /> 在生产 BSON 约定下的序列化形状:
/// 主键必须是字符串(不能被 EasilyNET 约定转成 ObjectId),时间字段必须是 UTC,且文档中不含明文密钥。
/// </summary>
[TestClass]
public class ApiKeyMappingTests
{
    [TestMethod]
    public void ApiKey_SerializesStringIdUtcDatesAndNoPlaintextSecret()
    {
        GeneratedApiKey generated = ApiKeyFormat.Generate();
        string secretSegment = generated.Key.Substring(18, 64);
        DateTime created = new(2026, 6, 1, 8, 30, 0, DateTimeKind.Utc);
        DateTime expires = created.AddDays(90);
        DateTime revoked = created.AddDays(2);
        DateTime lastUsed = created.AddDays(1);
        DateTime purge = expires.AddDays(180);

        ApiKey entity = new()
        {
            Id = generated.KeyId,
            OwnerSubject = "sub-owner",
            Name = "ci-release",
            SecretHash = generated.SecretHash,
            Patterns = ["acme.*"],
            Permissions = [ApiKeyPermission.Push],
            CreatedAt = created,
            ExpiresAt = expires,
            RevokedAt = revoked,
            RevokedBySubject = "sub-owner",
            RevokeReason = null,
            LastUsedAt = lastUsed,
            LastUsedAddress = "198.51.100.10",
            LastUsedAgent = "vela-plugin/1.0.0",
            PurgeAt = purge
        };

        BsonDocument doc = entity.ToBsonDocument();
        Assert.AreEqual(BsonType.String, doc["_id"].BsonType, "_id 必须是字符串而不是 ObjectId");
        Assert.AreEqual(generated.KeyId, doc["_id"].AsString);
        Assert.IsTrue(doc.Contains("secretHash"), "字段名应当是 camelCase");
        Assert.AreEqual(generated.SecretHash, doc["secretHash"].AsString);

        foreach (BsonElement element in doc.Elements)
        {
            string valueText = element.Value.ToString() ?? "";
            Assert.AreNotEqual(generated.Key, valueText, $"字段 {element.Name} 不得存明文密钥");
            Assert.IsFalse(valueText.Contains(secretSegment, StringComparison.Ordinal), $"字段 {element.Name} 不得包含密钥 secret 段");
        }

        ApiKey back = BsonSerializer.Deserialize<ApiKey>(doc);
        Assert.AreEqual(generated.KeyId, back.Id);
        Assert.AreEqual(DateTimeKind.Utc, back.CreatedAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.ExpiresAt.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.RevokedAt?.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.LastUsedAt?.Kind);
        Assert.AreEqual(DateTimeKind.Utc, back.PurgeAt.Kind);
        Assert.AreEqual(created, back.CreatedAt);
        Assert.AreEqual(expires, back.ExpiresAt);
        Assert.AreEqual(revoked, back.RevokedAt);
        Assert.AreEqual(lastUsed, back.LastUsedAt);
        Assert.AreEqual(purge, back.PurgeAt);
    }
}
