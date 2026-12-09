using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TidyWindow.Next.Core;

/// <summary>What the person is adding. Each kind is turned into a real command, shortcut or task by <see cref="StartupAddBuilder"/>.</summary>
public enum StartupAddKind
{
    /// <summary>A program or file: an .exe, a .msc, a .cpl, or any document the shell can open. A script file is recognised by its extension.</summary>
    Program,
    /// <summary>A .ps1, .bat, .cmd, .vbs, .js, .wsf, .py, .pyw or .ahk file, started through the right host.</summary>
    Script,
    /// <summary>A web address, or a link that another app handles (obsidian://, steam://, ms-settings:, mailto:, shell:AppsFolder\...).</summary>
    Url,
    /// <summary>A folder on this PC or a network share.</summary>
    Folder,
    /// <summary>A raw command (wt.exe, wsl.exe, ssh.exe, %ENV% paths) with optional arguments.</summary>
    Command,
    /// <summary>A Microsoft Store (packaged) app, started by its app id through Explorer.</summary>
    StoreApp
}

public enum StartupAddTrigger { AtLogon, AtUnlock, AtBoot, RunOnce }
public enum StartupAddMethod { Auto, RegistryRun, RegistryRunOnce, StartupFolder, TaskScheduler }
public enum StartupWindowStyle { Normal, Minimized, Maximized, Hidden }

/// <summary>
/// A request to add a startup item. It is only ever a description: the helper that runs with administrator rights rebuilds the command, shortcut or task
/// from it itself with <see cref="StartupAddBuilder.Plan"/>, so no ready-made XML or shortcut bytes ever cross to it.
/// </summary>
public sealed record StartupAddSpec(
    StartupAddKind Kind, string Name, string Target, string Arguments = "", string WorkingDirectory = "",
    StartupAddTrigger Trigger = StartupAddTrigger.AtLogon, StartupScope Scope = StartupScope.User,
    int DelaySeconds = 0, bool RunElevated = false, StartupWindowStyle WindowStyle = StartupWindowStyle.Normal,
    StartupAddMethod Method = StartupAddMethod.Auto, bool UsePowerShell7 = false);

/// <summary>A Startup folder item to create: a shell shortcut, or (<see cref="IsInternet"/>) an Internet shortcut whose <see cref="Target"/> is the address.</summary>
public sealed record StartupShortcut(bool IsInternet, string Target, string Arguments, string WorkingDirectory, int ShowCmd, string Description);

/// <summary>Everything decided about one addition, or the reason it cannot be made. Nothing here has touched the PC.</summary>
public sealed record StartupAddPlan(
    string? Problem,
    string Note = "",
    StartupAddMethod Method = StartupAddMethod.Auto,
    StartupScope Scope = StartupScope.User,
    string Name = "",
    StartupKind EntryKind = StartupKind.RunKey,
    string Source = "",
    string Key = "",
    string Id = "",
    string Destination = "",
    string Command = "",
    bool NeedsAdministrator = false,
    bool Expandable = false,
    StartupShortcut? Shortcut = null,
    string TaskXml = "")
{
    public bool Ok => Problem is null;
}

/// <summary>Turns a <see cref="StartupAddSpec"/> into the exact thing that will be written, after checking every part of it.</summary>
public static class StartupAddBuilder
{
    public const int MaxName = 100, MaxText = 2048, MaxCommand = 4096, MaxDelay = 3600;
    public const string TaskFolder = @"\TidyWindow";

    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
    private static readonly string[] ScriptTypes = [".ps1", ".bat", ".cmd", ".vbs", ".js", ".wsf", ".py", ".pyw", ".ahk"];
    private static readonly string[] ProgramTypes = [".exe", ".com", ".scr"];
    private static readonly char[] NameChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly string[] BlockedSchemes = ["javascript", "vbscript", "data"];
    private static readonly Regex Scheme = new(@"^[A-Za-z][A-Za-z0-9+.\-]+:", RegexOptions.Compiled);
    private static readonly Regex FullPath = new(@"^([A-Za-z]:[\\/]|\\\\[^\\/])", RegexOptions.Compiled);
    private static readonly Regex Variable = new(@"%[^%\s]+%", RegexOptions.Compiled);
    private static readonly Regex AppId = new(@"^[^\s""<>|*?/\x00-\x1F][^""<>|*?/\x00-\x1F]*$", RegexOptions.Compiled);

