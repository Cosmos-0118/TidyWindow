using System.Text.RegularExpressions;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed partial class HoverStateTests
{
    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "TidyWindow.slnx"))) return folder.FullName;
        throw new InvalidOperationException("The repository root was not found above the tests.");
    }

    /// <summary>
    /// An element that fades through an implicit transition must not get its value from a visual state's setter: once the fade has finished, WinUI does
    /// not take the setter back, and a card the pointer rested on stays lit after it has left. A storyboard in every state does the same fade and ends it.
    /// </summary>
    [Fact]
    public void NoHighlightIsLeftBehindByAFade()
    {
        var bad = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), "src"), "*.xaml", SearchOption.AllDirectories).Where(x => !Build().IsMatch(x)))
            foreach (Match template in Template().Matches(File.ReadAllText(file)))
                foreach (Match part in Fading().Matches(template.Value))
                    if (template.Value.Contains($"Setter Target=\"{part.Groups[1].Value}.{part.Groups[2].Value}\"", StringComparison.Ordinal))
                        bad.Add($"{Path.GetFileName(file)}: {part.Groups[1].Value}.{part.Groups[2].Value}");
        Assert.Empty(bad);
    }

    [GeneratedRegex(@"[\\/](?:obj|bin)[\\/]")]
    private static partial Regex Build();
    [GeneratedRegex("<ControlTemplate.*?</ControlTemplate>", RegexOptions.Singleline)]
    private static partial Regex Template();
    [GeneratedRegex("""x:Name="(\w+)"[^>]*>\s*<\w+\.(Opacity|Background|Translation|Scale|Rotation)Transition>""")]
    private static partial Regex Fading();
}
