using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 一次上报随请求头带来的凭据。这里只管写法:拿得到实例说明三个头都合规,**不代表签名有效**。
/// </summary>
/// <remarks>
/// 三个值各只认一种写法,多一个空格、多一个前导零都不收 —— 签名串里用的是解析后的值,
/// 写法不唯一就等于同一枚签名对应好几种请求。
/// </remarks>
public sealed class ReportCredentials
{
    /// <summary>请求头:公钥指纹(kid)。</summary>
    public const string KeyIdHeader = "X-Vela-Key-Id";

    /// <summary>请求头:unix 秒。</summary>
    public const string TimestampHeader = "X-Vela-Timestamp";

    /// <summary>请求头:签名,base64url(无填充)的 <c>r||s</c>。</summary>
    public const string SignatureHeader = "X-Vela-Signature";

    /// <summary>签名的字节数:P-256 的 r 与 s 各 32 字节。</summary>
    public const int SignatureLength = 64;

    // 64 字节的无填充 base64url 恰好 86 个字符。
    private const int SignatureChars = 86;

    // 12 位十进制,够用到公元三万年;更长的一定是垃圾。
    private const int MaxTimestampDigits = 12;

    private readonly byte[] _signature;

    private ReportCredentials(string keyId, long timestamp, byte[] signature)
    {
        KeyId = keyId;
        Timestamp = timestamp;
        _signature = signature;
    }

    /// <summary>上报方声称的公钥指纹。</summary>
    public string KeyId { get; }

    /// <summary>上报方声称的签名时刻,unix 秒。</summary>
    public long Timestamp { get; }

    /// <summary>签名,定长 64 字节 <c>r||s</c>。</summary>
    public ReadOnlySpan<byte> Signature => _signature;

    /// <summary>从请求头取。任一个头缺失、为空、重复出现或写法不对,都返回 false。</summary>
    public static bool TryRead(IHeaderDictionary headers, [NotNullWhen(true)] out ReportCredentials? credentials) =>
        TryParse(Single(headers[KeyIdHeader]), Single(headers[TimestampHeader]), Single(headers[SignatureHeader]),
            out credentials);

    /// <summary>只取公钥指纹。缺失、重复出现或写法不对返回 null。</summary>
    public static string? ReadKeyId(IHeaderDictionary headers) =>
        Single(headers[KeyIdHeader]) is { } value && IsKeyId(value) ? value : null;

    /// <summary>从三个头的值解析。写法不对返回 false,不抛异常。</summary>
    public static bool TryParse(
        string? keyId,
        string? timestamp,
        string? signature,
        [NotNullWhen(true)] out ReportCredentials? credentials)
    {
        credentials = null;
        if (!IsKeyId(keyId)
            || !TryParseTimestamp(timestamp, out long seconds)
            || !TryDecodeSignature(signature, out byte[]? bytes))
        {
            return false;
        }
        credentials = new(keyId, seconds, bytes);
        return true;
    }

    // 同名头出现两次时,不同的中间层取第一个还是最后一个各不相同,干脆不收。
    private static string? Single(StringValues values) => values.Count == 1 ? values[0] : null;

    private static bool IsKeyId([NotNullWhen(true)] string? value) =>
        value is { Length: ReporterKey.KeyIdLength } && value.All(char.IsAsciiHexDigitLower);

    private static bool TryParseTimestamp(string? value, out long seconds)
    {
        seconds = 0;
        return value is { Length: > 0 and <= MaxTimestampDigits }
            && value[0] != '0'
            && value.All(char.IsAsciiDigit)
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds);
    }

    private static bool TryDecodeSignature(string? value, [NotNullWhen(true)] out byte[]? signature)
    {
        signature = null;
        // 先看长度再解码,超长的头不值得花力气。
        if (value is not { Length: SignatureChars })
        {
            return false;
        }
        byte[] decoded;
        try
        {
            decoded = Base64Url.DecodeFromChars(value);
        }
        catch (FormatException)
        {
            return false;
        }
        // 编回去必须一字不差:挡住填充、空白,以及末尾多余比特不为零的写法。
        if (decoded.Length != SignatureLength || Base64Url.EncodeToString(decoded) != value)
        {
            return false;
        }
        signature = decoded;
        return true;
    }
}
