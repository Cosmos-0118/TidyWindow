namespace TidyWindow.Next.Core;

public enum UnstickGroup { Desktop, Input, Network, Hardware }

/// <summary>
/// One quick action. The text says when to use it, what it does and what the person will notice, so nothing is a surprise.
/// <paramref name="Targets"/> are the programs it closes, used to show whether the thing it fixes is running right now.
/// <paramref name="FixId"/> is set for an action that restarts a Windows service. It runs the fix of that id from the Fixes catalog, so it needs
/// administrator permission and can only do what that reviewed fix does.
/// </summary>
public sealed record UnstickAction(
    string Id, UnstickGroup Group, string Name, string Button, string Glyph,
    string When, string Does, string Notice, string Speed,
    IReadOnlyList<string> Targets,
    string? FixId = null)
{
    public bool Admin => FixId is not null;
    /// <summary>The symptom in one short sentence, for the row itself. <see cref="When"/> says it in full.</summary>
    public string WhenBrief { get; init; } = "";
    /// <summary>Finishes "You will see ...".</summary>
    public string NoticeBrief { get; init; } = "";
}

/// <summary>
/// The actions on the Unstick page. Each runs at once, takes a couple of seconds and resets nothing. All but the Hardware group run as the
/// current user and never ask for administrator permission. Anything slower or heavier belongs in Fixes, which runs in the queue.
/// </summary>
public static class UnstickCatalog
{
    private static readonly string[] None = [];