    private enum OpenKind { None, Url, Path }

    /// <param name="Program">What is run. For an <see cref="OpenKind"/> other than None it is empty and <see cref="OpenTarget"/> is what the shell opens.</param>
    /// <param name="StyleHandled">The window style is already part of the command (PowerShell's -WindowStyle, or a host with no window), so it is not wrapped.</param>
    /// <param name="Wrappable">The window style can be applied by starting the program through PowerShell.</param>
    private sealed record Launch(string Program, string Arguments, OpenKind Open = OpenKind.None, string OpenTarget = "", bool StyleHandled = false, bool Wrappable = false, string Note = "");

    /// <summary>Why a name cannot be used for a startup item, or null. It becomes a registry value, a file name and a task name, so it has to be safe as all three.</summary>
    public static string? NameProblem(string? name)
    {
        var text = name?.Trim() ?? "";
        if (text.Length == 0) return "Give it a name.";
        if (text.Length > MaxName) return $"Use a name of {MaxName} characters or fewer.";
        if (text.Any(char.IsControl)) return "The name cannot contain line breaks or other control characters.";
        if (text.IndexOfAny(NameChars) >= 0) return "The name cannot contain any of these: \\ / : * ? \" < > |";
        if (text.Contains("..", StringComparison.Ordinal)) return "The name cannot contain two dots in a row.";
        if (text.EndsWith('.')) return "The name cannot end with a dot.";
        if (Array.Exists(Reserved, x => x.Equals(text.Split('.')[0].TrimEnd(), StringComparison.OrdinalIgnoreCase))) return "Windows reserves that name. Choose another.";
        return null;
    }

    public static StartupAddPlan Fail(string problem) => new(problem);

    /// <summary>Whether the file is one of the script types that are started through a host (PowerShell, cmd, Windows Script Host, Python or AutoHotkey).</summary>
    public static bool IsScriptFile(string? path) => Array.IndexOf(ScriptTypes, Path.GetExtension(Unquote(path ?? "")).ToLowerInvariant()) >= 0;

    /// <summary>Whether the file is a PowerShell script, the one type that can also be run with PowerShell 7.</summary>
    public static bool IsPowerShellScript(string? path) => Path.GetExtension(Unquote(path ?? "")).Equals(".ps1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the text is a web address or a link another app handles (https://..., steam://..., ms-settings:, shell:...), as opposed to a path.</summary>
    public static bool LooksLikeLink(string? text) => Unquote(text ?? "") is var value && Scheme.IsMatch(value) && !FullPath.IsMatch(value);

    /// <summary>A name to offer for what was chosen: the file or folder's own name, or the web site's. Empty when nothing sensible can be made of it.</summary>
    public static string SuggestName(string? target)
    {
        var text = Unquote(target ?? "");
        if (text.Length == 0) return "";
        string name;
        if (LooksLikeLink(text))
        {
            var scheme = text[..text.IndexOf(':')];
            // Only for a real web address is the host the name; in obsidian://open the host is just what to do.
            if (scheme.ToLowerInvariant() is "http" or "https" or "ftp" && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0) name = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            else name = scheme.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ? scheme[3..] : scheme;
        }
        else
        {
            var trimmed = text.TrimEnd('\\', '/');
            name = Path.GetFileNameWithoutExtension(trimmed);
            if (name.Length == 0) name = trimmed.Length > 0 ? trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..] : "";
        }
        var clean = new string(name.Select(c => c < ' ' || Array.IndexOf(NameChars, c) >= 0 ? ' ' : c).ToArray()).Trim().TrimEnd('.').Trim();
        if (clean.Length > MaxName) clean = clean[..MaxName].TrimEnd();
        return NameProblem(clean) is null ? clean : "";
    }

