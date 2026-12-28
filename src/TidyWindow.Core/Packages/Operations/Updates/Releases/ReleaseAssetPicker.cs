using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>
/// Chooses the one file of a release that can replace the installed copy: the same kind of installer, the same processor, the same scope. A release lists files for other systems, other processors, portable copies and side products;
/// whatever contradicts the installed copy is left out, and when two files are still equally likely none is chosen. A wrong guess would put a second copy beside the first, so the release page is offered instead.
/// </summary>
public static partial class ReleaseAssetPicker
{
    // Matched on a name whose words are separated by single spaces.
    [GeneratedRegex(@"(?<= )(?:linux|mac|macos|osx|darwin|apple|android|ios|ubuntu|debian|fedora|freebsd|wasm|symbols?|pdbs?|debug|dbg|debuginfo|source|src|sdk|devel|tests?|docs?|checksums?|sbom|sig|asc|blockmap|delta|langpack|plugin|extension)(?= )")]
    private static partial Regex Foreign();

    [GeneratedRegex(" (?:setup|installer|install) ")]
    private static partial Regex Setup();

    [GeneratedRegex(" (?:portable|standalone|noinstall) ")]
    private static partial Regex Portable();

    [GeneratedRegex(" (?:arm64|aarch64|arm64ec|woa) ")]
    private static partial Regex Arm64();

    [GeneratedRegex(" (?:x64|amd64|x86 64|win64|64bit|64 bit|w64) ")]
    private static partial Regex X64();

    [GeneratedRegex(" (?:x86|i386|i486|i586|i686|ia32|win32|32bit|32 bit|w32) ")]
    private static partial Regex X86();

    [GeneratedRegex(" (?:arm|armv7|armhf|arm32|riscv64|ppc64le|s390x|mips64) ")]
    private static partial Regex OtherProcessor();

    [GeneratedRegex(" (?:user|peruser|per user|currentuser) ")]
    private static partial Regex User();

    [GeneratedRegex(" (?:system|machine|permachine|per machine|allusers|all users|admin) ")]
    private static partial Regex Machine();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Separators();

    [GeneratedRegex("^(?:v?[0-9]+[a-z]?|win|windows|pc|msvc|gnu|exe|bin|release|stable|bit|setup|installer|install|portable|standalone|noinstall|x64|amd64|x86|win64|win32|64bit|32bit|arm64|aarch64|i386|i686|ia32|user|peruser|system|machine|full|self|contained|selfcontained)$")]
    private static partial Regex Ordinary();

    /// <summary>How many words of a file's name are not the app's name, its version, the system, the processor or the kind of file: the flavour of a side edition ("Light", "Legacy", "WithPlugins").</summary>
    private static int Flavours(string words, string[] own) => words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(x => !Ordinary().IsMatch(x) && !own.Any(name => name.Contains(x, StringComparison.Ordinal)));

    /// <summary>The name in lower case with every run of separators turned into one space, and one space at each end, so a word is matched as a word.</summary>
    private static string Words(string name) => " " + Separators().Replace(name.ToLowerInvariant(), " ").Trim() + " ";

    private static string Letters(string text) => Separators().Replace(text.ToLowerInvariant(), "");

    /// <summary><c>x64</c>, <c>x86</c> or <c>arm64</c> when the name says so, <c>other</c> for a processor Windows does not run on, else null.</summary>
    public static string? ArchitectureOf(string name)
    {
        var words = Words(name);
        // "win32-x64" is 64-bit, and "x86_64" holds "x86": the more specific word wins.
        return Arm64().IsMatch(words) ? "arm64" : X64().IsMatch(words) ? "x64" : X86().IsMatch(words) ? "x86" : OtherProcessor().IsMatch(words) ? "other" : null;
    }

    /// <param name="architecture">The processor the installed program is built for.</param>
    /// <param name="names">What the app is called: its display name and its main program's file name.</param>
    /// <param name="perUser">Whether it is installed for this account only; null when that is not known.</param>
    public static ReleaseAsset? Pick(IReadOnlyList<ReleaseAsset> assets, InstalledForm form, string architecture, IReadOnlyList<string> names, bool? perUser)
    {
        if (form == InstalledForm.Unknown) return null;
        var own = names.Select(Letters).Where(x => x.Length >= 2).Distinct().ToArray();
        var ownWords = string.Concat(names.Select(Words));
        ReleaseAsset? chosen = null; var best = (Score: int.MinValue, Plain: int.MinValue); var tied = false;
        foreach (var asset in assets)
        {
            var extension = Path.GetExtension(asset.Name).ToLowerInvariant();
            var fits = form switch { InstalledForm.Msi => extension == ".msi", InstalledForm.Portable => extension is ".zip" or ".exe", _ => extension == ".exe" };
            if (!fits) continue;
            var words = Words(Path.GetFileNameWithoutExtension(asset.Name));
            // A word that is part of the app's own name ("SDK Manager", "Linux Reader") says nothing about the file.
            if (Foreign().Matches(words).Any(x => !ownWords.Contains(" " + x.Value + " ", StringComparison.Ordinal))) continue;
            var setup = Setup().IsMatch(words); var portable = Portable().IsMatch(words);
            if (form == InstalledForm.Portable ? setup : portable) continue;
            var processor = ArchitectureOf(asset.Name);
            if (processor is not null && processor != architecture) continue;
            var score = processor is not null ? 4 : 0;
            if (setup || portable) score += 2;
            // A zip is the whole folder; a bare program is only right when there is no zip.
            if (form == InstalledForm.Portable && extension == ".zip") score += 1;
            if (perUser is { } mine && (User().IsMatch(words), Machine().IsMatch(words)) is var (user, machine) && user != machine)
            {
                if (user != mine) continue;
                score += 1;
            }
            var letters = Letters(asset.Name);
            if (own.Any(x => letters.StartsWith(x, StringComparison.Ordinal))) score += 3;
            else if (own.Any(x => letters.Contains(x, StringComparison.Ordinal))) score += 2;
            // Between two files that fit equally well the plain edition is the usual one.
            var rank = (Score: score, Plain: -Flavours(words, own));
            if (rank.CompareTo(best) is var order && order > 0) { best = rank; chosen = asset; tied = false; }
            else if (order == 0) tied = true;
        }
        return tied ? null : chosen;
    }
}
