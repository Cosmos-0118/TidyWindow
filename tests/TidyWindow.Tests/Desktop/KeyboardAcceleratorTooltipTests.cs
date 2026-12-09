using System.Xml.Linq;
using Xunit;

namespace TidyWindow.Next.Tests;

// WinUI shows an automatic "Esc"-style tooltip above the pointer for any element that declares a
// KeyboardAccelerator unless KeyboardAcceleratorPlacementMode is Hidden on that element.
public sealed class KeyboardAcceleratorTooltipTests
{
    private static string Repository()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("The repository root was not found above the test output.");
    }

    [Fact]
    public void EveryElementDeclaringKeyboardAcceleratorsHidesTheAcceleratorTooltip()
    {
        var root = Path.Combine(Repository(), "src", "TidyWindow.Desktop");
        var files = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = new List<string>();
        var declaring = 0;
        foreach (var file in files)
            foreach (var holder in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName.EndsWith(".KeyboardAccelerators", StringComparison.Ordinal)))
            {
                declaring++;
                var owner = holder.Parent!;
                if ((string?)owner.Attribute("KeyboardAcceleratorPlacementMode") != "Hidden")
                    offenders.Add($"{Path.GetRelativePath(root, file)}: <{owner.Name.LocalName}{(owner.Attribute("{http://schemas.microsoft.com/winfx/2006/xaml}Name") is { } n ? " x:Name=" + n.Value : "")}>");
            }

        Assert.True(declaring > 0, "Expected at least one KeyboardAccelerators declaration (dialogs and the main window).");
        Assert.True(offenders.Count == 0, "These elements declare KeyboardAccelerators without KeyboardAcceleratorPlacementMode=\"Hidden\" (shows a stray tooltip above the pointer): " + string.Join("; ", offenders));
    }
}