    /// <summary>The program to start and its arguments for a Store app, which Explorer starts from its app id even when the app has no startup task of its own.</summary>
    public static string StoreAppArguments(string appId) => Quote(@"shell:AppsFolder\" + appId, onlyIfNeeded: true);

    public static StartupAddPlan Plan(StartupAddSpec? spec, IStartupSystem system)
    {
        if (spec is null) return Fail("There is nothing to add.");
        if (!Enum.IsDefined(spec.Kind) || !Enum.IsDefined(spec.Trigger) || !Enum.IsDefined(spec.Scope) || !Enum.IsDefined(spec.WindowStyle) || !Enum.IsDefined(spec.Method))
            return Fail("That request was not understood.");

        var name = (spec.Name ?? "").Trim();
        if (NameProblem(name) is { } badName) return Fail(badName);
        var target = (spec.Target ?? "").Trim();
        var arguments = (spec.Arguments ?? "").Trim();
        var work = Unquote(spec.WorkingDirectory ?? "");
        if (target.Any(char.IsControl) || arguments.Any(char.IsControl) || work.Any(char.IsControl)) return Fail("Line breaks and other control characters are not allowed in the target, arguments or folder.");
        if (target.Length > MaxText || arguments.Length > MaxText || work.Length > 260) return Fail("That is too long to use as a startup item.");
        if (spec.DelaySeconds is < 0 or > MaxDelay) return Fail($"The delay must be between 0 and {MaxDelay} seconds.");

        var trigger = spec.Trigger;
        // Starting before anyone signs in is a PC-wide thing by nature.
        var scope = trigger == StartupAddTrigger.AtBoot ? StartupScope.Machine : spec.Scope;
        var style = spec.WindowStyle;
        if (work.Length > 0 && CheckFolder(work, system, "The \"Start in\" folder") is { } badWork) return Fail(badWork);

        var (launch, problem) = BuildLaunch(spec.Kind, target, arguments, style, spec.UsePowerShell7, system);
        if (problem is not null || launch is null) return Fail(problem ?? "That could not be added.");

        var open = launch.Open != OpenKind.None;
        var method = spec.Method;
        if (method == StartupAddMethod.Auto)
        {
            var needsTask = spec.DelaySeconds > 0 || spec.RunElevated || trigger is StartupAddTrigger.AtUnlock or StartupAddTrigger.AtBoot;
            method = needsTask ? StartupAddMethod.TaskScheduler
                : trigger == StartupAddTrigger.RunOnce ? StartupAddMethod.RegistryRunOnce
                : open || work.Length > 0 || (style is StartupWindowStyle.Minimized or StartupWindowStyle.Maximized) ? StartupAddMethod.StartupFolder
                : StartupAddMethod.RegistryRun;
        }
        if (Incompatible(method, spec, trigger, work) is { } clash) return Fail(clash);
        if (launch.Open == OpenKind.Path && launch.Arguments.Length > 0 && method != StartupAddMethod.StartupFolder)
            return Fail("This kind of file can only be given arguments through the Startup folder. Choose Startup folder, or leave the arguments empty.");

        var needsAdministrator = scope == StartupScope.Machine || spec.RunElevated || trigger == StartupAddTrigger.AtBoot;
        var notes = new List<string>();
        if (launch.Note.Length > 0) notes.Add(launch.Note);

        // The window style: some hosts already carry it, a shortcut can hold it, and for anything else the program is started through PowerShell.
        var program = launch.Program;
        var args = launch.Arguments;
        var show = 1;
        if (!open && style != StartupWindowStyle.Normal && !launch.StyleHandled)
        {
            if (method == StartupAddMethod.StartupFolder && style is StartupWindowStyle.Minimized or StartupWindowStyle.Maximized) show = style == StartupWindowStyle.Minimized ? 7 : 3;
            else if (launch.Wrappable)
            {
                (program, args) = StartThroughPowerShell(program, args, work, style, system);
                if (method == StartupAddMethod.StartupFolder) show = 7;
            }
        }
        else if (open && launch.Open == OpenKind.Path && method == StartupAddMethod.StartupFolder && style is StartupWindowStyle.Minimized or StartupWindowStyle.Maximized)
            show = style == StartupWindowStyle.Minimized ? 7 : 3;

        // The line that will run, as the registry would hold it and as the preview shows it.
        string command;
        if (!open) command = Cmd(program, args);
        else if (method != StartupAddMethod.StartupFolder) command = Cmd("explorer.exe", Quote(launch.OpenTarget, onlyIfNeeded: false));
        // In the Startup folder a shortcut opens the address, folder or file itself.
        else command = launch.Open == OpenKind.Url ? launch.OpenTarget : Cmd(Quote(launch.OpenTarget, onlyIfNeeded: false), launch.Arguments);
        if (command.Length > MaxCommand) return Fail("That command is too long.");

        if (trigger == StartupAddTrigger.AtBoot) notes.Add("It starts as the system account before anyone signs in, in the background, so it cannot show a window or reach your desktop.");
        if (spec.RunElevated && trigger != StartupAddTrigger.AtBoot) notes.Add("It starts with administrator rights and without the permission prompt.");
        var note = string.Join(" ", notes);

        switch (method)
        {
            case StartupAddMethod.RegistryRun or StartupAddMethod.RegistryRunOnce:
            {
                var once = method == StartupAddMethod.RegistryRunOnce;
                var source = once ? StartupLocations.RunOnce : StartupLocations.Run;
                var hive = scope == StartupScope.User ? "HKCU" : "HKLM";
                var id = StartupScan.IdFor(new(StartupKind.RunKey, scope, source, name));
                return new(null, note, method, scope, name, StartupKind.RunKey, source, name, id, $@"{hive}\...\{source}", command, needsAdministrator, Variable.IsMatch(command));
            }
            case StartupAddMethod.StartupFolder:
            {
                var internet = launch.Open == OpenKind.Url;
                var fileName = name + (internet ? ".url" : ".lnk");
                var shortcut = internet
                    ? new StartupShortcut(true, launch.OpenTarget, "", "", 1, "")
                    : open
                        ? new StartupShortcut(false, system.Expand(launch.OpenTarget), "", "", show, "")
                        : new StartupShortcut(false, ShortcutProgram(program, system), system.Expand(args), work.Length > 0 ? system.Expand(work) : "", show, "");
                if (launch.Open == OpenKind.Path && launch.Arguments.Length > 0) shortcut = shortcut with { Arguments = launch.Arguments };
                var id = StartupScan.IdFor(new(StartupKind.StartupFolder, scope, "StartupFolder", fileName));
                var where = scope == StartupScope.User ? "Your Startup folder" : "The Startup folder for everyone";
                return new(null, note, method, scope, name, StartupKind.StartupFolder, "StartupFolder", fileName, id, where, command, needsAdministrator, false, shortcut);
            }
            default:
            {
                var path = $@"{TaskFolder}\{name}";
                if (StartupGuard.TaskPathProblem(path) is { } badPath) return Fail(badPath);
                var (taskProgram, taskArgs) = open ? ("explorer.exe", Quote(launch.OpenTarget, onlyIfNeeded: false)) : (program, args);
                var xml = TaskDefinition(name, trigger, scope, spec.DelaySeconds, spec.RunElevated, style == StartupWindowStyle.Hidden, taskProgram, taskArgs, work, system.CurrentUserId);
                var taskScope = StartupGuard.TaskScope(RunAsOf(trigger, scope, system.CurrentUserId));
                if (StartupGuard.TaskDefinitionProblem(xml, taskScope) is { } badTask) return Fail(badTask);
                var id = StartupScan.IdFor(new(StartupKind.ScheduledTask, taskScope, "Task", path));
                return new(null, note, method, taskScope, name, StartupKind.ScheduledTask, "Task", path, id, $"Task Scheduler ({path})", command, needsAdministrator, false, null, xml);
            }
        }
    }

    // ---- What each kind runs ----

    private static (Launch? Launch, string? Problem) BuildLaunch(StartupAddKind kind, string target, string arguments, StartupWindowStyle style, bool powerShell7, IStartupSystem system)
    {
        switch (kind)
        {
            case StartupAddKind.Url:
                return UrlLaunch(target);
            case StartupAddKind.Folder:
            {
                var path = Unquote(target);
                if (path.Length == 0) return (null, "Choose a folder.");
                // A trailing backslash would swallow the closing quote of the command line.
                var clean = path.Length > 3 && path.EndsWith('\\') ? path.TrimEnd('\\') : path;
                if (CheckFolder(clean, system, "That folder") is { } problem) return (null, problem);
                return (new("", "", OpenKind.Path, clean), null);
            }
            case StartupAddKind.StoreApp:
            {
                var id = target.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase) ? target[@"shell:AppsFolder\".Length..] : target;
                if (id.Length == 0 || id.Length > 256 || !AppId.IsMatch(id) || id.Contains('\\') && !id.StartsWith('{')) return (null, "That is not a valid app id.");
                return (new("explorer.exe", StoreAppArguments(id)), null);
            }
            case StartupAddKind.Command:
                return CommandLaunch(target, arguments, system);
            case StartupAddKind.Script:
                return ScriptOrProgram(target, arguments, style, powerShell7, system, scriptOnly: true);
            default:
                return ScriptOrProgram(target, arguments, style, powerShell7, system, scriptOnly: false);
        }
    }

    private static (Launch?, string?) UrlLaunch(string target)
    {
        if (target.Length == 0) return (null, "Enter a web address or a link.");
        if (!Scheme.IsMatch(target) || FullPath.IsMatch(target)) return (null, "That does not look like a web address or a link. Web addresses start with https://, and links look like steam://... or ms-settings:.");
        if (target.Any(char.IsWhiteSpace) || target.Contains('"')) return (null, "A web address or link cannot contain spaces or quotation marks.");
        var scheme = target[..target.IndexOf(':')];
        if (BlockedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase)) return (null, $"Links that start with {scheme}: are not allowed here.");
        // shell: is not a real web protocol: only Explorer understands it, so it is always started through Explorer.
        if (scheme.Equals("shell", StringComparison.OrdinalIgnoreCase)) return (new("explorer.exe", Quote(target, onlyIfNeeded: false)), null);
        return (new("", "", OpenKind.Url, target), null);
    }