    public static IReadOnlyList<UnstickAction> All { get; } =
    [
        new("restart-explorer", UnstickGroup.Desktop, "Restart File Explorer", "Restart", "E7C4",
            "The taskbar is frozen or will not respond, tray icons are missing, or taskbar previews are stuck.",
            "Closes File Explorer (explorer.exe) for your account and lets Windows start it again.",
            "The taskbar disappears for about two seconds and open folder windows close. Your other apps stay open.",
            "About 2 seconds", ["explorer"])
        {
            WhenBrief = "The taskbar or tray icons are stuck or missing", NoticeBrief = "the taskbar blink and open folders close"
        },
        new("restart-start-menu", UnstickGroup.Desktop, "Restart Start and taskbar flyouts", "Restart", "E8FC",
            "Start does nothing when you click it, or Quick Settings, the calendar and the volume and Wi-Fi pop-ups will not open.",
            "Closes StartMenuExperienceHost.exe and ShellExperienceHost.exe for your account. Windows starts fresh ones.",
            "Nothing else changes. Open folder windows and the taskbar stay as they are.",
            "Under 1 second", ["StartMenuExperienceHost", "ShellExperienceHost"])
        {
            WhenBrief = "Start or the taskbar pop-ups will not open", NoticeBrief = "no change to your windows or taskbar"
        },
        new("restart-search-ui", UnstickGroup.Desktop, "Restart Windows search", "Restart", "E721",
            "The search box opens blank or black, spins forever, or ignores what you type, even though searching itself works.",
            "Closes SearchHost.exe (SearchApp.exe and SearchUI.exe on older Windows) for your account. Windows starts it again.",
            "Nothing changes. The search index is not touched or rebuilt.",
            "Under 1 second", ["SearchHost", "SearchApp", "SearchUI"])
        {
            WhenBrief = "The search box is blank, spinning or ignoring typing", NoticeBrief = "no change, and the search index is kept"
        },
        new("refresh-display", UnstickGroup.Desktop, "Refresh the display", "Refresh", "E7F4",
            "An app window is black or blank, the screen flickers after sleep or a full-screen game, or a monitor will not redraw.",
            "Presses Win+Ctrl+Shift+B for you, which asks the Desktop Window Manager to start a fresh picture of the desktop.",
            "The screen blinks once and Windows plays a short beep. No windows close.",
            "About 1 second", None)
        {
            WhenBrief = "A window or monitor is black or will not redraw", NoticeBrief = "one screen blink and a short beep"
        },
        new("unstick-previews", UnstickGroup.Desktop, "Unstick folder previews", "Unstick", "E8B9",
            "A folder of photos, videos or PDFs shows a green bar that never finishes, or a file cannot be moved or deleted because it is open in COM Surrogate or Preview Host.",
            "Closes prevhost.exe and only the dllhost.exe that makes thumbnails (the one started with {AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}). Other dllhost.exe programs are left alone.",
            "The locked file is released and thumbnails load again. File Explorer stays open.",
            "Under 1 second", ["prevhost"])
        {
            WhenBrief = "Folder previews never finish or a file stays locked", NoticeBrief = "thumbnails load again"
        },
        new("refresh-associations", UnstickGroup.Desktop, "Refresh icons and variables", "Refresh", "E72C",
            "Icons did not update after you changed a default app, or you changed an environment variable or PATH and want running programs to notice.",
            "Tells Windows that file associations changed (SHChangeNotify) and that the environment changed (WM_SETTINGCHANGE).",
            "Icons may flicker once. Nothing closes.",
            "Under 1 second", None)
        {
            WhenBrief = "Icons or PATH changes have not taken effect", NoticeBrief = "possibly one icon flicker"
        },

        new("unstick-input", UnstickGroup.Input, "Unstick the emoji panel and typing", "Unstick", "E765",
            "Win+. , Win+V or Win+H leaves a frozen pop-up that blocks clicks, or you cannot type into Start, Search or Settings.",
            "Closes TextInputHost.exe and TabTip.exe for your account, and starts ctfmon.exe if it is not running.",
            "A frozen panel disappears at once and typing comes back.",
            "Under 1 second", ["TextInputHost", "TabTip"])
        {
            WhenBrief = "A frozen emoji or clipboard panel blocks typing", NoticeBrief = "the frozen panel disappear and typing return"
        },
        new("restart-clipboard", UnstickGroup.Input, "Restart the clipboard", "Restart", "E8C8",
            "Copy and paste stop working, apps hang when you copy, Win+V stops recording, or copying between Remote Desktop and this PC fails.",
            "Checks that the clipboard is free, closes TextInputHost.exe (which draws Win+V), restarts rdpclip.exe if it is running, and restarts your Clipboard User Service by closing its own svchost.exe.",
            "Pinned Win+V items stay. Unpinned history may reset.",
            "About 3 seconds", ["rdpclip"])
        {
            WhenBrief = "Copy and paste or clipboard history stop working", NoticeBrief = "unpinned clipboard history possibly reset"
        },
        new("unstick-snipping", UnstickGroup.Input, "Unstick screenshots", "Unstick", "E7C3",
            "Win+Shift+S or Print Screen works once, then stops dimming the screen or never shows the screenshot.",
            "Closes ScreenClippingHost.exe and SnippingTool.exe for your account.",
            "An open Snipping Tool window closes. The next Win+Shift+S works.",
            "Under 1 second", ["ScreenClippingHost", "SnippingTool"])
        {
            WhenBrief = "Screenshot shortcuts stop working after one use", NoticeBrief = "any open Snipping Tool window close"
        },
        new("restart-notifications", UnstickGroup.Input, "Restart notifications", "Restart", "E7E7",
            "Pop-up notifications stopped appearing, or apps freeze for a few seconds whenever they try to show one.",
            "Stops and starts your Windows Push Notifications User Service (WpnUserService). Windows allows a signed-in user to do this.",
            "A notification on screen closes. New ones appear normally.",
            "About 1 second", None)
        {
            WhenBrief = "Pop-up notifications stop or make apps freeze", NoticeBrief = "any notification on screen close"
        },
        new("unstick-media", UnstickGroup.Input, "Unstick media keys", "Unstick", "E8D6",
            "Play, Pause and Next keys stop controlling your music or video, or Quick Settings keeps showing a tab you closed.",
            "Restarts your Now Playing Session Manager (NPSMSvc) by closing its own svchost.exe, which Windows starts again.",
            "Old media cards disappear. Players show up again when they next play.",
            "About 3 seconds", None)
        {
            WhenBrief = "Media keys stop working or closed tabs linger", NoticeBrief = "old media cards disappear until replayed"
        },
        new("restart-widgets", UnstickGroup.Input, "Restart Widgets", "Restart", "E71D",
            "The Widgets board opens blank or stays stuck on screen, or Widgets.exe is using a lot of memory or processor time.",
            "Closes Widgets.exe and WidgetService.exe for your account. Windows starts them when you next open Widgets.",
            "Nothing else changes.",
            "Under 1 second", ["Widgets", "WidgetService"])
        {
            WhenBrief = "Widgets are blank, stuck or using lots of resources", NoticeBrief = "no change to anything else"
        },
        new("clear-sign-in", UnstickGroup.Input, "Clear stuck sign-in prompts", "Clear", "E8D7",
            "A Windows Hello, passkey or work or school sign-in says a remote procedure call is already in progress, or its window never appears.",
            "Closes CredentialUIBroker.exe and Microsoft.AAD.BrokerPlugin.exe for your account. Windows starts them on the next sign-in.",
            "A sign-in prompt that is open closes. Start it again afterwards.",
            "Under 1 second", ["CredentialUIBroker", "Microsoft.AAD.BrokerPlugin"])
        {
            WhenBrief = "A Windows Hello, passkey or work sign-in is stuck", NoticeBrief = "any open sign-in prompt close"
        },

        new("flush-dns", UnstickGroup.Network, "Flush the DNS cache", "Flush", "E774",
            "A website will not load or opens an old address after you changed Wi-Fi or turned a VPN on or off, while other sites work.",
            "Asks the DNS Client service to forget its cached addresses. This needs no administrator permission, unlike ipconfig /flushdns on current Windows.",
            "Nothing visible. Downloads and connections carry on.",
            "Under 1 second", None)
        {
            WhenBrief = "A website will not load or shows an old address", NoticeBrief = "no change, and downloads carry on"
        },
        new("restart-wsl", UnstickGroup.Network, "Restart WSL", "Restart", "E756",
            "vmmemWSL is holding gigabytes of memory, a Linux terminal will not open, or localhost ports stopped forwarding.",
            "Runs wsl.exe --shutdown. Only shown when WSL is installed.",
            "Linux distributions and containers running in WSL stop. The next terminal starts a fresh one.",
            "About 2 seconds", ["wslservice", "vmmemWSL"])
        {
            WhenBrief = "WSL uses too much memory, hangs or loses ports", NoticeBrief = "running Linux distributions and containers stop"
        },

        new("restart-audio", UnstickGroup.Hardware, "Restart sound", "Restart", "E767",
            "There is no sound, it crackles, or a speaker or headset that worked has disappeared from the list.",
            "Stops and starts the Windows Audio and Windows Audio Endpoint Builder services.",
            "Sound stops for a few seconds. Apps that were playing audio may need to be reopened.",
            "A few seconds", [], "restart-audio")
        {
            WhenBrief = "Sound is missing, crackling or a device vanished", NoticeBrief = "sound stop briefly, and some apps may need reopening"
        },
        new("restart-bluetooth", UnstickGroup.Hardware, "Restart Bluetooth", "Restart", "E702",
            "Headphones, a mouse or a keyboard shows as connected but does nothing, or will not pair.",
            "Stops and starts the Bluetooth Support service (bthserv).",
            "Bluetooth devices drop for a moment and reconnect by themselves. Nothing is unpaired.",
            "A few seconds", [], "restart-bluetooth")
        {
            WhenBrief = "A Bluetooth device does nothing or will not pair", NoticeBrief = "Bluetooth devices drop briefly and reconnect"
        },
        new("restart-camera", UnstickGroup.Hardware, "Restart the camera", "Restart", "E722",
            "The webcam says it is in use by another app, or no camera is found, often after a video call ended badly.",
            "Stops and starts the Windows Camera Frame Server, then asks Windows to look for hardware changes.",
            "An app using the camera loses it and may need to be reopened.",
            "A few seconds", [], "restart-camera")
        {
            WhenBrief = "The camera is missing or says it is in use", NoticeBrief = "apps using the camera lose it, maybe until reopened"
        },
        new("clear-print-queue", UnstickGroup.Hardware, "Clear stuck print jobs", "Clear", "E749",
            "A printer says Printing or Deleting forever, or a document cannot be cancelled.",
            "Stops the print service, empties the print queue folder and starts the service again. Printers and drivers are not touched.",
            "Every waiting print job is cancelled.",
            "A few seconds", [], "fix-printing")
        {
            WhenBrief = "A print job is stuck or will not cancel", NoticeBrief = "every waiting print job cancelled"
        },
        new("rescan-hardware", UnstickGroup.Hardware, "Rescan hardware", "Rescan", "E772",
            "A USB drive, dock or monitor was plugged in but does not show up.",
            "Asks Windows to look for hardware changes with pnputil /scan-devices, like Scan in Device Manager.",
            "Devices Windows finds are set up as usual. Nothing is removed.",
            "A few seconds", [], "rescan-devices")
        {
            WhenBrief = "A plugged-in drive, dock or monitor is missing", NoticeBrief = "found devices set up, with nothing removed"
        }
    ];

