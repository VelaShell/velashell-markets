using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 销售上报的验签(契约 v1):ECDSA P-256 + SHA-256,签名为定长 <c>r||s</c> 的 base64url。全是纯函数。
/// </summary>
public static class ReportSignature
{
    /// <summary>签名串的第一行。契约要改就换成 v2,v1 的含义永远不变。</summary>
    public const string Scheme = "vela-sales-v1";

    /// <summary>
    /// 拼签名串,五行以 <c>\n</c> 连接,末尾没有换行:
    /// <code>
    /// vela-sales-v1
    /// {pluginId}
    /// {kid}
    /// {timestamp}
    /// {sha256(原始请求体字节) 的小写十六进制}
    /// </code>
    /// 不签 URL:反向代理可能改路径。体哈希对收到的原始字节算,不许解析后重新序列化再算。
    /// </summary>
    public static string BuildSigningString(string pluginId, string keyId, long timestamp, ReadOnlySpan<byte> body) =>
        string.Join('\n',
            Scheme,
            pluginId,
            keyId,
            timestamp.ToString(CultureInfo.InvariantCulture),
            Convert.ToHexStringLower(SHA256.HashData(body)));

    /// <summary>
    /// 签名时刻是否落在窗口内:与商店时钟相差不超过 <paramref name="clockSkewSeconds" /> 秒,两侧都含端点。
    /// 按整秒比,上报方给的就是整秒。
    /// </summary>
    public static bool IsWithinWindow(long timestamp, DateTimeOffset now, int clockSkewSeconds)
    {
        // 移到 now 这一侧加减:now 的范围有限,不会溢出;timestamp 来自外部,拿它做减法会。
        long nowSeconds = now.ToUnixTimeSeconds();
        return timestamp >= nowSeconds - clockSkewSeconds && timestamp <= nowSeconds + clockSkewSeconds;
    }

    /// <summary>
    /// 验签。任何坏输入都返回 false,不抛异常。只回答「这枚签名是不是这把钥对这份内容签的」——
    /// 钥属不属于这个插件、有没有吊销、时间窗,都由调用方先判。
    /// </summary>
    /// <param name="key">按 kid 查出来的公钥。</param>
    /// <param name="pluginId">路径里的插件 id。</param>
    /// <param name="credentials">请求头带来的凭据。</param>
    /// <param name="body">收到的原始请求体字节。</param>
    public static bool Verify(ReporterKey? key, string? pluginId, ReportCredentials? credentials, ReadOnlySpan<byte> body)
    {
        // 控制字符(尤其是换行)会让签名串的分行有歧义。
        if (key is null || credentials is null || string.IsNullOrEmpty(pluginId) || pluginId.Any(char.IsControl))
        {
            return false;
        }
        // kid 是从公钥算出来的:与头里声称的不符,说明查错了钥或库里的记录被动过。
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(key.KeyId), Encoding.UTF8.GetBytes(credentials.KeyId)))
        {
            return false;
        }
        byte[] data = Encoding.UTF8.GetBytes(BuildSigningString(pluginId, credentials.KeyId, credentials.Timestamp, body));
        return key.VerifyData(data, credentials.Signature);
    }
}