    private static (Launch?, string?) CommandLaunch(string target, string arguments, IStartupSystem system)
    {
        if (target.Length == 0) return (null, "Enter the command to run.");
        var (program, inline) = SplitCommand(target, system);
        if (program.Length == 0) return (null, "Enter the command to run.");
        if (program.Contains('"')) return (null, "The program name cannot contain quotation marks.");
        var all = string.Join(' ', new[] { inline, arguments }.Where(x => x.Length > 0));
        var expanded = system.Expand(program);
        string note = "";
        if (FullPath.IsMatch(expanded))
        {
            if (!expanded.StartsWith(@"\\", StringComparison.Ordinal) && !system.FileExists(expanded)) return (null, "That program was not found.");
        }
        else if (expanded.IndexOfAny(['\\', '/']) >= 0) return (null, "Use the full path to the program, or just its name if it is on the PATH.");
        else if (FindOnPath(expanded, system) is null) note = $"{program} was not found on this PC's PATH. It will be started as typed.";
        return (new(program, all, Wrappable: true, Note: note), null);
    }

    private static (Launch?, string?) ScriptOrProgram(string target, string arguments, StartupWindowStyle style, bool powerShell7, IStartupSystem system, bool scriptOnly)
    {
        var path = Unquote(target);
        if (path.Length == 0) return (null, scriptOnly ? "Choose a script." : "Choose a program or file.");
        if (path.Contains('"')) return (null, "The file name cannot contain quotation marks.");
        if (Scheme.IsMatch(path) && !FullPath.IsMatch(path)) return (null, "That looks like a web address. Use the website option for addresses and links.");
        var (resolved, fileProblem) = CheckFile(path, system);
        if (fileProblem is not null) return (null, fileProblem);
        var extension = Path.GetExtension(resolved).ToLowerInvariant();
        var isScript = Array.IndexOf(ScriptTypes, extension) >= 0;
        if (scriptOnly && !isScript) return (null, "That is not a script type TidyWindow can start. Use .ps1, .bat, .cmd, .vbs, .js, .wsf, .py, .pyw or .ahk, or add it as a program.");
        var quoted = $"\"{resolved}\"";
        string Tail(string head) => arguments.Length > 0 ? $"{head} {arguments}" : head;

        if (isScript)
            switch (extension)
            {
                case ".ps1":
                {
                    var host = "powershell.exe";
                    if (powerShell7)
                    {
                        host = FindOnPath("pwsh.exe", system) ?? "";
                        if (host.Length == 0) return (null, "PowerShell 7 (pwsh.exe) was not found on this PC.");
                    }
                    var window = style switch { StartupWindowStyle.Hidden => " -WindowStyle Hidden", StartupWindowStyle.Minimized => " -WindowStyle Minimized", StartupWindowStyle.Maximized => " -WindowStyle Maximized", _ => "" };
                    return (new(host, Tail($"-NoProfile -ExecutionPolicy Bypass{window} -File {quoted}"), StyleHandled: true), null);
                }
                case ".bat" or ".cmd":
                    // cmd drops the outer pair of quotes, so a path with spaces and quoted arguments both survive.
                    return (new("cmd.exe", $"/c \"{quoted}{(arguments.Length > 0 ? " " + arguments : "")}\"", Wrappable: true), null);
                case ".vbs" or ".js" or ".wsf":
                    return (new("wscript.exe", Tail($"//B //NoLogo {quoted}"), StyleHandled: true), null);
                case ".py" or ".pyw":
                {
                    var windowless = extension == ".pyw" || style == StartupWindowStyle.Hidden;
                    string[] names = windowless ? ["pyw.exe", "pythonw.exe"] : ["py.exe", "python.exe"];
                    var host = names.Select(x => FindOnPath(x, system)).FirstOrDefault(x => x is not null);
                    var note = host is null ? "Python was not found on this PC's PATH, so it will be started as " + names[0] + "." : "";
                    // A .pyw or a hidden script runs in pythonw, which has no window at all; anything else may need the wrapper for a minimized or maximized window.
                    return (new(host ?? names[0], Tail(quoted), StyleHandled: windowless, Wrappable: !windowless, Note: note), null);
                }
                default:
                    // AutoHotkey: the shell's own file association runs it.
                    return (new("", arguments, OpenKind.Path, resolved), null);
            }

        return extension switch
        {
            ".msc" => (new Launch("mmc.exe", Tail(quoted), Wrappable: true), null),
            ".cpl" => (new Launch("control.exe", Tail(quoted), Wrappable: true), null),
            "" or ".exe" or ".com" or ".scr" => (new Launch(path.Contains('\\') || path.Contains('/') ? path : resolved, arguments, Wrappable: true), null),
            _ => arguments.Length > 0
                ? (null, "Arguments cannot be passed to a document or shortcut. Choose the program itself, or leave the arguments empty.")
                : (new Launch("", "", OpenKind.Path, resolved), null)
        };
    }

