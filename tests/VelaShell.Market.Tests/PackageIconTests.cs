using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Scanning;
using VelaShell.PluginSdk.Packaging;

namespace VelaShell.Market.Tests;

/// <summary>插件图标的取用。守两条:不合格的图不许用;但也不许因此拒包、转人工或抛异常。</summary>
[TestClass]
public class PackageIconTests
{
    [TestMethod]
    [DataRow(64)]
    [DataRow(1024)]
    public void ValidIcon_IsTakenAsIs(int side)
    {
        byte[] png = Png((uint)side, (uint)side);
        VpxInspection result = Inspect("icon.png", png);

        Assert.IsNotNull(result.Icon);
        CollectionAssert.AreEqual(png, result.Icon.Png);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(png)), result.Icon.Sha256);
        Assert.DoesNotContain(f => f.Code == "ICON_IGNORED", result.Findings);
    }

    [TestMethod]
    [DataRow("assets/icon.png")]
    [DataRow("icon.jpg")]
    [DataRow("Icon.PNG")]
    public void OnlyIconPngInTheRoot_Counts(string name)
    {
        VpxInspection result = Inspect(name, Png());

        Assert.IsNull(result.Icon);
        Assert.DoesNotContain(f => f.Code == "ICON_IGNORED", result.Findings, "没有图标不是问题");
    }

    [TestMethod]
    public void BadIcon_IsReportedToTheAuthor_ButNeitherBlocksNorNeedsReview()
    {
        VpxInspection result = Inspect("icon.png", "<svg onload=alert(1)>"u8.ToArray());

        Assert.IsNull(result.Icon);
        ScanFinding finding = result.Findings.Single(f => f.Code == "ICON_IGNORED");
        Assert.AreEqual("icon.png", finding.Path);
        Assert.Contains("不是 PNG 文件", finding.Message, StringComparison.Ordinal);
        // Warning 会把整个包推去人工复核,Blocking 会拒收 —— 都不该为一张图标发生。
        Assert.DoesNotContain(f => f.Severity != ScanSeverity.Info, result.Findings);
    }

    [TestMethod]
    [DataRow(63u, 63u, "边长 63 像素")]
    [DataRow(1025u, 1025u, "边长 1025 像素")]
    [DataRow(uint.MaxValue, uint.MaxValue, "边长 4294967295 像素")]
    [DataRow(128u, 64u, "不是正方形(128×64)")]
    public void OtherSizes_AreRefused(uint width, uint height, string reason) => AssertRefused(Png(width, height), reason);

    [TestMethod]
    public void TruncatedHeader_IsRefused()
    {
        AssertRefused([], "不是 PNG 文件");
        AssertRefused(Png()[..23], "不是 PNG 文件");
    }

    [TestMethod]
    public void SizeLimit()
    {
        Assert.IsNotNull(Read(Zip(Png(length: PackageIcon.MaxBytes)), out _));
        AssertRefused(Png(length: PackageIcon.MaxBytes + 1), "文件太大");
    }

    /// <summary>压缩包里那个条目本身就坏了:解压会抛各种异常,一个都不许漏出去 —— 漏出去就是预检 500 或整包被拒。</summary>
    [TestMethod]
    [DataRow("加密")]
    [DataRow("压缩方法不认得")]
    [DataRow("压缩数据损坏")]
    public void UnreadableEntry_IsRefusedWithoutThrowing(string damage)
    {
        byte[] zip = Zip(Png(length: 4096));
        int local = zip.AsSpan().IndexOf("PK\u0003\u0004"u8);
        int central = zip.AsSpan().IndexOf("PK\u0001\u0002"u8);
        switch (damage)
        {
            case "加密":
                zip[local + 6] |= 1;
                zip[central + 8] |= 1;
                break;
            case "压缩方法不认得":
                zip[local + 8] = zip[central + 10] = 99;
                break;
            default:
                // 本地头 30 字节 + 文件名,后面就是压缩数据;全 1 是不存在的 deflate 块类型。
                zip.AsSpan(local + 30 + PackageIcon.FileName.Length, 8).Fill(0xFF);
                break;
        }

        Assert.IsNull(Read(zip, out string? problem));
        Assert.Contains("文件读不出来", problem ?? "", StringComparison.Ordinal);
    }

    private static void AssertRefused(byte[] png, string reason)
    {
        Assert.IsNull(Read(Zip(png), out string? problem));
        Assert.Contains(reason, problem ?? "", StringComparison.Ordinal);
    }

    private static PackageIcon? Read(byte[] zip, out string? problem)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        return PackageIcon.Read(archive, out problem);
    }

    private static byte[] Zip(byte[] icon)
    {
        using MemoryStream zip = new();
        using (ZipArchive archive = new(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry(PackageIcon.FileName).Open();
            entry.Write(icon);
        }
        return zip.ToArray();
    }

    /// <summary>只有开头是真的 PNG:商店只看到宽高为止。</summary>
    private static byte[] Png(uint width = 64, uint height = 64, int length = 100)
    {
        byte[] png = new byte[length];
        ((byte[])[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52]).CopyTo(png, 0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(20), height);
        return png;
    }

    /// <summary>打一个真的 .vpx 再检查一遍。</summary>
    private static VpxInspection Inspect(string name, byte[] content)
    {
        string work = Path.Combine(Path.GetTempPath(), "market-tests", Guid.NewGuid().ToString("N"));
        string file = Path.Combine(work, "stage", name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            File.WriteAllText(Path.Combine(work, "stage", "plugin.json"),
                """{ "id": "acme.demo", "version": "1.0.0", "displayName": "Demo", "entry": "Demo.dll" }""");
            File.WriteAllBytes(Path.Combine(work, "stage", "Demo.dll"), [1, 2, 3]);
            File.WriteAllBytes(file, content);
            string package = Path.Combine(work, "demo.vpx");
            VpxContainer.Pack(Path.Combine(work, "stage"), package);
            using FileStream stream = File.OpenRead(package);
            return VpxStaticInspector.Inspect(stream, "acme.demo", "1.0.0");
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}