    public static UnstickAction? Find(string id) => All.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
}

public readonly record struct EndResult(int Ended, int Denied)
{
    public static EndResult operator +(EndResult a, EndResult b) => new(a.Ended + b.Ended, a.Denied + b.Denied);
}

public enum UserServiceOutcome { NotFound, Restarted, Denied }

/// <summary>What the actions need from Windows, so the logic can be checked without closing anything on a real PC.</summary>
public interface IUnstickSystem
{
    /// <summary>Closes programs with these names that belong to this user's session. <paramref name="commandLine"/> narrows it to ones started with that text.</summary>
    EndResult End(IReadOnlyList<string> programs, string? commandLine = null);
    bool Running(IReadOnlyList<string> programs);
    /// <summary>The names (without .exe) of every program running in this session, from one look, or null when the system can only answer for one program at a time.</summary>
    ISet<string>? RunningInSession() => null;
    /// <summary>Starts a program from the Windows folder. False when it could not start.</summary>
    bool Start(string file);
    bool HasProgram(string file);
    /// <summary>True when TidyWindow itself runs as administrator. A program it starts then runs that way too, for the rest of the session, so the runner starts none.</summary>
    bool Elevated { get; }
    Task RestartExplorerAsync();
    void RefreshDisplay();
    void RefreshAssociations();
    /// <summary>Null when the clipboard is free; otherwise the name of whoever is holding it.</summary>
    string? CheckClipboard();
    bool FlushDns();
    /// <summary>Stops and starts a per-user service such as WpnUserService.</summary>
    UserServiceOutcome RestartUserService(string name);
    /// <summary>Restarts a per-user service by closing the process that only it runs in; Windows starts it again.</summary>
    UserServiceOutcome RestartServiceHost(string name);
    /// <summary>Runs a program from the Windows folder and returns its exit code, or -1 if it did not finish in time.</summary>
    Task<int> RunAsync(string file, string arguments, TimeSpan timeout, CancellationToken token);
}

