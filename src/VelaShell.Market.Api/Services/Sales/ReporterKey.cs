using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 上报方的公钥:只收 NIST P-256(prime256v1)的 SPKI。拿得到实例就说明它已经过校验。
/// </summary>
/// <remarks>
/// 同一把钥只认一种字节写法(未压缩点 + 命名曲线,即 <c>openssl ec -pubout</c> 的默认输出):
/// 指纹是对 DER 字节算的,写法不唯一的话,商店算出来的指纹会和上报方自己算的对不上。
/// </remarks>
public sealed class ReporterKey
{
    /// <summary>指纹的字符数(小写十六进制)。</summary>
    public const int KeyIdLength = 16;

    /// <summary>登记时贴进来的 PEM 最长多少字符。P-256 公钥的 PEM 不到 200 字符。</summary>
    public const int MaxPemLength = 4096;

    private const string PublicKeyLabel = "PUBLIC KEY";
    private const string NistP256Oid = "1.2.840.10045.3.1.7";

    private readonly byte[] _spki;

    private ReporterKey(byte[] spki)
    {
        _spki = spki;
        KeyId = ComputeKeyId(spki);
        PublicKeySpki = Convert.ToBase64String(spki);
    }

    /// <summary>公钥指纹,即 kid:<c>SHA-256(SPKI DER)</c> 的前 16 位小写十六进制。</summary>
    public string KeyId { get; }

    /// <summary>SPKI DER 的 base64,存库用。</summary>
    public string PublicKeySpki { get; }

    /// <summary>解析管理员贴进来的公钥 PEM。失败时 <paramref name="error" /> 是给人看的原因。</summary>
    public static bool TryParsePem(
        string? pem,
        [NotNullWhen(true)] out ReporterKey? key,
        [NotNullWhen(false)] out string? error)
    {
        key = null;
        if (string.IsNullOrWhiteSpace(pem))
        {
            error = "请粘贴公钥(PEM,以 -----BEGIN PUBLIC KEY----- 开头)。";
            return false;
        }
        if (pem.Length > MaxPemLength)
        {
            error = $"公钥最多 {MaxPemLength} 个字符。";
            return false;
        }
        // 贴错成私钥时单独点出来:那把私钥已经离开了上报方,应当作废,而不是改贴一次了事。
        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            error = "这里贴的是私钥。私钥不能交给任何人,请换一把新钥,只贴公钥。";
            return false;
        }
        ReadOnlySpan<char> text = pem.AsSpan().Trim('\uFEFF').Trim();
        if (!PemEncoding.TryFind(text, out PemFields fields)
            || !text[fields.Label].SequenceEqual(PublicKeyLabel)
            || !text[..fields.Location.Start].IsWhiteSpace()
            || !text[fields.Location.End..].IsWhiteSpace())
        {
            error = "公钥应当是恰好一段 -----BEGIN PUBLIC KEY----- 的 PEM。";
            return false;
        }
        byte[] spki = new byte[fields.DecodedDataLength];
        if (!Convert.TryFromBase64Chars(text[fields.Base64Data], spki, out int written)
            || written != spki.Length
            || !IsCanonicalNistP256(spki))
        {
            error = "公钥必须是 ECDSA P-256(prime256v1),未压缩点、命名曲线。";
            return false;
        }
        key = new(spki);
        error = null;
        return true;
    }

    /// <summary>把库里存的 <see cref="PublicKeySpki" /> 读回来。内容损坏时返回 false。</summary>
    public static bool TryFromSpki(string? publicKeySpki, [NotNullWhen(true)] out ReporterKey? key)
    {
        key = null;
        if (string.IsNullOrEmpty(publicKeySpki) || publicKeySpki.Length > MaxPemLength)
        {
            return false;
        }
        byte[] spki;
        try
        {
            spki = Convert.FromBase64String(publicKeySpki);
        }
        catch (FormatException)
        {
            return false;
        }
        if (!IsCanonicalNistP256(spki))
        {
            return false;
        }
        key = new(spki);
        return true;
    }

    /// <summary>指纹算法:<c>SHA-256(SPKI DER)</c> 的前 16 位小写十六进制。</summary>
    public static string ComputeKeyId(ReadOnlySpan<byte> spki) =>
        Convert.ToHexStringLower(SHA256.HashData(spki))[..KeyIdLength];

    /// <summary>验一枚定长 <c>r||s</c> 签名(SHA-256)。DER 写法与长度不对的都验不过。</summary>
    internal bool VerifyData(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(_spki, out _);
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            // 有的平台对荒唐的 r / s 不是返回 false 而是抛。
            return false;
        }
    }

    private static bool IsCanonicalNistP256(ReadOnlySpan<byte> spki)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out int read);
            // 同为 256 位的曲线不止一条(secp256k1、brainpoolP256r1),只看位数不够,要看曲线的 OID。
            return read == spki.Length
                && IsNistP256(ecdsa.ExportParameters(includePrivateParameters: false).Curve)
                && ecdsa.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki);
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    // 各平台填的不一样:有的给 OID 值,有的只给名字。
    private static bool IsNistP256(ECCurve curve) =>
        curve.IsNamed
        && (curve.Oid.Value is { Length: > 0 } oid
            ? oid == NistP256Oid
            : curve.Oid.FriendlyName == ECCurve.NamedCurves.nistP256.Oid.FriendlyName);
}
