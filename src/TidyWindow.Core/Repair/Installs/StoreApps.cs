using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

/// <summary>An app of the Microsoft Store's kind (MSIX) that has lost program files, or has broken ones.</summary>
/// <param name="FullName">What Windows calls this very version of it: Name_Version_Architecture_Resource_PublisherId.</param>
public sealed record BrokenStoreApp(string FullName, string Title, IReadOnlyList<string> Missing, IReadOnlyList<string> Damaged)
{
    /// <summary>The app whatever its version: Name_PublisherId.</summary>
    public string Family => FullName.Split('_') is [var name, .., var publisher] ? $"{name}_{publisher}" : FullName;
}

/// <summary>
/// Whether the Store-style apps of this account are whole. Each package brings a list of its files with their sizes and checksums (AppxBlockMap.xml), so nothing has to be guessed.
/// Windows itself does not look: an app whose program was deleted is still "Ok" to it, registering it again succeeds, and installing it again changes nothing, unless Windows is first told
/// that the package is damaged. That takes administrator rights; after it, installing the app the ordinary way brings the files back and keeps the app's data.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class StoreApps
{
    private const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private static readonly ConcurrentDictionary<string, IReadOnlyList<(string Name, long Size)>> Known = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9.\-]{3,50}_\d+(?:\.\d+){1,3}_[A-Za-z0-9]+_[A-Za-z0-9.\-]*_[a-z0-9]{13}$")]
    private static partial Regex Package();

    /// <summary>The apps of this account with a program or library file missing, of the wrong size, or changed. Only what lives in Windows' own folder for them is judged: an app under development runs from anywhere.</summary>
    public static IReadOnlyList<BrokenStoreApp> Broken(int workers)
    {
        var apps = new List<(string Full, string Folder, string Title)>();
        try
        {
            using var list = Registry.CurrentUser.OpenSubKey(Packages);
            foreach (var full in list?.GetSubKeyNames() ?? [])
            {
                using var key = list!.OpenSubKey(full);
                if (key?.GetValue("PackageRootFolder") is string folder && folder.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && Package().IsMatch(full)) apps.Add((full, folder, key.GetValue("DisplayName") as string ?? ""));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return []; }
        return [.. apps.AsParallel().AsOrdered().WithDegreeOfParallelism(workers).Select(x => Look(x.Folder) is { } loss ? new BrokenStoreApp(x.Full, TitleOf(x.Full, x.Title), loss.Missing, loss.Damaged) : null).OfType<BrokenStoreApp>()];
    }

    /// <summary>Whether this package, in Windows' own folder for them, is broken: what the administrator helper asks for itself before it touches one.</summary>
    public static bool IsBroken(string fullName) =>
        Package().IsMatch(fullName) && Look(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", fullName)) is not null;

    internal static Loss? Look(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        try
        {
            var map = Path.Combine(folder, "AppxBlockMap.xml");
            // A game that Windows brings in piece by piece is listed whole from the start.
            if (File.Exists(Path.Combine(folder, "AppxMetadata", "ContentGroupMap.xml")) || File.Exists(Path.Combine(folder, "AppxContentGroupMap.xml"))) return null;
            // A package never changes: a new version is another folder.
            if (!Known.TryGetValue(folder, out var files)) Known[folder] = files = Programs(map);
            List<string> missing = [], damaged = [];
            foreach (var (name, size) in files)
            {
                var file = new FileInfo(Path.Combine(folder, name));
                if (file.Exists)
                {
                    if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0) continue;
                    if (file.Length != size || (file.LastWriteTimeUtc > file.CreationTimeUtc.AddMinutes(10) && Changed(map, name, file.FullName))) damaged.Add(file.FullName);
                }
                else if (Gone(file.FullName)) missing.Add(file.FullName);
            }
            return missing.Count + damaged.Count == 0 ? null : new(missing, damaged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException) { return null; }
    }

    /// <summary>"Exists" also says no when Windows will not answer; only its own "not found" counts.</summary>
    private static bool Gone(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static readonly XmlReaderSettings Plain = new() { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true };

    /// <summary>
    /// The program files the list names. Nearly all of a list is checksums, megabytes of them in a big app, and reading it as XML takes ten times as long as looking for the few lines that matter.
    /// </summary>
    internal static IReadOnlyList<(string Name, long Size)> Programs(string map)
    {
        var found = new List<(string, long)>();
        ReadOnlySpan<byte> text = File.ReadAllBytes(map);
        while (text.IndexOf("<File "u8) is >= 0 and var start)
        {
            text = text[start..];
            var end = text.IndexOf((byte)'>');
            if (end < 0) break;
            var (name, size) = (Attribute(text[..end], " Name=\""u8), Attribute(text[..end], " Size=\""u8));
            text = text[end..];
            if ((name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) && long.TryParse(size, out var length) && !name.Contains("..", StringComparison.Ordinal)) found.Add((name, length));
        }
        return found;
    }

    private static string Attribute(ReadOnlySpan<byte> element, ReadOnlySpan<byte> name)
    {
        var at = element.IndexOf(name);
        if (at < 0) return "";
        var value = element[(at + name.Length)..];
        var end = value.IndexOf((byte)'"');
        return end < 0 ? "" : System.Net.WebUtility.HtmlDecode(System.Text.Encoding.UTF8.GetString(value[..end]));
    }

    /// <summary>Holds a file against the checksums the package lists for it, one for every 64 KB.</summary>
    private static bool Changed(string map, string name, string path)
    {
        using var reader = XmlReader.Create(map, Plain);
        if (!reader.ReadToFollowing("BlockMap") || reader.GetAttribute("HashMethod")?.EndsWith("sha256", StringComparison.OrdinalIgnoreCase) != true) return false;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "File" || reader.GetAttribute("Name") != name || reader.IsEmptyElement) continue;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var block = new byte[65536];
            while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "File"))
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Block") continue;
                var read = stream.ReadAtLeast(block, block.Length, throwOnEndOfStream: false);
                if (reader.GetAttribute("Hash") is { } hash && hash != Convert.ToBase64String(SHA256.HashData(block.AsSpan(0, read)))) return true;
            }
            return false;
        }
        return false;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, [Out] char[] output, uint size, IntPtr reserved);

    /// <summary>The name people see. A package may only say where in its own translations that is.</summary>
    private static string TitleOf(string full, string title)
    {
        var name = full.Split('_')[0];
        if (title.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
        {
            var key = title["ms-resource:".Length..];
            var buffer = new char[512];
            foreach (var place in key.StartsWith('/') ? new[] { $"ms-resource:{key}" } : [$"ms-resource://{name}/resources/{key}", $"ms-resource://{name}/{key}"])
                if (SHLoadIndirectString($"@{{{full}?{place}}}", buffer, (uint)buffer.Length, IntPtr.Zero) == 0 && new string(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0'))) is { Length: > 0 } text) return text;
            return name;
        }
        return title.Length == 0 || title[0] == '@' ? name : title;
    }

    /// <summary>Tells Windows that a package is damaged (or, when it could not be repaired after that, that it is as it was). Windows has no program for this, only an interface that its own PowerShell can call.</summary>
    public static RunResult Mark(string fullName, bool damaged, CancellationToken cancellationToken)
    {
        if (!Package().IsMatch(fullName)) return new(87, "That is not the name of an app package.");
        var script = "$ErrorActionPreference='Stop';[void][Windows.Management.Deployment.PackageManager,Windows.Management.Deployment,ContentType=WindowsRuntime];[void][Windows.Management.Deployment.PackageStatus,Windows.Management.Deployment,ContentType=WindowsRuntime];"
            + $"(New-Object Windows.Management.Deployment.PackageManager).{(damaged ? "SetPackageStatus" : "ClearPackageStatus")}('{fullName}',[Windows.Management.Deployment.PackageStatus]::Modified)";
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(ElevatedProgram.WindowsPowerShell) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(argument);
            // A module path from PowerShell 7 keeps Windows PowerShell from loading its own parts.
            start.Environment.Remove("PSModulePath");
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return new(1, "Windows PowerShell could not be started.");
            var said = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var stop = cancellationToken.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
            if (!process.WaitForExit(TimeSpan.FromMinutes(1))) { process.Kill(true); return new(1460, "Windows did not answer in time."); }
            return new(process.ExitCode, process.ExitCode == 0 ? "" : "Windows would not mark the app as damaged.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return new(1, ex.Message); }
    }
}