    /// <summary>A full path that exists, or a name found on the PATH. Returns the path to use.</summary>
    private static (string Path, string? Problem) CheckFile(string path, IStartupSystem system)
    {
        var expanded = system.Expand(path);
        if (FullPath.IsMatch(expanded))
        {
            // A network path is not looked up here: waiting for a share that is slow or asleep would freeze the preview.
            if (expanded.StartsWith(@"\\", StringComparison.Ordinal)) return (path, null);
            return system.FileExists(expanded) ? (path, null) : (path, "That file was not found.");
        }
        if (expanded.IndexOfAny(['\\', '/']) >= 0) return (path, "Use the full path to the file.");
        return FindOnPath(expanded, system) is { } found ? (found, null) : (path, $"{path} was not found on this PC's PATH. Use its full path.");
    }

    private static string? CheckFolder(string path, IStartupSystem system, string subject)
    {
        if (path.Contains('"')) return $"{subject} cannot contain quotation marks.";
        var expanded = system.Expand(path);
        if (!FullPath.IsMatch(expanded)) return $"{subject} must be a full path such as C:\\Projects or \\\\server\\share.";
        if (expanded.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (system.DirectoryExists(expanded)) return null;
        return system.FileExists(expanded) ? $"{subject} is a file, not a folder." : $"{subject} was not found.";
    }

    private static string? FindOnPath(string name, IStartupSystem system) => system.FindOnPath(name) ?? (!Path.HasExtension(name) ? system.FindOnPath(name + ".exe") : null);

    private static (string Program, string Arguments) SplitCommand(string text, IStartupSystem system)
    {
        text = text.Trim();
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            return close < 0 ? (text[1..].Trim(), "") : (text[1..close].Trim(), text[(close + 1)..].Trim());
        }
        // An unquoted path with spaces in it is one program when that file exists; otherwise the first word is the program.
        if (FullPath.IsMatch(system.Expand(text)) && system.FileExists(system.Expand(text))) return (text, "");
        var space = text.IndexOfAny([' ', '\t']);
        return space < 0 ? (text, "") : (text[..space], text[(space + 1)..].Trim());
    }

