namespace TidyWindow.Next.Core;

/// <summary>
/// The verdict on a startup item in a few words, for a row and the first look at its details. The scan writes the full reason in English; this names the same reason in the
/// language on screen, so it goes by how the reason starts.
/// </summary>
public static class StartupReasons
{
    /// <summary>A few words for this reason, or null for one that is not known here. A test keeps every reason the scan can give known.</summary>
    public static string? Brief(string reason)
    {
        bool Is(string start) => reason.StartsWith(start, StringComparison.Ordinal);
        return reason switch
        {
            // Why it cannot be turned off.
            _ when Is("A core Windows sign-in setting") => L.Get("startup.brief.sign_in"),
            _ when Is("Your organization controls") => L.Get("startup.brief.organization"),
            _ when Is("Part of Windows.") => L.Get("startup.brief.windows"),
            _ when Is("Installed in the Windows folder") => L.Get("startup.brief.driver"),
            _ when Is("Security software.") => L.Get("startup.brief.security"),
            _ when Is("A Microsoft service.") => L.Get("startup.brief.microsoft"),
            _ when Is("Other services depend") => L.Get("startup.brief.needed"),
            _ when Is("Not the usual value.") => L.Get("startup.brief.unusual"),
            // What to look into first.
            StartupGuard.FalseSecurityReason => L.Get("startup.brief.false_security"),
            StartupGuard.FalseMicrosoftReason => L.Get("startup.brief.false_microsoft"),
            StartupGuard.UnusualTaskReason => L.Get("startup.brief.unusual_task"),
            StartupGuard.ScratchFolderReason => L.Get("startup.brief.scratch"),
            StartupGuard.ScriptReason => L.Get("startup.brief.script"),
            _ when Is("Runs with full system rights") => L.Get("startup.brief.full_rights"),
            _ when Is("Listed under the Policies") => L.Get("startup.brief.policies"),
            _ when Is("Replaces the Windows desktop") => L.Get("startup.brief.replaces_desktop"),
            _ when Is("Replaces the sign-in program") => L.Get("startup.brief.replaces_sign_in"),
            _ when Is("Runs a command every time") => L.Get("startup.brief.auto_run"),
            _ when Is("Starts a program every time") => L.Get("startup.brief.hidden_setting"),
            // What turning it off changes.
            _ when Is("A background service.") => L.Get("startup.brief.on_demand"),
            _ when Is("Supports your hardware") => L.Get("startup.brief.hardware"),
            _ when Is("The file this points to is gone") => L.Get("startup.brief.missing"),
            _ when Is("Keeps an app up to date") => L.Get("startup.brief.updater"),
            StartupGuard.OrdinaryReason => L.Get("startup.line_open_yourself"),
            // Items Windows has no switch for.
            _ when Is("Starts when someone signs in, from the list") => L.Get("startup.brief.server_list"),
            _ when Is("Runs once at your next sign-in") => L.Get("startup.brief.once"),
            _ => null
        };
    }
}
