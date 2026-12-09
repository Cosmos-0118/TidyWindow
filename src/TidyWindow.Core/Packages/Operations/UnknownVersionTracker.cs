namespace TidyWindow.Next.Core;

/// <summary>
/// Remembers which version an app with no readable installed version was last updated to. WinGet cannot compare against "Unknown", so it lists the same update again after every
/// run, and an installer that never writes a version keeps it that way: without this, the person would be offered version V, install it, and be offered V again, for good.
/// It reuses <see cref="SkippedUpdates"/>'s storage; the entries mean "this version was already applied", not "this version failed".
/// </summary>
public sealed class UnknownVersionTracker(string? path = null)
{
    private readonly SkippedUpdates store = new(path);

    /// <summary>Notes that <paramref name="version"/> was applied to <paramref name="app"/>.</summary>
    public void Record(ManagedPackage app, string version) => store.Skip(app, version);

    /// <summary>True when this exact version was already applied to an app whose own version is still unknown, so offering it again would be a loop.</summary>
    public bool WasApplied(ManagedPackage app, string version) => store.IsSkipped(app, version);
}
