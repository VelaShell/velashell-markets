using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace VelaShell.Market.Infrastructure.Scanning;

/// <summary>从包里取出来的插件图标,原样的 PNG 字节。</summary>
/// <param name="Png">PNG 字节。</param>
/// <param name="Sha256">这些字节的 SHA-256(小写十六进制),进对象键与对外地址。</param>
public sealed record PackageIcon(byte[] Png, string Sha256)
{
    /// <summary>约定的文件名:只认**包根目录**下的这一个,大小写也要一致。清单里没有、也不需要对应的字段。</summary>
    public const string FileName = "icon.png";

    /// <summary>文件大小上限。</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>边长下限(像素)。再小放到详情页上就糊了。</summary>
    public const int MinSide = 64;

    /// <summary>边长上限(像素)。</summary>
    public const int MaxSide = 1024;

    /// <summary>PNG 的开头:8 字节魔数,紧跟着必须是 13 字节长的 IHDR 块,宽高就在它后面。</summary>
    private static ReadOnlySpan<byte> Head =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'
    ];

    /// <summary>
    /// 取图标。没有、或不合格都返回 null,**任何情况下都不抛** —— 图标不合格不拒包:它只影响商店里
    /// 那一小块画面,犯不着让作者为此重新发一版;但 <paramref name="problem" /> 会说清楚为什么没用上。
    /// </summary>
    /// <param name="archive">包的载荷。</param>
    /// <param name="problem">不合格的原因,直接展示给作者;没有图标或图标合格时为 null。</param>
    public static PackageIcon? Read(ZipArchive archive, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(archive);
        problem = null;
        if (archive.GetEntry(FileName) is not { } entry)
        {
            return null;
        }

        string? reason;
        try
        {
            using Stream stream = entry.Open();
            // 不信条目自报的长度:多读一个字节,读得到就是超了。
            byte[] buffer = new byte[MaxBytes + 1];
            byte[] png = buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
            reason = FirstProblem(png);
            if (reason is null)
            {
                return new(png, Convert.ToHexStringLower(SHA256.HashData(png)));
            }
        }
        catch (Exception)
        {
            // 条目损坏、加密、压缩方法不认得……解压会抛哪种异常随框架版本变,列不全也没必要列。
            reason = "文件读不出来";
        }
        problem = $"包根目录的 {FileName} 没有用作插件图标:{reason}。"
                  + $"要求是正方形的 PNG,边长 {MinSide}–{MaxSide} 像素,不超过 {MaxBytes / 1024} KB。不影响发布。";
        return null;
    }

    private static string? FirstProblem(ReadOnlySpan<byte> png)
    {
        if (png.Length > MaxBytes)
        {
            return "文件太大";
        }
        if (png.Length < Head.Length + 8 || !png.StartsWith(Head))
        {
            return "不是 PNG 文件";
        }
        uint width = BinaryPrimitives.ReadUInt32BigEndian(png[Head.Length..]);
        uint height = BinaryPrimitives.ReadUInt32BigEndian(png[(Head.Length + 4)..]);
        if (width != height)
        {
            return $"不是正方形({width}×{height})";
        }
        return width is < MinSide or > MaxSide ? $"边长 {width} 像素,不在 {MinSide}–{MaxSide} 之间" : null;
    }
}
