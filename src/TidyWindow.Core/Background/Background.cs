using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <param name="ProcessId">A running service's process id, else zero.</param>
/// <param name="WakesPc">A task that is set to wake this PC from sleep.</param>
public sealed record BackgroundTargetState(BackgroundTarget Target, bool Present, bool On, bool Running, string? Lock, int ProcessId = 0, bool WakesPc = false);

/// <summary>An item as it is on this PC right now. <see cref="On"/> means it is allowed to run; <see cref="Running"/> means something is running this minute.</summary>
public sealed record BackgroundEntry(BackgroundItem Item, bool Present, bool On, bool FullyOn, bool Running, string? Lock, IReadOnlyList<BackgroundTargetState> Targets)
{
    public string Id => Item.Id;
    /// <summary>The processes its running services live in, lowest first.</summary>
    public IReadOnlyList<int> ProcessIds => Targets.Where(x => x.Present && x.Running && x.ProcessId > 0).Select(x => x.ProcessId).Distinct().Order().ToList();
    /// <summary>Something that is still allowed to run is set to wake this PC from sleep. Once it is off it can't, so it stops being mentioned.</summary>
    public bool WakesPc => Targets.Any(x => x.Present && x.On && x.WakesPc);
    /// <summary>It can always be turned back on; it can be turned off unless a rule says to leave it alone.</summary>
    public bool CanChange => Present && (Lock is null || !On);
}

public sealed record BackgroundScanResult(IReadOnlyList<BackgroundEntry> Entries, int NotOnThisPc);

