using System.Text.RegularExpressions;
using Xunit;

namespace TidyWindow.Next.Tests;

// A plain CancellationTokenSource (no timer, no linked token, no WaitHandle) owns nothing that needs disposing, and Cancel() already runs and
// clears its callbacks. Disposing it makes every later .Token read throw ObjectDisposedException, which a continuation that resumes after the
// view model was disposed (during shutdown) then hits.
public sealed partial class LifetimeCancellationSourceTests
{
    private static string Repository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("The repository root was not found above the test output.");
    }

    [GeneratedRegex(@"\b(lifetime|cancel)\s*\.\s*Dispose\s*\(")]
    private static partial Regex PlainLifetimeDispose();

    [Fact]
    public void NoDesktopFileDisposesAPlainLifetimeCancellationSource()
    {
        var root = Path.Combine(Repository(), "src", "TidyWindow.Desktop");
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var code = lines[i].Split("//")[0];
                if (PlainLifetimeDispose().IsMatch(code)) offenders.Add($"{Path.GetRelativePath(root, file)}:{i + 1}");
            }
        }

        Assert.True(offenders.Count == 0, "These lines dispose a plain lifetime CancellationTokenSource; call Cancel() only, so a late .Token read cannot throw ObjectDisposedException: " + string.Join("; ", offenders));
    }
}
