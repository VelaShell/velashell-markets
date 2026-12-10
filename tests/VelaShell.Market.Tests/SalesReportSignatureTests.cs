using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>
/// 销售上报的验签。这是匿名端点上唯一的一道门:放宽任何一条,都等于让外人替别人记账。
/// </summary>
/// <remarks>
/// <para><b>对接方照着写 —— 签名怎么算(契约 v1)</b></para>
/// <para>一、生成密钥(一次),公钥交给市场管理员登记,私钥自己留着:</para>
/// <code>
/// openssl ecparam -name prime256v1 -genkey -noout -out private.pem
/// openssl ec -in private.pem -pubout -out public.pem
/// # kid = SHA-256(公钥的 SPKI DER) 的前 16 位小写十六进制
/// openssl pkey -pubin -in public.pem -outform DER | openssl dgst -sha256 -r | cut -c1-16
/// </code>
/// <para>二、每次上报(含重试)都现算:</para>
/// <code>
/// body      = 请求体 JSON 的 UTF-8 字节。先定下这串字节,签的和发的必须是同一串
/// timestamp = 当前 unix 秒,十进制,无前导零
/// 签名串    = 下面五行用 \n(0x0A)连起来,最后一行后面没有换行,按 UTF-8 取字节
///             vela-sales-v1
///             {pluginId}                       与请求路径里的插件 id 一致
///             {kid}
///             {timestamp}
///             {SHA-256(body) 的小写十六进制}     空体也照算
/// signature = ECDSA P-256 + SHA-256 对签名串签名,取定长 64 字节 r||s(IEEE P1363,不是 DER),
///             再做 base64url,不带填充,恰好 86 个字符
///
/// POST /api/plugins/{pluginId}/sales/events
/// X-Vela-Key-Id:    {kid}
/// X-Vela-Timestamp: {timestamp}
/// X-Vela-Signature: {signature}
/// Content-Type:     application/json
/// </code>
/// <para>
/// 不少语言的 ECDSA 默认吐 DER(以 0x30 开头、长度不定),要拆出 r、s 各自左补零到 32 字节再拼。
/// C# 的写法见 <see cref="SignLikeAReporter" />,它刻意不调用被测代码。
/// </para>
/// <para>三、自检:用 <see cref="GoldenPublicKeyPem" /> 起头的这一组常量对一遍。ECDSA 每次签出来的值都不同,
/// 所以该对的是 kid、体哈希、签名串三样逐字相同,以及自己的验签代码能验过 <see cref="GoldenSignature" />。</para>
/// </remarks>
[TestClass]
public class SalesReportSignatureTests
{
    // ---- 固定向量:由 OpenSSL 生成(不是本仓库的代码),私钥已销毁 ----

    internal const string GoldenPublicKeyPem =
        """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEFoM+InJNqyGCmOI9IIawRlkzz958
        dxTa9Ahhm7rnKtUtDiQ9boRQDBNmyyVNnCWSNSo8I9MKCcrCDdqnaQ+mcg==
        -----END PUBLIC KEY-----
        """;

    internal const string GoldenSpki =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEFoM+InJNqyGCmOI9IIawRlkzz958"
        + "dxTa9Ahhm7rnKtUtDiQ9boRQDBNmyyVNnCWSNSo8I9MKCcrCDdqnaQ+mcg==";

    internal const string GoldenKeyId = "ce3ab57e22f06b39";
    private const string GoldenPluginId = "example.sample-plugin";
    private const long GoldenTimestamp = 1760000000;

    private const string GoldenBody =
        """{"eventId":"evt-0001","type":"paid","orderRef":"order-0001","amountMinor":19900,"currency":"CNY","occurredAt":1760000000,"sku":"pro-yearly"}""";

    private const string GoldenSigningString =
        "vela-sales-v1\nexample.sample-plugin\nce3ab57e22f06b39\n1760000000\n"
        + "bcdeac7f7fb13c0da361c0d5ea15cbb2a492be6a9d1c5306c21ef6e6dd7de484";

    private const string GoldenSignature =
        "BiEa1Qu3gTc6KLjx1WhQsJ90olHrk4UPxLGr3nqvJeOfwLaSClpF85evl1Mx_raz9C-YpSOY6oLMJKw1iwU1IQ";