/// <summary>Runs one fix from the Fixes catalog right away, with no output shown. Asks for administrator permission when the fix needs it.</summary>
public delegate Task<PackageActionResult> UnstickFix(FixRun run, IProgress<CommandOutput> progress, CancellationToken token);

/// <summary>Runs one action and says in plain words what happened.</summary>
public sealed class UnstickRunner(IUnstickSystem system, UnstickFix? fixes = null)
{
    /// <summary>The CLSID the thumbnail host dllhost.exe is started with.</summary>
    public const string ThumbnailHost = "{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}";

    public bool Available(UnstickAction action) => action.Id == "restart-wsl" ? system.HasProgram("wsl.exe") : !action.Admin || fixes is not null;

    /// <summary>True when something this action closes is running now. Always false for an action that closes nothing.</summary>
    public bool IsActive(UnstickAction action) => action.Targets.Count > 0 && system.Running(action.Targets);

    /// <summary>Whether each action is active, from one look at what is running when the system can give it, instead of one look per action.</summary>
    public IReadOnlyList<bool> ActiveStates(IReadOnlyList<UnstickAction> actions)
    {
        if (system.RunningInSession() is not { } running) return [.. actions.Select(IsActive)];
        return [.. actions.Select(x => x.Targets.Count > 0 && x.Targets.Any(t => running.Contains(ProcessSnapshot.ProgramName(t))))];
    }