/// <summary>
/// The rules for what may be changed. They look at facts read from the PC, never at what a caller says about an item, and they run again
/// in the administrator helper, so a request cannot talk its way past them.
/// </summary>
public static partial class BackgroundGuard
{
    // Things other programs lean on. Switching any of these off is how an app such as WhatsApp stops starting or stops showing notifications,
    // so they can never be in the catalog, whatever a list somewhere on the internet says.
    public static readonly IReadOnlySet<string> NeverServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "WpnService", "AppXSvc", "StateRepository", "ClipSVC", "InstallService", "BITS", "wuauserv", "UsoSvc", "WaaSMedicSvc", "TrustedInstaller", "CryptSvc",
        "WinDefend", "Sense", "SecurityHealthService", "wscsvc", "MpsSvc", "BFE", "webthreatdefsvc", "EventLog", "EventSystem", "RpcSs", "RpcEptMapper", "DcomLaunch",
        "Winmgmt", "Schedule", "ProfSvc", "UserManager", "gpsvc", "Themes", "SENS", "BrokerInfrastructure", "CoreMessaging", "TimeBrokerSvc", "StorSvc", "camsvc",
        "Audiosrv", "AudioEndpointBuilder", "Dhcp", "Dnscache", "NlaSvc", "nsi", "netprofm", "LanmanWorkstation", "LanmanServer", "WlanSvc", "Wcmsvc", "W32Time",
        "TokenBroker", "WebClient", "WSearch", "DoSvc", "Spooler", "PlugPlay", "Power", "LSM", "SamSs", "lsass", "CDPUserSvc", "WpnUserService", "cbdhsvc",
        "edgeupdate", "edgeupdatem", "MicrosoftEdgeElevationService", "ClickToRunSvc", "OneDrive Updater Service",
        "MDCoreSvc", "WdNisSvc", "NgcSvc", "NgcCtnrSvc", "WbioSrvc", "FrameServer", "FrameServerMonitor", "RmSvc", "DusmSvc", "NcbService", "dmwappushservice", "hpatchmon",
        "SystemEventsBroker", "CoreMessagingRegistrar", "DispBrokerDesktopSvc", "TextInputManagementService", "DeviceAssociationService", "DeviceInstall", "VaultSvc", "KeyIso", "LicenseManager"
    };

    private static readonly string[] NeverTaskFolders =
    [
        @"\Microsoft\Windows\Windows Defender\", @"\Microsoft\Windows\WindowsUpdate\", @"\Microsoft\Windows\UpdateOrchestrator\", @"\Microsoft\Windows\WaaSMedic\",
        @"\Microsoft\Windows\Servicing\", @"\Microsoft\Windows\Defrag\", @"\Microsoft\Windows\TaskScheduler\", @"\Microsoft\Windows\Registry\", @"\Microsoft\Windows\Time Synchronization\",
        @"\Microsoft\Windows\Windows Filtering Platform\", @"\Microsoft\Windows\AppxDeploymentClient\", @"\Microsoft\Windows\Maintenance\", @"\Microsoft\Windows\SoftwareProtectionPlatform\",
        @"\Microsoft\Windows\Hotpatch\"
    ];

    // Single tasks that live in a folder that is otherwise refused. Each is named in full, so the rest of its folder stays off limits.
    // WinSAT is the idle-time hardware benchmark; the rest of Maintenance is Windows' own upkeep.
    private static readonly string[] AllowedTasksInRefusedFolders = [@"\Microsoft\Windows\Maintenance\WinSAT"];

    // The only places a policy may be written, and the values in each. Several of these keys also hold settings this page must not touch
    // (Search has DisableSearch, WindowsAI has AllowRecallEnablement), so a key alone is not enough.
    private static readonly Dictionary<string, string[]> AllowedPolicies = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI"] = ["DisableAIDataAnalysis", "DisableClickToDo"],
        [@"SOFTWARE\Policies\Microsoft\Dsh"] = ["AllowNewsAndInterests"],
        [@"SOFTWARE\Policies\Microsoft\Windows\GameDVR"] = ["AllowGameDVR"],
        [@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization"] = ["DODownloadMode"],
        [@"SOFTWARE\Policies\Microsoft\Windows\Windows Search"] = ["EnableDynamicContentInWSB"],
        [@"SOFTWARE\Policies\Microsoft\Power\PowerSettings\f15576e8-98b7-4186-b944-eafa664402d9"] = ["ACSettingIndex", "DCSettingIndex"],
        [@"SOFTWARE\Policies\Microsoft\FindMyDevice"] = ["AllowFindMyDevice"],
        [@"SOFTWARE\Policies\WindowsNotepad"] = ["DisableAIFeatures"],
        [@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint"] = ["DisableCocreator", "DisableGenerativeFill", "DisableImageCreator"],
        [@"SOFTWARE\Policies\Microsoft\Windows\DataCollection"] = ["DoNotShowFeedbackNotifications", "AllowDeviceNameInTelemetry", "LimitDiagnosticLogCollection", "LimitDumpCollection"],
        [@"SOFTWARE\Policies\Microsoft\Windows\AppCompat"] = ["AITEnable"],
        [@"SOFTWARE\Policies\Microsoft\Edge"] = ["DiagnosticData", "PersonalizationReportingEnabled", "UserFeedbackAllowed", "HubsSidebarEnabled", "GenAILocalFoundationalModelSettings", "BuiltInAIAPIsEnabled", "AIGenThemesEnabled", "EdgeHistoryAISearchEnabled"]
    };

    /// <summary>True when this page may write this policy value. Used when the catalog loads and again when the value is written.</summary>
    public static bool IsAllowedPolicy(string key, string name) =>
        AllowedPolicies.TryGetValue(key, out var names) && names.Contains(name, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\- ]{0,127}$")]
    private static partial Regex ServiceName();

    [GeneratedRegex(@"_[0-9a-fA-F]{4,}$")]
    private static partial Regex UserServiceSuffix();

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Slug();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ValueName();

    /// <summary>Everything wrong with a catalog, as sentences. Empty when it is fine.</summary>
    public static List<string> Validate(IReadOnlyList<BackgroundItem> items)
    {
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var who = $"“{item.Id}”";
            if (!Slug().IsMatch(item.Id)) problems.Add($"{who} needs a lowercase id with dashes.");
            if (!seen.Add(item.Id)) problems.Add($"{who} is listed twice.");
            if (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Summary) || string.IsNullOrWhiteSpace(item.Effect)) problems.Add($"{who} needs a name, a summary and an effect.");
            if (item.Targets.Length == 0) problems.Add($"{who} switches nothing.");
            if (item.MinBuild < 0) problems.Add($"{who} has a negative build number.");
            foreach (var target in item.Targets)
            {
                var targetKey = target.Kind == BackgroundTargetKind.Policy ? $"{target.Kind}|{target.Key}|{target.Name}" : $"{target.Kind}|{target.Name}";
                if (seenTargets.TryGetValue(targetKey, out var owner))
                {
                    if (owner != item.Id) problems.Add($"{who}: {target.Name} is already switched by “{owner}”.");
                }
                else seenTargets[targetKey] = item.Id;
                switch (target.Kind)
                {
                    case BackgroundTargetKind.Service:
                        if (!ServiceName().IsMatch(target.Name) || target.Name.Contains('*')) problems.Add($"{who}: “{target.Name}” is not a service name.");
                        else if (NeverServices.Contains(target.Name) || NeverServices.Any(x => target.Name.StartsWith(x + "_", StringComparison.OrdinalIgnoreCase))) problems.Add($"{who}: {target.Name} must never be switched off.");
                        if (UserServiceSuffix().IsMatch(target.Name)) problems.Add($"{who}: {target.Name} is a per-user service.");
                        if (target.Off is not ("disabled" or "manual")) problems.Add($"{who}: {target.Name} must turn off as “disabled” or “manual”.");
                        if (target.DefaultStart is not (2 or 3)) problems.Add($"{who}: {target.Name} must normally start automatically (2) or manually (3).");
                        // "Manual" only counts as off for a service that normally starts by itself; for one that is manual already there would be nothing to switch.
                        if (target.Off == "manual" && target.DefaultStart != 2) problems.Add($"{who}: {target.Name} turns off as “manual”, so it must normally start automatically (2).");
                        if (target.Image.Length > 0 && (!IsProgramFilesFolder(target.Image) || target.Image.Contains(".."))) problems.Add($"{who}: {target.Name} may only live in a folder under Program Files.");
                        foreach (var other in target.AlsoNeededBy)
                            if (!ServiceName().IsMatch(other) || other.Contains('*')) problems.Add($"{who}: “{other}” is not a service name.");
                        break;
                    case BackgroundTargetKind.Task:
                        if (!target.Name.StartsWith('\\') || target.Name.Count(c => c == '\\') < 2 || target.Name.EndsWith('\\') || target.Name.IndexOfAny(['*', '?']) >= 0) problems.Add($"{who}: “{target.Name}” is not the full path of one task.");
                        else if (NeverTaskFolders.Any(x => target.Name.StartsWith(x, StringComparison.OrdinalIgnoreCase)) && !AllowedTasksInRefusedFolders.Contains(target.Name, StringComparer.OrdinalIgnoreCase)) problems.Add($"{who}: {target.Name} must never be switched off.");
                        break;
                    case BackgroundTargetKind.Policy:
                        if (!ValueName().IsMatch(target.Name)) problems.Add($"{who}: “{target.Name}” is not a policy value name.");
                        else if (!AllowedPolicies.ContainsKey(target.Key)) problems.Add($"{who}: policy key “{target.Key}” is not one this page may write to.");
                        else if (!IsAllowedPolicy(target.Key, target.Name)) problems.Add($"{who}: “{target.Name}” is not a value this page may write in “{target.Key}”.");
                        if (target.Values.Length == 0 || target.Values.Any(x => x < 0) || !target.Values.Contains(target.Block)) problems.Add($"{who}: {target.Name} needs the documented values, and its blocking value must be one of them.");
                        break;
                }
            }
        }
        return problems;
    }

    /// <summary>True for a catalog folder under either Program Files folder, written with the variable so the drive does not matter.</summary>
    private static bool IsProgramFilesFolder(string image) =>
        image.StartsWith(@"%ProgramFiles%\", StringComparison.OrdinalIgnoreCase) || image.StartsWith(@"%ProgramFiles(x86)%\", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a service's program is inside <paramref name="folder"/>.</summary>
    public static bool IsInFolder(string imagePath, string folder)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(folder)) return false;
        return imagePath.Trim().Trim('"').Replace('/', '\\').StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a service's program is one Windows ships.</summary>
    public static bool IsInWindows(string imagePath, string windowsFolder)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(windowsFolder)) return false;
        var path = imagePath.Trim().Trim('"').Replace('/', '\\');
        foreach (var token in new[] { "%SystemRoot%", "%windir%", @"\SystemRoot" })
            if (path.StartsWith(token, StringComparison.OrdinalIgnoreCase)) { path = windowsFolder.TrimEnd('\\') + path[token.Length..]; break; }
        return path.StartsWith(windowsFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Reads what is on this PC and works out, for each catalog item, whether it is present, allowed to run, running, and whether it is safe to turn off.</summary>
public static class BackgroundScan
{
    public const string UcpdLock = "Windows blocks changing this setting directly (User Choice Protection Driver), even with administrator permission. Remove Widgets on the Debloat page, or turn the Widgets button off in Settings > Personalization > Taskbar.";

    public static BackgroundScanResult Run(IBackgroundSystem system, IReadOnlyList<BackgroundItem> catalog)
    {
        system.Refresh();
        var entries = new List<BackgroundEntry>();
        var missing = 0;
        foreach (var item in catalog)
        {
            var entry = Evaluate(system, item);
            if (entry.Present) entries.Add(entry); else missing++;
        }
        return new(entries, missing);
    }

    public static BackgroundEntry? Find(IBackgroundSystem system, IReadOnlyList<BackgroundItem> catalog, string id)
    {
        system.Refresh();
        return catalog.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)) is { } item && Evaluate(system, item) is { Present: true } entry ? entry : null;
    }

    /// <summary>
    /// The same entries with only what is running brought up to date: the services from the Service Control Manager, and the tasks that are present. Nothing else is read
    /// again, so this is cheap enough to run every time a service or a program starts or stops.
    /// </summary>
    public static IReadOnlyList<BackgroundEntry> RefreshRunning(IBackgroundSystem system, IReadOnlyList<BackgroundEntry> entries)
    {
        system.RefreshRunning();
        return [.. entries.Select(entry => WithRunning(system, entry))];
    }

    private static BackgroundEntry WithRunning(IBackgroundSystem system, BackgroundEntry entry)
    {
        var changed = false;
        var targets = new List<BackgroundTargetState>(entry.Targets.Count);
        foreach (var state in entry.Targets)
        {
            var next = state;
            if (state.Present)
            {
                if (state.Target.Kind == BackgroundTargetKind.Service && system.Service(state.Target.Name) is { } service)
                    next = state with { Running = service.Running, ProcessId = service.Running ? service.ProcessId : 0 };
                else if (state.Target.Kind == BackgroundTargetKind.Task && system.Task(state.Target.Name) is { } task)
                    next = state with { Running = task.Running };
            }
            changed |= next != state;
            targets.Add(next);
        }
        return !changed ? entry : entry with { Running = targets.Any(x => x.Present && x.Running), Targets = targets };
    }

    private static BackgroundEntry Evaluate(IBackgroundSystem system, BackgroundItem item)
    {
        // A feature this Windows does not have is "not on this PC", even though its policy value could be written.
        if (item.MinBuild > 0 && system.Build < item.MinBuild) return new(item, false, false, false, false, null, []);
        var sameItem = item.Targets.Where(x => x.Kind == BackgroundTargetKind.Service).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var states = item.Targets.Select(target => target.Kind switch
        {
            BackgroundTargetKind.Service => ServiceState(system, target, sameItem),
            BackgroundTargetKind.Task => TaskState(system, target),
            _ => PolicyState(system, target)
        }).ToList();
        var present = states.Where(x => x.Present).ToList();
        return new(item, present.Count > 0, present.Any(x => x.On), present.Count > 0 && present.All(x => x.On), present.Any(x => x.Running),
            present.FirstOrDefault(x => x.Lock is not null)?.Lock, states);
    }

    private static BackgroundTargetState ServiceState(IBackgroundSystem system, BackgroundTarget target, HashSet<string> sameItem)
    {
        if (system.Service(target.Name) is not { } service) return new(target, false, false, false, null);
        var on = target.Off == "manual" ? service.Start <= 2 : service.Start != 4;
        // The registry keeps variables such as %ProgramFiles% unexpanded.
        var image = system.Expand(service.ImagePath);
        string? rule = null;
        if ((service.Type & 0xC0) != 0) rule = "A per-user service, which is left alone.";
        else if (!BackgroundGuard.IsInWindows(image, system.WindowsFolder) && !BackgroundGuard.IsInFolder(image, target.Image.Length > 0 ? system.Expand(target.Image) : "")) rule = "This was not installed by Windows, so it is left alone. Turn it off from the Startup page.";
        else if (on) rule = ServiceTurnOffLock(system, target, sameItem);
        return new(target, true, on, service.Running, rule, service.Running ? service.ProcessId : 0);
    }

    /// <summary>Why turning <paramref name="target"/> off would break another service, ignoring services in <paramref name="offTogether"/> that are also off.</summary>
    public static string? ServiceTurnOffLock(IBackgroundSystem system, BackgroundTarget target, IReadOnlySet<string> offTogether)
    {
        var needs = system.Dependents(target.Name).Where(x => !offTogether.Contains(x.Name) && (target.Off == "disabled" || x.Running)).ToList();
        // Some things rely on a service without declaring it, so the catalog names them; one that is on this PC and allowed to run locks the item.
        var quiet = target.AlsoNeededBy.Select(system.Service).FirstOrDefault(x => x is not null && x.Start != 4 && !offTogether.Contains(x.Name));
        if (needs.Count > 0) return $"{Name(needs[0])} relies on it, so turning it off could stop that from working.";
        if (quiet is not null) return $"{Name(quiet)} relies on it, so turning it off could stop that from working.";
        return null;
    }

    private static string Name(ServiceFact service) => service.DisplayName.Length > 0 && !service.DisplayName.StartsWith('@') ? service.DisplayName : service.Name;

    private static BackgroundTargetState TaskState(IBackgroundSystem system, BackgroundTarget target) =>
        system.Task(target.Name) is { } task ? new(target, true, task.Enabled, task.Running, null, 0, task.WakesPc) : new(target, false, false, false, null);

    private static BackgroundTargetState PolicyState(IBackgroundSystem system, BackgroundTarget target)
    {
        // Windows Home ignores this policy, so it is left out like anything else that is not on this PC.
        if (target.NeedsPro && system.Edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase)) return new(target, false, false, false, null);
        var value = system.Policy(target.Key, target.Name);
        var on = value != target.Block;
        var rule = target.BlockedByUcpd && system.UcpdActive ? UcpdLock : null;
        return new(target, true, on, false, rule);
    }
}
