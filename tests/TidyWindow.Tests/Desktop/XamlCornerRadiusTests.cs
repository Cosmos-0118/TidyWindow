using System.Globalization;
using System.Xml.Linq;
using Xunit;

namespace TidyWindow.Next.Tests;

// Unlike CSS border-radius, WinUI 3 clamps each corner's horizontal and vertical radius independently to
// width/2 and height/2. A CSS-style CornerRadius="999" (or any radius larger than half the element's height)
// turns a wide chip or floating bar into a warped oval/football instead of a clean rounded rectangle or pill.
public sealed class XamlCornerRadiusTests
{
    private static string Repository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("The repository root was not found above the test output.");
    }

    [Fact]
    public void NoXamlElementUsesOversizedCssStyleCornerRadius()
    {
        var root = Path.Combine(Repository(), "src", "TidyWindow.Desktop");
        var files = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = new List<string>();
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file);
            foreach (var element in XDocument.Load(file).Descendants())
            {
                var raw = (string?)element.Attribute("CornerRadius");
                if (raw is null && element.Name.LocalName == "Setter" && (string?)element.Attribute("Property") == "CornerRadius")
                    raw = (string?)element.Attribute("Value");
                if (raw is null) continue;

                var max = MaxRadius(raw);
                if (max is null) continue;

                // Anything above 24px (e.g. CSS 999) is a bug in WinUI 3; fixed-height elements must never exceed Height / 2.
                if (max > 24)
                    offenders.Add($"{rel}: <{element.Name.LocalName}> CornerRadius=\"{raw}\"");
                else if (double.TryParse((string?)element.Attribute("Height"), NumberStyles.Float, CultureInfo.InvariantCulture, out var height) && height > 0 && max > height / 2 + 0.01)
                    offenders.Add($"{rel}: <{element.Name.LocalName}> CornerRadius=\"{raw}\" exceeds Height/2 ({height / 2:0.#})");
            }
        }

        Assert.True(offenders.Count == 0, "WinUI 3 warps oversized CornerRadius values into ovals: " + string.Join("; ", offenders));
    }

    private static double? MaxRadius(string raw)
    {
        double? max = null;
        foreach (var part in raw.Split(','))
            if (double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                max = max is null ? value : Math.Max(max.Value, value);
        return max;
    }
}