    // ---- Where it goes ----

    private static string? Incompatible(StartupAddMethod method, StartupAddSpec spec, StartupAddTrigger trigger, string work)
    {
        var auto = spec.Method == StartupAddMethod.Auto;
        string Needs(string what, string where) => auto ? $"{what} needs Task Scheduler." : $"{what} cannot be set with {where}. Choose Task Scheduler.";
        switch (method)
        {
            case StartupAddMethod.RegistryRun or StartupAddMethod.RegistryRunOnce:
            {
                var where = method == StartupAddMethod.RegistryRun ? "Registry Run" : "Registry RunOnce";
                if (method == StartupAddMethod.RegistryRun && trigger == StartupAddTrigger.RunOnce) return "Items that run once at the next sign-in belong in Registry RunOnce.";
                if (trigger == StartupAddTrigger.AtUnlock) return Needs("Starting when you unlock this PC", where);
                if (trigger == StartupAddTrigger.AtBoot) return Needs("Starting before sign-in", where);
                if (spec.DelaySeconds > 0) return Needs("A delay", where);
                if (spec.RunElevated) return Needs("Running as administrator without a prompt", where);
                if (work.Length > 0) return $"{where} cannot set a \"Start in\" folder. Choose the Startup folder or Task Scheduler.";
                return null;
            }
            case StartupAddMethod.StartupFolder:
                if (trigger == StartupAddTrigger.RunOnce) return "Items that run once at the next sign-in belong in Registry RunOnce.";
                if (trigger == StartupAddTrigger.AtUnlock) return Needs("Starting when you unlock this PC", "the Startup folder");
                if (trigger == StartupAddTrigger.AtBoot) return Needs("Starting before sign-in", "the Startup folder");
                if (spec.DelaySeconds > 0) return Needs("A delay", "the Startup folder");
                if (spec.RunElevated) return Needs("Running as administrator without a prompt", "the Startup folder");
                return null;
            default:
                if (trigger == StartupAddTrigger.RunOnce)
                    return auto ? "Starting once at the next sign-in cannot be combined with a delay or administrator rights. Choose \"When I sign in\" instead." : "Task Scheduler cannot run something just once at the next sign-in. Choose Registry RunOnce.";
                return null;
        }
    }

