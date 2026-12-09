namespace TidyWindow.Next.Core;

/// <summary>A Microsoft Store (MSIX/Appx) package installed for the current user, as Windows' package manager reports it.</summary>
/// <param name="Name">The package name (<c>Microsoft.WindowsNotepad</c>).</param>
/// <param name="DisplayName">What the Start menu shows, or the package name when the manifest has none.</param>
/// <param name="StoreSigned">Signed by the Store: a sideloaded or developer package is never Store-updated.</param>
/// <param name="SystemSigned">Part of Windows itself.</param>
public sealed record AppxPackageInfo(string Name, string DisplayName, string Publisher, string FamilyName, string FullName, string Version,
    bool StoreSigned, bool SystemSigned, string? InstallLocation = null, string? Logo = null)
{
    /// <summary>The id the Installed page uses for a Store app, the same shape WinGet lists (<c>MSIX\Name_1.0.0.0_x64__publisherid</c>).</summary>
    public string Id => @"MSIX\" + FullName;
}

/// <summary>
/// The Store apps installed for this user, read without starting PowerShell. The desktop app implements it with Windows' own package manager API (about 15 ms in process);
/// <c>TidyWindow.Core</c> only knows the shape, so it stays free of Windows-runtime references and tests can supply a list.
/// Implementations must not throw for an unreadable list: they return what they could read.
/// </summary>
public interface IAppxInventory
{
    IReadOnlyList<AppxPackageInfo> Read();
}