    /// <summary>与 <see cref="GoldenSignature" /> 同一枚签名的 DER 写法 —— 契约不收。</summary>
    private const string GoldenSignatureDer =
        "MEUCIAYhGtULt4E3Oii48dVoULCfdKJR65OFD8Sxq956ryXjAiEAn8C2kgpaRfOXr5dTMf62s_QvmKUjmOqCzCSsNYsFNSE";

    private static byte[] Body => Encoding.UTF8.GetBytes(GoldenBody);

    private static ReporterKey GoldenKey { get; } = ParseKey(GoldenPublicKeyPem);

    // ---- 上报方 ----

    /// <summary>上报方的一次签名,返回三个头的值。对接方可以照抄。</summary>
    internal static (string KeyId, string Timestamp, string Signature) SignLikeAReporter(
        ECDsa privateKey, string pluginId, long unixSeconds, byte[] body)
    {
        byte[] publicKeyDer = privateKey.ExportSubjectPublicKeyInfo();
        string keyId = Convert.ToHexString(SHA256.HashData(publicKeyDer)).ToLowerInvariant()[..16];
        string timestamp = unixSeconds.ToString();
        string bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        string signingString = "vela-sales-v1\n" + pluginId + "\n" + keyId + "\n" + timestamp + "\n" + bodyHash;
        byte[] signature = privateKey.SignData(
            Encoding.UTF8.GetBytes(signingString), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return (keyId, timestamp, Base64Url.EncodeToString(signature));
    }

    // ---- 固定向量 ----

    [TestMethod]
    public void Golden_SigningStringIsExactlyTheContract()
    {
        Assert.AreEqual(GoldenSigningString,
            ReportSignature.BuildSigningString(GoldenPluginId, GoldenKeyId, GoldenTimestamp, Body));
    }

    [TestMethod]
    public void Golden_SignatureMadeByOpenSslVerifies()
    {
        Assert.IsTrue(Verify());
    }

    [TestMethod]
    public void Golden_KeyReadBackFromStorageVerifies()
    {
        Assert.IsTrue(ReporterKey.TryFromSpki(GoldenSpki, out ReporterKey? stored));
        Assert.IsTrue(ReportSignature.Verify(stored, GoldenPluginId, Credentials(), Body));
    }

    [TestMethod]
    public void RequestSignedTheDocumentedWayVerifies()
    {
        using ECDsa reporter = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        (string keyId, string timestamp, string signature) =
            SignLikeAReporter(reporter, "another.plugin", 1800000000, Body);
        var key = ParseKey(reporter.ExportSubjectPublicKeyInfoPem());

        Assert.AreEqual(key.KeyId, keyId);
        Assert.IsTrue(ReportSignature.Verify(key, "another.plugin", Credentials(keyId, timestamp, signature), Body));
    }

    [TestMethod]
    public void EmptyBody_SignsAndVerifiesLikeAnyOther()
    {
        using ECDsa reporter = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        (string keyId, string timestamp, string signature) =
            SignLikeAReporter(reporter, GoldenPluginId, GoldenTimestamp, []);
        var key = ParseKey(reporter.ExportSubjectPublicKeyInfoPem());
        ReportCredentials credentials = Credentials(keyId, timestamp, signature);

        Assert.EndsWith("\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            ReportSignature.BuildSigningString(GoldenPluginId, keyId, GoldenTimestamp, []));
        Assert.IsTrue(ReportSignature.Verify(key, GoldenPluginId, credentials, []));
        Assert.IsFalse(ReportSignature.Verify(key, GoldenPluginId, credentials, " "u8));
        Assert.IsFalse(ReportSignature.Verify(GoldenKey, GoldenPluginId, Credentials(), []), "有体的签名不能拿去配空体");
    }

    // ---- 改动任何一处都验不过 ----

    [TestMethod]
    public void ChangingAnyBodyByte_Fails()
    {
        byte[] body = Body;
        for (int i = 0; i < body.Length; i++)
        {
            body[i] ^= 0x01;
            Assert.IsFalse(Verify(body: body), $"第 {i} 个字节改了却仍然验过");
            body[i] ^= 0x01;
        }
        Assert.IsTrue(Verify(body: body));
    }

    [TestMethod]
    public void SameJsonWithDifferentBytes_Fails()
    {
        // 多一个空格、末尾多一个换行、少一个字节:JSON 意思不变,字节变了就不认。
        Assert.IsFalse(Verify(body: Encoding.UTF8.GetBytes(GoldenBody.Replace(":19900", ": 19900"))));
        Assert.IsFalse(Verify(body: Encoding.UTF8.GetBytes(GoldenBody + "\n")));
        Assert.IsFalse(Verify(body: Body[..^1]));
    }

    [TestMethod]
    public void ChangingAnySignatureByte_Fails()
    {
        byte[] signature = Base64Url.DecodeFromChars(GoldenSignature);
        for (int i = 0; i < signature.Length; i++)
        {
            signature[i] ^= 0x01;
            Assert.IsFalse(Verify(signature: Base64Url.EncodeToString(signature)), $"第 {i} 个字节改了却仍然验过");
            signature[i] ^= 0x01;
        }
    }

    [TestMethod]
    public void AnotherPluginId_Fails()
    {
        for (int i = 0; i < GoldenPluginId.Length; i++)
        {
            char[] id = GoldenPluginId.ToCharArray();
            id[i] ^= (char)0x01;
            Assert.IsFalse(Verify(pluginId: new(id)), new string(id));
        }
        Assert.IsFalse(Verify(pluginId: "Example.sample-plugin"), "插件 id 区分大小写");
        Assert.IsFalse(Verify(pluginId: GoldenPluginId + " "));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("example.sample-plugin\n")]
    [DataRow("example.sample-plugin\nce3ab57e22f06b39")]
    public void MissingOrMultiLinePluginId_Fails(string? pluginId)
    {
        Assert.IsFalse(Verify(pluginId: pluginId!, useDefaultPluginId: false));
    }

    [TestMethod]
    public void AnotherTimestamp_Fails()
    {
        Assert.IsFalse(Verify(timestamp: "1760000001"));
        Assert.IsFalse(Verify(timestamp: "1759999999"));
        Assert.IsFalse(Verify(timestamp: "17600000000"));
    }

    [TestMethod]
    public void AnotherKeyId_Fails()
    {
        // 头里声称的 kid 与查出来的公钥不是一回事。
        for (int i = 0; i < GoldenKeyId.Length; i++)
        {
            char[] keyId = GoldenKeyId.ToCharArray();
            keyId[i] = keyId[i] == '0' ? '1' : '0';
            Assert.IsFalse(Verify(keyId: new(keyId)), new string(keyId));
        }
    }

    [TestMethod]
    public void KeyIdInsideTheSignedTextMustMatchTheHeader()
    {
        // 钥是对的、头也是对的,但签的时候写了别的 kid:签名串绑定 kid,不许过。
        using ECDsa reporter = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = ParseKey(reporter.ExportSubjectPublicKeyInfoPem());

        Assert.IsTrue(VerifySignedText(key.KeyId));
        Assert.IsFalse(VerifySignedText(GoldenKeyId));

        bool VerifySignedText(string signedKeyId)
        {
            string text = ReportSignature.BuildSigningString(GoldenPluginId, signedKeyId, GoldenTimestamp, Body);
            byte[] signature = reporter.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return ReportSignature.Verify(key, GoldenPluginId,
                Credentials(key.KeyId, signature: Base64Url.EncodeToString(signature)), Body);
        }
    }

    [TestMethod]
    public void SignatureFromAnotherPrivateKey_Fails()
    {
        using ECDsa attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] signature = attacker.SignData(Encoding.UTF8.GetBytes(GoldenSigningString), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        Assert.IsFalse(Verify(signature: Base64Url.EncodeToString(signature)));
    }

    [TestMethod]
    [DataRow((byte)0x00)]
    [DataRow((byte)0xFF)]
    [DataRow((byte)0x30)]
    public void DegenerateSignature_FailsWithoutThrowing(byte fill)
    {
        byte[] signature = new byte[ReportCredentials.SignatureLength];
        Array.Fill(signature, fill);

        Assert.IsFalse(Verify(signature: Base64Url.EncodeToString(signature)));
    }

    [TestMethod]
    public void MissingKeyOrCredentials_FailsWithoutThrowing()
    {
        Assert.IsFalse(ReportSignature.Verify(null, GoldenPluginId, Credentials(), Body));
        Assert.IsFalse(ReportSignature.Verify(GoldenKey, GoldenPluginId, null, Body));
    }

    // ---- 签名的写法 ----

    [TestMethod]
    public void DerEncodedSignature_IsRejected()
    {
        Assert.IsFalse(TryParse(signature: GoldenSignatureDer));
        // DER 的长度不定,砍成 86 个字符混过长度检查也验不过。
        Assert.IsFalse(Verify(signature: Base64Url.EncodeToString(Base64Url.DecodeFromChars(GoldenSignatureDer)[..64])));
    }

    [TestMethod]
    public void SignatureFromALargerCurve_IsRejected()
    {
        using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        byte[] signature = p384.SignData(Encoding.UTF8.GetBytes(GoldenSigningString), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        Assert.IsFalse(TryParse(signature: Base64Url.EncodeToString(signature)));
    }

    [TestMethod]
    public void SignatureEncoding_HasExactlyOneAcceptedForm()
    {
        Assert.IsTrue(TryParse(signature: GoldenSignature));

        Assert.IsFalse(TryParse(signature: GoldenSignature + "=="), "带填充");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..84] + "=="), "带填充且总长恰好 86");
        Assert.IsFalse(TryParse(signature: GoldenSignature.Replace('-', '+').Replace('_', '/')), "普通 base64 字符表");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..^1]), "少一个字符");
        Assert.IsFalse(TryParse(signature: GoldenSignature + "A"), "多一个字符");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..40] + "*" + GoldenSignature[41..]), "非法字符");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..40] + " " + GoldenSignature[41..]), "夹空白");
        Assert.IsFalse(TryParse(signature: " " + GoldenSignature[..^1]), "前导空白");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..40] + "\u0661" + GoldenSignature[41..]), "非 ASCII");
        Assert.IsFalse(TryParse(signature: GoldenSignature[..^1] + "R"), "末尾多余比特不为零:解出来字节相同");
        Assert.IsFalse(TryParse(signature: ""));
        Assert.IsFalse(TryParse(signature: new string('A', 1_000_000)), "超长");
    }

    // ---- 其余两个头的写法 ----

    [TestMethod]
    [DataRow("")]
    [DataRow("ce3ab57e22f06b3")]
    [DataRow("ce3ab57e22f06b390")]
    [DataRow("CE3AB57E22F06B39")]
    [DataRow("ce3ab57e22f06b3g")]
    [DataRow(" e3ab57e22f06b39")]
    [DataRow("ce3ab57e22f06b3\n")]
    public void MalformedKeyId_IsRejected(string keyId)
    {
        Assert.IsFalse(TryParse(keyId: keyId));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0")]
    [DataRow("01760000000")]
    [DataRow("-1760000000")]
    [DataRow("+1760000000")]
    [DataRow(" 1760000000")]
    [DataRow("1760000000\n")]
    [DataRow("1760000000.0")]
    [DataRow("1,760,000,000")]
    [DataRow("1.76e9")]
    [DataRow("0x68E77800")]
    [DataRow("2025-10-09T08:53:20Z")]
    [DataRow("1234567890123")]
    [DataRow("9223372036854775808")]
    [DataRow("99999999999999999999999999999999")]
    [DataRow("\u0661\u0667\u0666\u0660")]
    public void MalformedTimestamp_IsRejected(string timestamp)
    {
        Assert.IsFalse(TryParse(timestamp: timestamp));
    }

    [TestMethod]
    public void OverlongHeaders_AreRejectedWithoutThrowing()
    {
        Assert.IsFalse(TryParse(keyId: new string('a', 1_000_000)));
        Assert.IsFalse(TryParse(timestamp: new string('1', 1_000_000)));
    }

    // ---- 从请求头取 ----

    [TestMethod]
    public void Headers_AreReadByTheirContractNames_CaseInsensitively()
    {
        // 头名逐字写死在这里:它是契约,改常量就该红。
        var headers = new HeaderDictionary
        {
            ["X-Vela-Key-Id"] = GoldenKeyId,
            ["x-vela-timestamp"] = "1760000000",
            ["X-VELA-SIGNATURE"] = GoldenSignature
        };

        Assert.IsTrue(ReportCredentials.TryRead(headers, out ReportCredentials? credentials));
        Assert.AreEqual(GoldenKeyId, credentials.KeyId);
        Assert.AreEqual(GoldenTimestamp, credentials.Timestamp);
        Assert.IsTrue(ReportSignature.Verify(GoldenKey, GoldenPluginId, credentials, Body));
    }

    [TestMethod]
    [DataRow(ReportCredentials.KeyIdHeader)]
    [DataRow(ReportCredentials.TimestampHeader)]
    [DataRow(ReportCredentials.SignatureHeader)]
    public void MissingEmptyOrRepeatedHeader_IsRejected(string name)
    {
        HeaderDictionary headers = GoldenHeaders();
        string good = headers[name]!;

        headers.Remove(name);
        Assert.IsFalse(ReportCredentials.TryRead(headers, out _), "缺失");

        headers[name] = "";
        Assert.IsFalse(ReportCredentials.TryRead(headers, out _), "为空");

        headers[name] = new StringValues([good, good]);
        Assert.IsFalse(ReportCredentials.TryRead(headers, out _), "重复,哪怕两次的值一样");

        headers[name] = good + "," + good;
        Assert.IsFalse(ReportCredentials.TryRead(headers, out _), "重复头被中间层合并成一行");

        headers[name] = good;
        Assert.IsTrue(ReportCredentials.TryRead(headers, out _));
    }

    // ---- 时间窗 ----

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(299, true)]
    [DataRow(300, true)]
    [DataRow(301, false)]
    [DataRow(-299, true)]
    [DataRow(-300, true)]
    [DataRow(-301, false)]
    public void Window_IncludesBothEnds(int offset, bool expected)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(GoldenTimestamp);

        Assert.AreEqual(expected, ReportSignature.IsWithinWindow(GoldenTimestamp + offset, now, 300));
    }

    [TestMethod]
    public void Window_ComparesWholeSeconds()
    {
        // 商店时钟带小数:10:05:00.999 仍算 10:05:00,卡在边界上的上报不因毫秒而时过时不过。
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(GoldenTimestamp).AddMilliseconds(999);

        Assert.IsTrue(ReportSignature.IsWithinWindow(GoldenTimestamp - 300, now, 300));
        Assert.IsFalse(ReportSignature.IsWithinWindow(GoldenTimestamp + 301, now, 300));
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(long.MaxValue)]
    [DataRow(long.MinValue)]
    [DataRow(999_999_999_999L)]
    [DataRow(1760000000000L)]
    public void Window_RejectsAbsurdTimestampsWithoutOverflowing(long timestamp)
    {
        Assert.IsFalse(ReportSignature.IsWithinWindow(timestamp, DateTimeOffset.FromUnixTimeSeconds(GoldenTimestamp), 300));
    }

    // ---- 脚手架 ----

    private static bool TryParse(
        string keyId = GoldenKeyId, string timestamp = "1760000000", string signature = GoldenSignature)
    {
        bool parsed = ReportCredentials.TryParse(keyId, timestamp, signature, out ReportCredentials? credentials);
        Assert.AreEqual(parsed, credentials is not null);
        return parsed;
    }

    private static ReportCredentials Credentials(
        string keyId = GoldenKeyId, string timestamp = "1760000000", string signature = GoldenSignature)
    {
        Assert.IsTrue(ReportCredentials.TryParse(keyId, timestamp, signature, out ReportCredentials? credentials),
            "这条用例要测的是验签,凭据的写法本身应当合规");
        return credentials;
    }

    private static bool Verify(
        string? pluginId = null, string keyId = GoldenKeyId, string timestamp = "1760000000",
        string signature = GoldenSignature, byte[]? body = null, bool useDefaultPluginId = true) =>
        ReportSignature.Verify(
            GoldenKey,
            useDefaultPluginId ? pluginId ?? GoldenPluginId : pluginId,
            Credentials(keyId, timestamp, signature),
            body ?? Body);

    private static HeaderDictionary GoldenHeaders() => new()
    {
        [ReportCredentials.KeyIdHeader] = GoldenKeyId,
        [ReportCredentials.TimestampHeader] = "1760000000",
        [ReportCredentials.SignatureHeader] = GoldenSignature
    };

    private static ReporterKey ParseKey(string pem)
    {
        Assert.IsTrue(ReporterKey.TryParsePem(pem, out ReporterKey? key, out string? error), error);
        return key;
    }
}
