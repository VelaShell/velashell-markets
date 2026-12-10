using System.Security.Cryptography;
using VelaShell.Market.Api.Services.Sales;

namespace VelaShell.Market.Tests;

/// <summary>
/// 上报公钥的登记:只收 P-256,kid 由公钥字节算出。收进一把不该收的钥,要么验签形同虚设,
/// 要么上报方算出来的 kid 与商店的对不上、一条也报不进来。
/// </summary>
[TestClass]
public class SalesReporterKeyTests
{
    private const string Golden = SalesReportSignatureTests.GoldenPublicKeyPem;

    // 以下几把都是 OpenSSL 生成的公钥,分别在一处上不合要求。

    // 同为 256 位,但不是 P-256:只看位数的实现会放过它。
    private const string Secp256k1 =
        """
        -----BEGIN PUBLIC KEY-----
        MFYwEAYHKoZIzj0CAQYFK4EEAAoDQgAEfL2VZ6eccckKOwi7mj/iNmALhy+nubPP
        jKle1QLjSI/bJMoEcYOWdfUWltlZkQc6lZPXOWwxxnCj212gMC6mJw==
        -----END PUBLIC KEY-----
        """;

    private const string Secp384r1 =
        """
        -----BEGIN PUBLIC KEY-----
        MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAE/sVmpjIJysXcd3Da5wwGKej3C4sBwHoP
        rOJE7F5EK68IWTmfE6c7NUsJWCjnElYRQkeCkiJXcY8QCSGZ4AbE9ioESMrmL4y+
        cP8+6JLMkfNF7rt2FzZVVIXxZczf0Elw
        -----END PUBLIC KEY-----
        """;

    private const string CompressedPoint =
        """
        -----BEGIN PUBLIC KEY-----
        MDkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDIgACpebqy6iS2mVxzUlA4S7+7YcQlKzU
        dl8A8nEBjpakhRw=
        -----END PUBLIC KEY-----
        """;

    // 曲线参数逐项写出而不是写曲线名:参数由对方给,是历史上一类真实漏洞的入口。
    private const string ExplicitCurve =
        """
        -----BEGIN PUBLIC KEY-----
        MIIBSzCCAQMGByqGSM49AgEwgfcCAQEwLAYHKoZIzj0BAQIhAP////8AAAABAAAA
        AAAAAAAAAAAA////////////////MFsEIP////8AAAABAAAAAAAAAAAAAAAA////
        ///////////8BCBaxjXYqjqT57PrvVV2mIa8ZR0GsMxTsPY7zjw+J9JgSwMVAMSd
        NgiG5wSTamZ44ROdJreBn36QBEEEaxfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5
        RdiYwpZP40Li/hp/m47n60p8D54WK84zV2sxXs7LtkBoN79R9QIhAP////8AAAAA
        //////////+85vqtpxeehPO5ysL8YyVRAgEBA0IABKXm6suoktplcc1JQOEu/u2H
        EJSs1HZfAPJxAY6WpIUckPAfQqZR9PEXrTd5LqeSS7rQluX1NrFio2nkI2vkvrI=
        -----END PUBLIC KEY-----
        """;

    // golden 公钥把最后一个字节改掉:格式齐全,但点不在曲线上。
    private const string OffCurvePoint =
        """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEFoM+InJNqyGCmOI9IIawRlkzz958
        dxTa9Ahhm7rnKtUtDiQ9boRQDBNmyyVNnCWSNSo8I9MKCcrCDdqnaQ+mcw==
        -----END PUBLIC KEY-----
        """;

    [TestMethod]
    public void Golden_KeyIdAndSpki()
    {
        Assert.IsTrue(ReporterKey.TryParsePem(Golden, out ReporterKey? key, out string? error), error);
        Assert.AreEqual(SalesReportSignatureTests.GoldenKeyId, key.KeyId);
        Assert.AreEqual(SalesReportSignatureTests.GoldenSpki, key.PublicKeySpki);
    }

    [TestMethod]
    public void KeyId_IsAlwaysTheHashPrefixOfTheDer()
    {
        for (int i = 0; i < 20; i++)
        {
            using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string expected = Convert.ToHexString(SHA256.HashData(ecdsa.ExportSubjectPublicKeyInfo()))
                .ToLowerInvariant()[..16];

            Assert.IsTrue(ReporterKey.TryParsePem(ecdsa.ExportSubjectPublicKeyInfoPem(), out ReporterKey? key, out _));
            Assert.AreEqual(expected, key.KeyId);
        }
    }