    /// <summary>
    /// Runs the action. The result's Detail lists, in order, each thing done to Windows (what was closed, started or asked for, and how it
    /// came out), so the Logs page can say exactly what happened and not only that it did.
    /// </summary>
    public async Task<ActionResult> RunAsync(string id, CancellationToken token = default)
    {
        if (UnstickCatalog.Find(id) is not { } action) return new(false, "That action is not on the page.") { MessageKey = LocalizableText.Get("reply.unstick.unknown_action") };
        var trace = new UnstickTrace();
        // Every call the action makes goes through a recorder, so the account is of what really ran and not of what the page says it will.
        var result = await new UnstickRunner(new TracedSystem(system, trace), fixes).RunCoreAsync(action, trace, token).ConfigureAwait(false);
        return result with { Detail = trace.Text };
    }

    private async Task<ActionResult> RunCoreAsync(UnstickAction action, UnstickTrace trace, CancellationToken token)
    {
        if (action.FixId is not null) return await RunFixAsync(action, trace, token).ConfigureAwait(false);
        try
        {
            switch (action.Id)
            {
                case "restart-explorer":
                    // Started from an elevated app, File Explorer, and everything opened from Start and the taskbar after it, would run as administrator with no prompts.
                    if (system.Elevated) return new(false, "TidyWindow is running as administrator, so File Explorer was not restarted: it would come back with administrator rights too. Restart it from Task Manager, or sign out and back in.") { MessageKey = LocalizableText.Get("reply.unstick.explorer_elevated") };
                    await system.RestartExplorerAsync().ConfigureAwait(false);
                    return Done("File Explorer restarted. The taskbar is back.", LocalizableText.Get("reply.unstick.explorer_restarted"));
                case "restart-start-menu":
                    return Close(system.End(action.Targets), "Start and the taskbar flyouts were restarted.", "Start and the taskbar flyouts",
                        LocalizableText.Get("reply.unstick.start_menu_done"), LocalizableText.Get("reply.unstick.start_menu_idle"));
                case "restart-search-ui":
                    return Close(system.End(action.Targets), "Windows search was restarted.", "Windows search",
                        LocalizableText.Get("reply.unstick.search_done"), LocalizableText.Get("reply.unstick.search_idle"));
                case "refresh-display":
                    system.RefreshDisplay();
                    return Done("Asked Windows to redraw the screen. If it blinked, it worked.", LocalizableText.Get("reply.unstick.display_redrawn"));
                case "unstick-previews":
                    return Close(system.End(["prevhost"]) + system.End(["dllhost"], ThumbnailHost), "Folder previews were unstuck. Locked files are free again.", "The preview host",
                        LocalizableText.Get("reply.unstick.previews_done"), LocalizableText.Get("reply.unstick.previews_idle"));
                case "refresh-associations":
                    system.RefreshAssociations();
                    return Done("Icons, file types and environment variables were refreshed.", LocalizableText.Get("reply.unstick.associations_refreshed"));
                case "unstick-input":
                    return UnstickInput(action);
                case "restart-clipboard":
                    return RestartClipboard();
                case "unstick-snipping":
                    return Close(system.End(action.Targets), "Screenshots were unstuck. Press Win+Shift+S to try.", "The screenshot tool",
                        LocalizableText.Get("reply.unstick.snipping_done"), LocalizableText.Get("reply.unstick.snipping_idle"));
                case "restart-notifications":
                    return Service(system.RestartUserService("WpnUserService"), "Notifications were restarted.", "Notifications",
                        LocalizableText.Get("reply.unstick.notifications_done"), LocalizableText.Get("reply.unstick.notifications_idle"));
                case "unstick-media":
                    return Service(system.RestartServiceHost("NPSMSvc"), "Media keys were reset. Press play in your player to connect it again.", "The media session service",
                        LocalizableText.Get("reply.unstick.media_done"), LocalizableText.Get("reply.unstick.media_idle"));
                case "restart-widgets":
                    return Close(system.End(action.Targets), "Widgets were restarted. They start when you open the board.", "Widgets",
                        LocalizableText.Get("reply.unstick.widgets_done"), LocalizableText.Get("reply.unstick.widgets_idle"));
                case "clear-sign-in":
                    return Close(system.End(action.Targets), "Sign-in prompts were cleared. Start the sign-in again.", "The sign-in helpers",
                        LocalizableText.Get("reply.unstick.sign_in_done"), LocalizableText.Get("reply.unstick.sign_in_idle"));
                case "flush-dns":
                    return system.FlushDns() ? Done("The DNS cache was cleared.", LocalizableText.Get("reply.unstick.dns_cleared")) : new(false, "Windows did not clear the DNS cache.") { MessageKey = LocalizableText.Get("reply.unstick.dns_failed") };
                case "restart-wsl":
                    return await RestartWslAsync(token).ConfigureAwait(false);
                default:
                    return new(false, "That action is not on the page.") { MessageKey = LocalizableText.Get("reply.unstick.unknown_action") };
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            trace.Add($"Windows refused: {ex.Message}");
            return new(false, $"Windows did not allow it: {ex.Message}");
        }
    }

    private async Task<ActionResult> RunFixAsync(UnstickAction action, UnstickTrace trace, CancellationToken token)
    {
        if (fixes is null) return new(false, "The administrator helper is not available, so this cannot run.") { MessageKey = LocalizableText.Get("reply.unstick.no_helper") };
        trace.Add($"Runs the “{action.FixId}” fix from the Fixes catalog, which needs administrator permission.");
        PackageActionResult result;
        // No live output is shown here; the fix's step summary below names each command that ran and what it said.
        try { result = await fixes(new(action.FixId!, []), new Silent(), token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { trace.Add("Administrator permission was declined."); return new(false, "Administrator permission was declined. Nothing was changed.") { MessageKey = LocalizableText.Get("reply.unstick.admin_declined") }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { trace.Add($"The fix could not run: {ex.Message}"); return new(false, ex.Message) { MessageKey = LocalizableText.From(ex) }; }
        trace.Add($"The fix reported: {result.Message}");
        foreach (var line in result.Detail.Split('\n', StringSplitOptions.RemoveEmptyEntries)) trace.Add(line.TrimEnd(), indent: false);
        if (result.Outcome != ActionOutcome.Failed)
            return new(true, result.Outcome == ActionOutcome.Unverified ? $"{action.Name} finished, but a step gave a warning. Fixes shows the details." : Finished(action)) { MessageKey = result.Outcome == ActionOutcome.Unverified ? null : FinishedKey(action) };
        // The first line of the detail says why: what was declined, or which step stopped.
        var why = result.Detail.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return new(false, string.IsNullOrEmpty(why) ? result.Message : why);
    }

    private sealed class Silent : IProgress<CommandOutput> { public void Report(CommandOutput value) { } }

    private static LocalizableText? FinishedKey(UnstickAction action) => action.Id switch
    {
        "restart-audio" => LocalizableText.Get("reply.unstick.audio"),
        "restart-bluetooth" => LocalizableText.Get("reply.unstick.bluetooth"),
        "restart-camera" => LocalizableText.Get("reply.unstick.camera"),
        "clear-print-queue" => LocalizableText.Get("reply.unstick.print_queue"),
        "rescan-hardware" => LocalizableText.Get("reply.unstick.rescanned"),
        _ => null
    };

    private static string Finished(UnstickAction action) => action.Id switch
    {
        "restart-audio" => "Sound services were restarted.",
        "restart-bluetooth" => "Bluetooth was restarted. Devices reconnect by themselves.",
        "restart-camera" => "The camera service was restarted.",
        "clear-print-queue" => "The print queue was cleared.",
        "rescan-hardware" => "Windows looked for hardware changes.",
        _ => $"{action.Name} finished."
    };

    private static ActionResult Done(string message, LocalizableText? key = null) => new(true, message) { MessageKey = key };

    /// <summary>The result of closing programs. Nothing running is not a failure: Windows starts them when they are next needed.</summary>
    private static ActionResult Close(EndResult ended, string done, string what, LocalizableText? doneKey = null, LocalizableText? idleKey = null)
    {
        if (ended.Ended > 0) return Done(done, doneKey);
        if (ended.Denied > 0) return new(false, $"Windows did not let TidyWindow close {what.ToLowerInvariant()}. Restart File Explorer, or sign out and back in.");
        return Done($"{what} was not running, so nothing was stuck. Windows starts it when you next use it.", idleKey);
    }

    private static ActionResult Service(UserServiceOutcome outcome, string done, string what, LocalizableText? doneKey = null, LocalizableText? idleKey = null) => outcome switch
    {
        UserServiceOutcome.Restarted => Done(done, doneKey),
        UserServiceOutcome.Denied => new(false, $"Windows did not allow restarting that service. {what} may need a sign-out to reset."),
        _ => Done($"{what} was not running, so nothing was stuck. Windows starts it when you next use it.", idleKey)
    };

    /// <summary>Why a program was not started: TidyWindow runs as administrator, and the program would inherit that for the rest of the session.</summary>
    private static string ElevatedNote(string what, string instead) =>
        $"TidyWindow is running as administrator, so {what} was not started: it would run with administrator rights too. {instead}";

    private ActionResult UnstickInput(UnstickAction action)
    {
        var ended = system.End(action.Targets);
        var started = false; string? held = null;
        if (!system.Running(["ctfmon"]))
        {
            if (system.Elevated) held = ElevatedNote("the keyboard helper (ctfmon.exe)", "Start it from Task Manager, or run TidyWindow normally.");
            else started = system.Start("ctfmon.exe");
        }
        if (ended.Ended == 0 && ended.Denied > 0 && !started) return Close(ended, "", "The text input host");
        if (held is not null) return new(false, (ended.Ended > 0 ? "The typing panels were reset. " : "") + held);
        return Done(started
            ? "The typing panels were reset, and the keyboard helper (ctfmon.exe) was started."
            : ended.Ended > 0 ? "The typing panels were reset." : "Nothing was stuck: the typing panels were not running, and the keyboard helper is running.", started ? LocalizableText.Get("reply.unstick.input_started") : ended.Ended > 0 ? LocalizableText.Get("reply.unstick.input_reset") : LocalizableText.Get("reply.unstick.input_fine"));
    }

    private ActionResult RestartClipboard()
    {
        var holder = system.CheckClipboard();
        var steps = system.End(["TextInputHost"]);
        string? held = null;
        if (system.Running(["rdpclip"]))
        {
            // Closing it without being able to start it again as the user would leave Remote Desktop with no clipboard at all.
            if (system.Elevated) held = ElevatedNote("the Remote Desktop clipboard (rdpclip.exe)", "It was left running.");
            else
            {
                steps += system.End(["rdpclip"]);
                system.Start("rdpclip.exe");
            }
        }
        var service = system.RestartServiceHost("cbdhsvc");
        if (service == UserServiceOutcome.Denied && steps.Ended == 0)
            return new(false, "Windows did not allow restarting the clipboard service. Sign out and back in to reset it.") { MessageKey = LocalizableText.Get("reply.unstick.clipboard_denied") };
        var message = "The clipboard was restarted.";
        if (holder is not null) message += $" {holder} is holding the clipboard; close it if copying still fails.";
        if (held is not null) message += " " + held;
        return Done(message, holder is null && held is null ? LocalizableText.Get("reply.unstick.clipboard_restarted") : null);
    }

    private async Task<ActionResult> RestartWslAsync(CancellationToken token)
    {
        if (!system.HasProgram("wsl.exe")) return new(false, "WSL is not installed on this PC.") { MessageKey = LocalizableText.Get("reply.unstick.wsl_missing") };
        var code = await system.RunAsync("wsl.exe", "--shutdown", TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
        return code switch
        {
            0 => Done("WSL was shut down. The next terminal starts a fresh one."),
            -1 => new(false, "WSL did not shut down in 30 seconds.") { MessageKey = LocalizableText.Get("reply.unstick.wsl_slow") },
            _ => new(false, $"WSL reported an error (code {code}).")
        };
    }
}