    private static string RunAsOf(StartupAddTrigger trigger, StartupScope scope, string userId) =>
        trigger == StartupAddTrigger.AtBoot ? "S-1-5-18" : scope == StartupScope.Machine ? "S-1-5-4" : userId;

    // ---- Commands and quoting ----

    private static string Quote(string text, bool onlyIfNeeded) =>
        text.Length > 0 && text[0] != '"' && (!onlyIfNeeded || text.IndexOfAny([' ', '\t']) >= 0) ? $"\"{text}\"" : text;

    private static string Cmd(string program, string arguments) => arguments.Length > 0 ? $"{Quote(program, onlyIfNeeded: true)} {arguments}" : Quote(program, onlyIfNeeded: true);

    private static string Unquote(string text)
    {
        text = text.Trim();
        return text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? text[1..^1].Trim() : text;
    }

    /// <summary>One argument as the Windows command line parser reads it back: quoted, with quotes and the backslashes before them escaped.</summary>
    internal static string CommandLineArgument(string text)
    {
        if (text.Length > 0 && text.IndexOfAny([' ', '\t', '"']) < 0) return text;
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in text)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { quoted.Append('\\', slashes * 2 + 1).Append('"'); }
            else quoted.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    // PowerShell reads curly quotes as straight ones, so those are doubled too.
    private static string PowerShellText(string text) => Regex.Replace(text, "['\u2018\u2019\u201A\u201B]", m => m.Value + m.Value);

    /// <summary>Starts a program through PowerShell, the one way to give it a hidden, minimized or maximized window when nothing else can.</summary>
    private static (string Program, string Arguments) StartThroughPowerShell(string program, string arguments, string work, StartupWindowStyle style, IStartupSystem system)
    {
        var script = new StringBuilder($"Start-Process -FilePath '{PowerShellText(system.Expand(program))}'");
        if (arguments.Length > 0) script.Append($" -ArgumentList '{PowerShellText(system.Expand(arguments))}'");
        if (work.Length > 0) script.Append($" -WorkingDirectory '{PowerShellText(system.Expand(work))}'");
        script.Append(" -WindowStyle ").Append(style);
        return ("powershell.exe", $"-NoProfile -WindowStyle Hidden -Command {CommandLineArgument(script.ToString())}");
    }

