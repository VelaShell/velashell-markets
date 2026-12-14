using System.Text.RegularExpressions;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥格式、固定测试向量与实体状态边界。</summary>
[TestClass]
public partial class ApiKeyFormatTests
{
    private const string VectorKeyId = "0123456789ab";
    private const string VectorSecret = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
    private const string VectorKey = "vela_0123456789ab_000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1fb2f326";
    private const string VectorSecretHash = "dd6175a63f2b5b72a9ac7e430b98d28b98a53669214c14d96950ea5f824033b4";

    [GeneratedRegex(@"^vela_[0-9a-f]{12}_[0-9a-f]{70}\z")]
    private static partial Regex FormatRegex();

    [TestMethod]
    public void Generate_ProducesWellFormedUniqueKeys()
    {
        HashSet<string> keyIds = new(StringComparer.Ordinal);
        HashSet<string> secrets = new(StringComparer.Ordinal);

        for (int i = 0; i < 1000; i++)
        {
            GeneratedApiKey generated = ApiKeyFormat.Generate();
            Assert.AreEqual(ApiKeyFormat.TotalLength, generated.Key.Length);
            Assert.IsTrue(FormatRegex().IsMatch(generated.Key), $"格式不符:{generated.Key}");
            Assert.IsTrue(ApiKeyFormat.TryParse(generated.Key, out string parsedId));
            Assert.AreEqual(generated.KeyId, parsedId);
            Assert.AreEqual(ApiKeyFormat.Hash(generated.Key), generated.SecretHash);
            Assert.IsTrue(ApiKeyFormat.VerifyHash(generated.Key, generated.SecretHash));
            Assert.IsTrue(keyIds.Add(generated.KeyId), "生成了重复的 keyId");
            Assert.IsTrue(secrets.Add(generated.Key.Substring(18, 64)), "生成了重复的 secret");
        }
    }

    [TestMethod]
    public void FixedVector_MatchesSpecificationExactly()
    {
        Assert.IsTrue(ApiKeyFormat.TryParse(VectorKey, out string keyId));
        Assert.AreEqual(VectorKeyId, keyId);
        Assert.AreEqual(VectorSecret, VectorKey.Substring(18, 64));
        Assert.AreEqual(VectorSecretHash, ApiKeyFormat.Hash(VectorKey));
        Assert.IsTrue(ApiKeyFormat.VerifyHash(VectorKey, VectorSecretHash));
    }

    [TestMethod]
    public void TryParse_RejectsEveryMalformedShape()
    {
        string flippedCheck = VectorKey[..^1] + (VectorKey[^1] == '6' ? '7' : '6');
        string flippedSecret = VectorKey[..20] + (VectorKey[20] == '0' ? '1' : '0') + VectorKey[21..];
        string nonHex = VectorKey[..20] + "g" + VectorKey[21..];
        string[] badKeys =
        [
            "",
            "0123456789ab_000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1fb2f326", // 缺前缀
            VectorKey.ToUpperInvariant(),                                                           // 大写
            "vela_0123456789AB_000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1fb2f326", // keyId 大写
            VectorKey[..^1],                                                                        // 少一位
            VectorKey + "0",                                                                        // 多一位
            nonHex,                                                                                 // 非十六进制
            flippedCheck,                                                                           // 校验位改一位
            flippedSecret,                                                                          // secret 改一位
            " " + VectorKey,                                                                        // 头部带空白
            VectorKey + " ",                                                                        // 尾部带空白
            VectorKey + "\n"                                                                        // 尾部带换行
        ];

        foreach (string bad in badKeys)
        {
            Assert.IsFalse(ApiKeyFormat.TryParse(bad, out string id), $"坏串被放行:{bad}");
            Assert.AreEqual("", id);
        }
        Assert.IsFalse(ApiKeyFormat.TryParse(null, out _));
    }

    [TestMethod]
    public void EntityState_RespectsBoundaryAndRevocationPriority()
    {
        DateTime created = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime expires = created.AddDays(90);
        ApiKey key = new()
        {
            Id = VectorKeyId,
            OwnerSubject = "sub-owner",
            Name = "ci",
            SecretHash = VectorSecretHash,
            Patterns = ["acme.*"],
            Permissions = [ApiKeyPermission.Push],
            CreatedAt = created,
            ExpiresAt = expires,
            PurgeAt = expires.AddDays(180)
        };

        Assert.AreEqual(ApiKeyState.Active, key.State(expires.AddTicks(-1)));
        Assert.AreEqual(ApiKeyState.Expired, key.State(expires), "恰好等于 ExpiresAt 应算过期");
        Assert.AreEqual(ApiKeyState.Expired, key.State(expires.AddSeconds(1)));

        key.RevokedAt = created.AddDays(1);
        Assert.AreEqual(ApiKeyState.Revoked, key.State(created.AddDays(2)));
        Assert.AreEqual(ApiKeyState.Revoked, key.State(expires.AddDays(10)), "已吊销且已过期时吊销优先");
    }
}
