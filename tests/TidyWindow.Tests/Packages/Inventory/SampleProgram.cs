namespace TidyWindow.Next.Tests;

/// <summary>A real signed Windows program to copy around in tests. Notepad is an app-execution alias on newer Windows builds and is not always in System32, so fall back to ordinary
/// programs that always are. Never cmd, powershell or the like: the classifier treats those as helpers on purpose.</summary>
internal static class SampleProgram
{
    public static string Path { get; } = Find();

    private static string Find()
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string[] candidates =
        [
            System.IO.Path.Combine(system, "notepad.exe"), System.IO.Path.Combine(windows, "notepad.exe"),
            System.IO.Path.Combine(windows, "regedit.exe"), System.IO.Path.Combine(windows, "explorer.exe"),
            System.IO.Path.Combine(system, "taskmgr.exe"), System.IO.Path.Combine(system, "mstsc.exe"), System.IO.Path.Combine(system, "winver.exe")
        ];
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;
        throw new FileNotFoundException("No sample Windows program was found to use in this test.", candidates[0]);
    }
}
