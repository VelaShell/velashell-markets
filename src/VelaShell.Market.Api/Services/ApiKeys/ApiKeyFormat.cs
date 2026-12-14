using System.Security.Cryptography;
using System.Text;

namespace VelaShell.Market.Api.Services.ApiKeys;

/// <summary>新生成的 API 密钥。明文只在返回给生成者的那一刻存在,库里只存 <see cref="SecretHash" />。</summary>
/// <param name="KeyId">公开的 12 位小写十六进制标识。</param>
/// <param name="Key">完整明文密钥(88 字符)。</param>
/// <param name="SecretHash">整串密钥的 SHA-256 小写十六进制(64 字符)。</param>
public sealed record GeneratedApiKey(string KeyId, string Key, string SecretHash);

/// <summary>
/// API 密钥的生成、格式校验与哈希。
/// 格式固定为 <c>vela_&lt;12位hex keyId&gt;_&lt;64位hex secret&gt;&lt;6位hex check&gt;</c>(共 88 字符,全部小写):
/// 前缀让扫描工具认得出、也让服务端与 JWT 一眼分开;keyId 明文可见以便主键查库与日志定位;
/// 末尾 6 位校验让截断或贴错的串不碰库就被拒掉。
/// </summary>
public static class ApiKeyFormat
{
    /// <summary>密钥固定前缀。</summary>
    public const string Prefix = "vela_";

    /// <summary>keyId 的字符长度(6 个随机字节的十六进制)。</summary>
    public const int KeyIdLength = 12;

    /// <summary>secret 的字符长度(32 个随机字节的十六进制)。</summary>
    public const int SecretLength = 64;

    /// <summary>校验位的字符长度(SHA-256 前 3 字节的十六进制)。</summary>
    public const int ChecksumLength = 6;

    /// <summary>整串密钥的固定长度(5 + 12 + 1 + 64 + 6 = 88)。</summary>
    public const int TotalLength = 88;

    private const int KeyIdStart = 5;
    private const int SeparatorIndex = KeyIdStart + KeyIdLength; // 17
    private const int SecretStart = SeparatorIndex + 1;          // 18
    private const int ChecksumStart = SecretStart + SecretLength; // 82

    /// <summary>生成一把新的随机 API 密钥及其入库哈希。</summary>
    public static GeneratedApiKey Generate()
    {
        Span<byte> keyIdBytes = stackalloc byte[KeyIdLength / 2];
        Span<byte> secretBytes = stackalloc byte[SecretLength / 2];
        RandomNumberGenerator.Fill(keyIdBytes);
        RandomNumberGenerator.Fill(secretBytes);

        string keyId = Convert.ToHexStringLower(keyIdBytes);
        string secret = Convert.ToHexStringLower(secretBytes);
        string body = $"{Prefix}{keyId}_{secret}";
        string key = body + ComputeChecksum(body);
        return new(keyId, key, Hash(key));
    }

    /// <summary>
    /// 校验密钥的语法与末尾 6 位校验位,并拆出公开的 <paramref name="keyId" />。
    /// 任何字符不对、长度不对、带空白或大写、校验位不符都返回 false,不碰库。
    /// </summary>
    public static bool TryParse(string? value, out string keyId)
    {
        keyId = "";
        if (value is null || value.Length != TotalLength)
        {
            return false;
        }
        if (!value.StartsWith(Prefix, StringComparison.Ordinal) || value[SeparatorIndex] != '_')
        {
            return false;
        }
        if (!IsLowerHex(value.AsSpan(KeyIdStart, KeyIdLength))
            || !IsLowerHex(value.AsSpan(SecretStart, SecretLength + ChecksumLength)))
        {
            return false;
        }

        string expectedChecksum = ComputeChecksum(value[..ChecksumStart]);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expectedChecksum),
                Encoding.ASCII.GetBytes(value.AsSpan(ChecksumStart, ChecksumLength).ToString())))
        {
            return false;
        }

        keyId = value.Substring(KeyIdStart, KeyIdLength);
        return true;
    }

    /// <summary>计算整串密钥的 SHA-256 小写十六进制哈希(64 字符),用于入库与比对。</summary>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>用恒定时间比较明文密钥的 SHA-256 字节与库里存的十六进制哈希。</summary>
    public static bool VerifyHash(string plaintextKey, string expectedSecretHash)
    {
        if (expectedSecretHash.Length != 64 || !IsLowerHex(expectedSecretHash.AsSpan()))
        {
            return false;
        }
        byte[] expectedBytes = Convert.FromHexString(expectedSecretHash);
        byte[] actualBytes = SHA256.HashData(Encoding.UTF8.GetBytes(plaintextKey));
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static string ComputeChecksum(string body)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(body));
        return Convert.ToHexStringLower(digest.AsSpan(0, ChecksumLength / 2));
    }

    private static bool IsLowerHex(ReadOnlySpan<char> chars)
    {
        foreach (char c in chars)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }
        return true;
    }
}