    [TestMethod]
    public void StoredForm_RoundTrips()
    {
        Assert.IsTrue(ReporterKey.TryParsePem(Golden, out ReporterKey? key, out _));
        Assert.IsTrue(ReporterKey.TryFromSpki(key.PublicKeySpki, out ReporterKey? again));
        Assert.AreEqual(key.KeyId, again.KeyId);
        Assert.AreEqual(key.PublicKeySpki, again.PublicKeySpki);
    }

    [TestMethod]
    public void Pem_ToleratesWhitespaceAroundAndLineEndings()
    {
        string unix = Golden.ReplaceLineEndings("\n");
        foreach (string pem in new[] { unix, unix.Replace("\n", "\r\n"), "\r\n  " + unix + "\n\n", "\uFEFF" + unix })
        {
            Assert.IsTrue(ReporterKey.TryParsePem(pem, out ReporterKey? key, out string? error), error);
            Assert.AreEqual(SalesReportSignatureTests.GoldenKeyId, key.KeyId);
        }
    }

    [TestMethod]
    [DataRow(Secp256k1)]
    [DataRow(Secp384r1)]
    [DataRow(CompressedPoint)]
    [DataRow(ExplicitCurve)]
    [DataRow(OffCurvePoint)]
    public void OtherCurvesAndEncodings_AreRejected(string pem)
    {
        AssertRejected(pem);
        // 绕过登记直接进了库的也一样不认。
        string base64 = string.Concat(pem.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '-'));
        Assert.IsFalse(ReporterKey.TryFromSpki(base64, out _));
    }

    [TestMethod]
    public void RsaKey_IsRejected()
    {
        using RSA rsa = RSA.Create(2048);

        AssertRejected(rsa.ExportSubjectPublicKeyInfoPem());
    }

    [TestMethod]
    public void PrivateKey_IsRejectedAndSaysSo()
    {
        using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (string pem in new[]
                 {
                     ecdsa.ExportECPrivateKeyPem(),
                     ecdsa.ExportPkcs8PrivateKeyPem(),
                     ecdsa.ExportSubjectPublicKeyInfoPem() + "\n" + ecdsa.ExportPkcs8PrivateKeyPem()
                 })
        {
            Assert.IsFalse(ReporterKey.TryParsePem(pem, out _, out string? error));
            Assert.Contains("私钥", error);
        }
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   \r\n ")]
    [DataRow("not a key")]
    [DataRow("-----BEGIN PUBLIC KEY-----")]
    [DataRow("-----BEGIN PUBLIC KEY-----\n-----END PUBLIC KEY-----")]
    [DataRow("-----BEGIN PUBLIC KEY-----\n****\n-----END PUBLIC KEY-----")]
    [DataRow("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----")]
    [DataRow(SalesReportSignatureTests.GoldenSpki)]
    public void Garbage_IsRejectedWithoutThrowing(string? pem)
    {
        AssertRejected(pem);
    }

    [TestMethod]
    public void AnythingBesidesOnePublicKeyBlock_IsRejected()
    {
        AssertRejected(Golden + "\n" + Golden);
        AssertRejected(Golden + "\ntrailing");
        AssertRejected("leading\n" + Golden);
        AssertRejected(Golden.Replace("PUBLIC KEY", "CERTIFICATE"));
        AssertRejected(Golden + new string(' ', ReporterKey.MaxPemLength));
    }

    [TestMethod]
    public void TrailingDerBytes_AreRejected()
    {
        byte[] spki = Convert.FromBase64String(SalesReportSignatureTests.GoldenSpki);
        byte[] longer = [.. spki, 0x00];

        AssertRejected(PemEncoding.WriteString("PUBLIC KEY", longer));
        AssertRejected(PemEncoding.WriteString("PUBLIC KEY", spki[..^1]));
        Assert.IsFalse(ReporterKey.TryFromSpki(Convert.ToBase64String(longer), out _));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("****")]
    [DataRow("AAAA")]
    [DataRow("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE")]
    public void CorruptedStoredKey_IsRejectedWithoutThrowing(string? spki)
    {
        Assert.IsFalse(ReporterKey.TryFromSpki(spki, out ReporterKey? key));
        Assert.IsNull(key);
    }

    private static void AssertRejected(string? pem)
    {
        Assert.IsFalse(ReporterKey.TryParsePem(pem, out ReporterKey? key, out string? error));
        Assert.IsNull(key);
        Assert.IsFalse(string.IsNullOrWhiteSpace(error));
    }
}