    // A shortcut needs a real file for its target; the few programs Windows always has are found without asking.
    private static string ShortcutProgram(string program, IStartupSystem system)
    {
        var expanded = system.Expand(program);
        if (FullPath.IsMatch(expanded)) return expanded;
        if (system.FindOnPath(expanded) is { } found) return found;
        return expanded.ToLowerInvariant() switch
        {
            "explorer.exe" => system.Expand(@"%SystemRoot%\explorer.exe"),
            "powershell.exe" => system.Expand(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"),
            "cmd.exe" or "wscript.exe" or "mmc.exe" or "control.exe" => system.Expand(@"%SystemRoot%\System32\" + expanded),
            _ => expanded
        };
    }

    // ---- The scheduled task ----

    /// <summary>
    /// A task definition, always written the same way for the same input. It never overlaps itself, runs on battery, has no time limit, and runs as
    /// the signed-in person, as whoever signs in, or (before sign-in) as the system account.
    /// </summary>
    internal static string TaskDefinition(string name, StartupAddTrigger trigger, StartupScope scope, int delay, bool elevated, bool hidden, string program, string arguments, string work, string userId)
    {
        XNamespace ns = StartupGuard.TaskNamespace;
        var forThisPerson = scope == StartupScope.User && trigger != StartupAddTrigger.AtBoot;
        var start = new XElement(ns + (trigger switch { StartupAddTrigger.AtBoot => "BootTrigger", StartupAddTrigger.AtUnlock => "SessionStateChangeTrigger", _ => "LogonTrigger" }), new XElement(ns + "Enabled", "true"));
        if (trigger == StartupAddTrigger.AtUnlock) start.Add(new XElement(ns + "StateChange", "SessionUnlock"));
        if (forThisPerson && userId.Length > 0) start.Add(new XElement(ns + "UserId", userId));
        if (delay > 0) start.Add(new XElement(ns + "Delay", $"PT{delay}S"));

        // Task Scheduler refuses a LogonType next to a group or the system account, so only a person's own task names one.
        var principal = new XElement(ns + "Principal", new XAttribute("id", "Author"));
        if (trigger == StartupAddTrigger.AtBoot) principal.Add(new XElement(ns + "UserId", "S-1-5-18"), new XElement(ns + "RunLevel", "HighestAvailable"));
        else if (scope == StartupScope.Machine) principal.Add(new XElement(ns + "GroupId", "S-1-5-4"), new XElement(ns + "RunLevel", elevated ? "HighestAvailable" : "LeastPrivilege"));
        else
        {
            if (userId.Length > 0) principal.Add(new XElement(ns + "UserId", userId));
            principal.Add(new XElement(ns + "LogonType", "InteractiveToken"), new XElement(ns + "RunLevel", elevated ? "HighestAvailable" : "LeastPrivilege"));
        }

        var exec = new XElement(ns + "Exec", new XElement(ns + "Command", Quote(program, onlyIfNeeded: true)));
        if (arguments.Length > 0) exec.Add(new XElement(ns + "Arguments", arguments));
        if (work.Length > 0) exec.Add(new XElement(ns + "WorkingDirectory", work));

        var when = trigger switch { StartupAddTrigger.AtBoot => "when this PC starts", StartupAddTrigger.AtUnlock => "when you unlock this PC", _ => "when you sign in" };
        var task = new XElement(ns + "Task", new XAttribute("version", "1.4"),
            new XElement(ns + "RegistrationInfo", new XElement(ns + "Author", "TidyWindow"), new XElement(ns + "Description", $"Starts {name} {when}. Added by TidyWindow.")),
            new XElement(ns + "Triggers", start),
            new XElement(ns + "Principals", principal),
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(ns + "StopIfGoingOnBatteries", "false"),
                new XElement(ns + "AllowStartOnDemand", "true"),
                new XElement(ns + "Enabled", "true"),
                new XElement(ns + "Hidden", hidden ? "true" : "false"),
                new XElement(ns + "ExecutionTimeLimit", "PT0S")),
            new XElement(ns + "Actions", new XAttribute("Context", "Author"), exec));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" + task.ToString(SaveOptions.DisableFormatting);
    }
}
