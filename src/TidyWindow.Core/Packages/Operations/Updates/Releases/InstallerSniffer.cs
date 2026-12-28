using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>What a downloaded file (or an uninstaller on disk) really is.</summary>
public enum InstallerEngine { Unknown, Inno, Nsis, Burn, Msi, Zip }

/// <summary>Tells which installer built a file from the file's own bytes: a file name proves nothing, and each kind of installer has different silent switches.</summary>
public static class InstallerSniffer
{
    // The marks sit in the program's own part and at the very start of what is appended to it, a few megabytes in at most.
    private const int Window = 12 * 1024 * 1024;

    private static readonly byte[] NsisMark = [0xEF, 0xBE, 0xAD, 0xDE, .. "NullsoftInst"u8];
    private static readonly byte[] InnoWide = Encoding.Unicode.GetBytes("Inno Setup");
    private static readonly byte[] InnoNarrow = [.. "Inno Setup Setup Data ("u8];
    private static readonly byte[] BurnSection = [.. ".wixburn"u8];
    private static readonly byte[] MsiMark = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static InstallerEngine Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[(int)Math.Min(stream.Length, Window)];
            stream.ReadExactly(buffer);
            return Read(buffer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return InstallerEngine.Unknown; }
    }

    internal static InstallerEngine Read(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(MsiMark)) return InstallerEngine.Msi;
        if (head.StartsWith("PK\u0003\u0004"u8)) return InstallerEngine.Zip;
        if (!head.StartsWith("MZ"u8)) return InstallerEngine.Unknown;
        // The section table is at the start of the program; the same letters anywhere else would prove nothing.
        if (head[..Math.Min(head.Length, 4096)].IndexOf(BurnSection) >= 0) return InstallerEngine.Burn;
        if (head.IndexOf(NsisMark) >= 0) return InstallerEngine.Nsis;
        return head.IndexOf(InnoWide) >= 0 || head.IndexOf(InnoNarrow) >= 0 ? InstallerEngine.Inno : InstallerEngine.Unknown;
    }
}
