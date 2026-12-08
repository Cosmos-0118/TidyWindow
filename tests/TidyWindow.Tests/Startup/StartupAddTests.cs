using System.Text.Json;
using System.Xml.Linq;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class StartupAddPlanTests
{
    private const string Pwsh = @"C:\Program Files\PowerShell\7\pwsh.exe";

    private static FakeStartupPc Pc(params string[] files)
    {
        var pc = new FakeStartupPc();
        foreach (var file in files) pc.Add(file);
        return pc;
    }

    private static StartupAddPlan Plan(FakeStartupPc pc, StartupAddSpec spec) => StartupAddBuilder.Plan(spec, pc);

    private static StartupAddPlan Ok(FakeStartupPc pc, StartupAddSpec spec)
    {
        var plan = Plan(pc, spec);
        Assert.True(plan.Ok, plan.Problem);
        return plan;
    }

    private static StartupAddSpec Program(string target = @"C:\Apps\my app.exe", string args = "", string name = "My App") => new(StartupAddKind.Program, name, target, args);

    // ---- Names ----

    [Theory]
    [InlineData("Spotify")]
    [InlineData("My App (2)")]
    [InlineData("Notes & Tasks")]
    [InlineData("Caf\u00e9 \u2615")]
    [InlineData("v1.2.3")]
    public void OrdinaryNamesAreAccepted(string name) => Assert.Null(StartupAddBuilder.NameProblem(name));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("a..b")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("com1")]
    [InlineData("LPT9.log")]
    [InlineData("x*y")]
    [InlineData("what?")]
    [InlineData("a:b")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("trailing.")]
    [InlineData("line\nbreak")]
    [InlineData("tab\there")]
    public void UnsafeNamesAreRefused(string name) => Assert.NotNull(StartupAddBuilder.NameProblem(name));

    [Fact]
    public void ANameHasALengthLimit()
    {
        Assert.Null(StartupAddBuilder.NameProblem(new string('a', StartupAddBuilder.MaxName)));
        Assert.NotNull(StartupAddBuilder.NameProblem(new string('a', StartupAddBuilder.MaxName + 1)));
    }

    // ---- What the window works out for itself ----

    [Theory]
    [InlineData(@"C:\Apps\my-app.exe", "my-app")]
    [InlineData(@"""C:\Program Files\Spotify\Spotify.exe""", "Spotify")]
    [InlineData(@"C:\Projects\", "Projects")]
    [InlineData(@"C:\", "C")]
    [InlineData("https://www.example.com/path?x=1", "example.com")]
    [InlineData("https://github.com", "github.com")]
    [InlineData("obsidian://open?vault=notes", "obsidian")]
    [InlineData("ms-settings:network", "settings")]
    [InlineData(@"\\server\share", "share")]
    [InlineData(@"C:\s\go.bat", "go")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void ANameIsSuggestedFromWhatWasChosen(string target, string expected) => Assert.Equal(expected, StartupAddBuilder.SuggestName(target));

    [Fact]
    public void ASuggestedNameIsAlwaysAUsableName()
    {
        foreach (var target in new[] { @"C:\a\con.exe", @"C:\a\x*y.exe", @"C:\a\" + new string('n', 300) + ".exe", "https://xn--bcher-kva.example/", @"C:\a\trailing..exe" })
        {
            var name = StartupAddBuilder.SuggestName(target);
            Assert.True(name.Length == 0 || StartupAddBuilder.NameProblem(name) is null, $"{target} -> {name}");
        }
    }

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("steam://rungameid/730", true)]
    [InlineData("ms-settings:network", true)]
    [InlineData(@"shell:AppsFolder\X!App", true)]
    [InlineData(@"C:\Projects", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData("example.com", false)]
    [InlineData("", false)]
    public void ALinkIsToldFromAPath(string text, bool link) => Assert.Equal(link, StartupAddBuilder.LooksLikeLink(text));

    [Theory]
    [InlineData(@"C:\s\a.ps1", true, true)]
    [InlineData(@"C:\s\a.PS1", true, true)]
    [InlineData(@"C:\s\a.bat", true, false)]
    [InlineData(@"C:\s\a.ahk", true, false)]
    [InlineData(@"""C:\s\a.py""", true, false)]
    [InlineData(@"C:\s\a.exe", false, false)]
    [InlineData("", false, false)]
    public void AScriptIsToldFromAProgram(string path, bool script, bool powerShell)
    {
        Assert.Equal(script, StartupAddBuilder.IsScriptFile(path));
        Assert.Equal(powerShell, StartupAddBuilder.IsPowerShellScript(path));
    }

    // ---- The six kinds ----

    [Fact]
    public void AProgramWithSpacesIsQuotedAndGoesToTheRegistry()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program(args: "--silent"));

        Assert.Equal(StartupAddMethod.RegistryRun, plan.Method);
        Assert.Equal(@"""C:\Apps\my app.exe"" --silent", plan.Command);
        Assert.Equal(StartupLocations.Run, plan.Source);
        Assert.Equal("My App", plan.Key);
        Assert.Equal("run|user|Run|My App", plan.Id);
        Assert.Equal(@"HKCU\...\Run", plan.Destination);
        Assert.False(plan.NeedsAdministrator);
        Assert.False(plan.Expandable);
    }

    [Fact]
    public void APastedQuotedPathWorksLikeAnyOther()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program(@"  ""C:\Apps\my app.exe""  "));
        Assert.Equal(@"""C:\Apps\my app.exe""", plan.Command);
    }

    [Fact]
    public void AMissingFileOrAnUnknownNameIsRefused()
    {
        var pc = Pc();
        Assert.Contains("not found", Plan(pc, Program(@"C:\Nope\a.exe")).Problem);
        Assert.Contains("PATH", Plan(pc, Program("nothing.exe")).Problem);
        Assert.Contains("full path", Plan(pc, Program(@"sub\a.exe")).Problem);
        Assert.Contains("web address", Plan(pc, Program("https://example.com/a.exe")).Problem);
    }

    [Fact]
    public void ADocumentOpensThroughTheShellAndPrefersAStartupFolderShortcut()
    {
        var pc = Pc(@"C:\Docs\notes.txt");
        var plan = Ok(pc, Program(@"C:\Docs\notes.txt", name: "Notes"));

        Assert.Equal(StartupAddMethod.StartupFolder, plan.Method);
        Assert.Equal("Notes.lnk", plan.Key);
        Assert.Equal(@"C:\Docs\notes.txt", plan.Shortcut!.Target);
        Assert.False(plan.Shortcut.IsInternet);
        Assert.Equal("Your Startup folder", plan.Destination);
        Assert.Equal("folder|user|Notes.lnk", plan.Id);

        var registry = Ok(pc, Program(@"C:\Docs\notes.txt", name: "Notes") with { Method = StartupAddMethod.RegistryRun });
        Assert.Equal(@"explorer.exe ""C:\Docs\notes.txt""", registry.Command);
        Assert.Contains("document", Plan(pc, Program(@"C:\Docs\notes.txt", "--x")).Problem);
    }

    [Fact]
    public void ConsoleAndControlPanelFilesRunThroughTheirHosts()
    {
        var pc = Pc(@"C:\Windows\System32\services.msc", @"C:\Windows\System32\main.cpl");
        Assert.Equal(@"mmc.exe ""C:\Windows\System32\services.msc""", Ok(pc, Program(@"C:\Windows\System32\services.msc")).Command);
        Assert.Equal(@"control.exe ""C:\Windows\System32\main.cpl""", Ok(pc, Program(@"C:\Windows\System32\main.cpl")).Command);
    }

    [Fact]
    public void AScriptFileGivenAsAProgramIsStartedThroughItsHost()
    {
        var plan = Ok(Pc(@"C:\s\go.bat"), Program(@"C:\s\go.bat", "a", "Go"));
        Assert.Equal("cmd.exe /c \"\"C:\\s\\go.bat\" a\"", plan.Command);
    }

    [Fact]
    public void PowerShellScriptsRunWithTheRightFlags()
    {
        var pc = Pc(@"C:\s\a.ps1", Pwsh);
        var script = new StartupAddSpec(StartupAddKind.Script, "Backup", @"C:\s\a.ps1", "-Full");

        Assert.Equal(@"powershell.exe -NoProfile -ExecutionPolicy Bypass -File ""C:\s\a.ps1"" -Full", Ok(pc, script).Command);
        Assert.Equal(@"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""C:\s\a.ps1"" -Full", Ok(pc, script with { WindowStyle = StartupWindowStyle.Hidden }).Command);
        Assert.Equal(@"""C:\Program Files\PowerShell\7\pwsh.exe"" -NoProfile -ExecutionPolicy Bypass -File ""C:\s\a.ps1"" -Full", Ok(pc, script with { UsePowerShell7 = true }).Command);
        Assert.Contains("PowerShell 7", Plan(Pc(@"C:\s\a.ps1"), script with { UsePowerShell7 = true }).Problem);
    }

    [Fact]
    public void BatchFilesUseCmdAndAHiddenOneIsStartedThroughPowerShell()
    {
        var pc = Pc(@"C:\Scripts\go.bat");
        var script = new StartupAddSpec(StartupAddKind.Script, "Go", @"C:\Scripts\go.bat", "a");

        Assert.Equal("cmd.exe /c \"\"C:\\Scripts\\go.bat\" a\"", Ok(pc, script).Command);
        Assert.Equal("powershell.exe -NoProfile -WindowStyle Hidden -Command \"Start-Process -FilePath 'cmd.exe' -ArgumentList '/c \\\"\\\"C:\\Scripts\\go.bat\\\" a\\\"' -WindowStyle Hidden\"",
            Ok(pc, script with { WindowStyle = StartupWindowStyle.Hidden }).Command);
    }

    [Fact]
    public void WindowsScriptHostFilesRunInBatchMode()
    {
        var pc = Pc(@"C:\s\x.vbs", @"C:\s\y.js", @"C:\s\z.wsf");
        foreach (var file in new[] { "x.vbs", "y.js", "z.wsf" })
            Assert.Equal($@"wscript.exe //B //NoLogo ""C:\s\{file}"" go", Ok(pc, new(StartupAddKind.Script, "S", $@"C:\s\{file}", "go")).Command);
    }

    [Fact]
    public void PythonUsesTheWindowlessHostWhenHiddenAndThePathWhenItCanBeFound()
    {
        var pc = Pc(@"C:\s\a.py", @"C:\s\b.pyw", @"C:\Py\py.exe", @"C:\Py\pyw.exe");
        Assert.Equal(@"C:\Py\py.exe ""C:\s\a.py"" go", Ok(pc, new(StartupAddKind.Script, "P", @"C:\s\a.py", "go")).Command);
        Assert.Equal(@"C:\Py\pyw.exe ""C:\s\a.py"" go", Ok(pc, new(StartupAddKind.Script, "P", @"C:\s\a.py", "go", WindowStyle: StartupWindowStyle.Hidden)).Command);
        Assert.Equal(@"C:\Py\pyw.exe ""C:\s\b.pyw""", Ok(pc, new(StartupAddKind.Script, "P", @"C:\s\b.pyw")).Command);

        var bare = Ok(Pc(@"C:\s\a.py"), new(StartupAddKind.Script, "P", @"C:\s\a.py"));
        Assert.Equal(@"py.exe ""C:\s\a.py""", bare.Command);
        Assert.Contains("Python was not found", bare.Note);

        var fallback = Ok(Pc(@"C:\s\a.py", @"C:\Py\python.exe", @"C:\Py\pythonw.exe"), new(StartupAddKind.Script, "P", @"C:\s\a.py", WindowStyle: StartupWindowStyle.Hidden));
        Assert.StartsWith(@"C:\Py\pythonw.exe ", fallback.Command);
    }

    [Fact]
    public void AutoHotkeyScriptsAreOpenedByTheShellFromTheStartupFolder()
    {
        var pc = Pc(@"C:\s\hot.ahk");
        var script = new StartupAddSpec(StartupAddKind.Script, "Hot", @"C:\s\hot.ahk");

        var plan = Ok(pc, script);
        Assert.Equal(StartupAddMethod.StartupFolder, plan.Method);
        Assert.Equal(@"C:\s\hot.ahk", plan.Shortcut!.Target);
        Assert.Equal(@"explorer.exe ""C:\s\hot.ahk""", Ok(pc, script with { Method = StartupAddMethod.RegistryRun }).Command);
        Assert.Contains("Startup folder", Plan(pc, script with { Method = StartupAddMethod.RegistryRun, Arguments = "x" }).Problem);
        Assert.Equal("x", Ok(pc, script with { Arguments = "x" }).Shortcut!.Arguments);
    }

    [Fact]
    public void AScriptTypeThatIsNotSupportedIsRefused() =>
        Assert.Contains("script type", Plan(Pc(@"C:\s\a.rb"), new(StartupAddKind.Script, "R", @"C:\s\a.rb")).Problem);

    [Fact]
    public void AWebAddressBecomesAnInternetShortcutInTheStartupFolder()
    {
        var pc = Pc();
        var spec = new StartupAddSpec(StartupAddKind.Url, "Site", "https://example.com/a?b=1");

        var plan = Ok(pc, spec);
        Assert.Equal(StartupAddMethod.StartupFolder, plan.Method);
        Assert.Equal("Site.url", plan.Key);
        Assert.True(plan.Shortcut!.IsInternet);
        Assert.Equal("https://example.com/a?b=1", plan.Shortcut.Target);
        Assert.Equal("https://example.com/a?b=1", plan.Command);

        Assert.Equal(@"explorer.exe ""https://example.com/a?b=1""", Ok(pc, spec with { Method = StartupAddMethod.RegistryRun }).Command);
        Assert.Equal(@"explorer.exe ""https://example.com/a?b=1""", Ok(pc, spec with { Trigger = StartupAddTrigger.RunOnce }).Command);
    }

    [Theory]
    [InlineData("obsidian://open?vault=notes")]
    [InlineData("steam://rungameid/730")]
    [InlineData("ms-settings:network")]
    [InlineData("vscode://file/C:/x")]
    [InlineData("spotify:track:abc")]
    [InlineData("mailto:me@example.com")]
    public void CustomLinksAreAccepted(string link) => Assert.Equal($@"explorer.exe ""{link}""", Ok(Pc(), new(StartupAddKind.Url, "L", link, Method: StartupAddMethod.RegistryRun)).Command);

    [Fact]
    public void AShellLocationIsAlwaysStartedThroughExplorer()
    {
        var plan = Ok(Pc(), new(StartupAddKind.Url, "Calc", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        Assert.Equal(StartupAddMethod.RegistryRun, plan.Method);
        Assert.Equal(@"explorer.exe ""shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App""", plan.Command);
    }

    [Theory]
    [InlineData("")]
    [InlineData("C:")]
    [InlineData(@"C:\Projects")]
    [InlineData("example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("VBScript:msgbox(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("https://a b")]
    [InlineData("https://a\"b")]
    public void SomethingThatIsNotALinkIsRefused(string target) => Assert.NotNull(Plan(Pc(), new(StartupAddKind.Url, "L", target)).Problem);

    [Fact]
    public void AFolderIsOpenedByAShortcutOrByExplorer()
    {
        var pc = Pc();
        pc.Directories.Add(@"C:\Projects");
        var spec = new StartupAddSpec(StartupAddKind.Folder, "Work", @"C:\Projects\");

        var plan = Ok(pc, spec);
        Assert.Equal(StartupAddMethod.StartupFolder, plan.Method);
        Assert.Equal(@"C:\Projects", plan.Shortcut!.Target);
        Assert.Equal("Work.lnk", plan.Key);
        Assert.Equal(@"explorer.exe ""C:\Projects""", Ok(pc, spec with { Method = StartupAddMethod.RegistryRun }).Command);
        Assert.Equal(@"explorer.exe ""C:\Projects""", Ok(pc, spec with { Method = StartupAddMethod.TaskScheduler }).Command);
    }

    [Fact]
    public void ANetworkShareIsNotLookedUpButAMissingOrWrongFolderIsRefused()
    {
        var pc = Pc(@"C:\Docs\file.txt");
        Assert.Equal(@"\\server\share", Ok(pc, new(StartupAddKind.Folder, "Share", @"\\server\share")).Shortcut!.Target);
        Assert.Contains("not found", Plan(pc, new(StartupAddKind.Folder, "F", @"C:\Nowhere")).Problem);
        Assert.Contains("is a file", Plan(pc, new(StartupAddKind.Folder, "F", @"C:\Docs\file.txt")).Problem);
        Assert.Contains("full path", Plan(pc, new(StartupAddKind.Folder, "F", "Projects")).Problem);
        Assert.Equal("Choose a folder.", Plan(pc, new(StartupAddKind.Folder, "F", "")).Problem);
    }

    [Fact]
    public void ACommandKeepsItsNameAndEnvironmentVariablesAndSplitsInlineArguments()
    {
        var pc = Pc(@"C:\Apps\wt.exe", @"C:\Windows\System32\wsl.exe", @"C:\Program Files\X\x.exe");

        Assert.Equal(@"wt.exe -d C:\Projects", Ok(pc, new(StartupAddKind.Command, "Term", "wt.exe", @"-d C:\Projects")).Command);
        Assert.Equal(@"""C:\Program Files\X\x.exe"" --a --b", Ok(pc, new(StartupAddKind.Command, "X", @"""C:\Program Files\X\x.exe"" --a", "--b")).Command);
        Assert.Equal(@"""C:\Program Files\X\x.exe""", Ok(pc, new(StartupAddKind.Command, "X", @"C:\Program Files\X\x.exe")).Command);

        var wsl = Ok(pc, new(StartupAddKind.Command, "Linux", @"%SystemRoot%\System32\wsl.exe -d Ubuntu"));
        Assert.Equal(@"%SystemRoot%\System32\wsl.exe -d Ubuntu", wsl.Command);
        Assert.True(wsl.Expandable);

        var unknown = Ok(pc, new(StartupAddKind.Command, "Shell", "ssh -N host"));
        Assert.Equal("ssh -N host", unknown.Command);
        Assert.Contains("PATH", unknown.Note);
        Assert.Contains("not found", Plan(pc, new(StartupAddKind.Command, "Gone", @"C:\Nope\x.exe")).Problem);
        Assert.Contains("full path", Plan(pc, new(StartupAddKind.Command, "Rel", @"sub\x.exe")).Problem);
        Assert.NotNull(Plan(pc, new(StartupAddKind.Command, "Empty", "  ")).Problem);
    }

    [Fact]
    public void AStoreAppIsStartedByItsIdThroughExplorer()
    {
        const string id = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App";
        var pc = Pc();
        var plan = Ok(pc, new(StartupAddKind.StoreApp, "Calculator", id));

        Assert.Equal(StartupAddMethod.RegistryRun, plan.Method);
        Assert.Equal(@"explorer.exe shell:AppsFolder\" + id, plan.Command);
        Assert.Equal(@"explorer.exe shell:AppsFolder\" + id, Ok(pc, new(StartupAddKind.StoreApp, "Calculator", @"shell:AppsFolder\" + id)).Command);

        var folder = Ok(pc, new(StartupAddKind.StoreApp, "Calculator", id, Method: StartupAddMethod.StartupFolder));
        Assert.Equal(@"C:\Windows\explorer.exe", folder.Shortcut!.Target);
        Assert.Equal(@"shell:AppsFolder\" + id, folder.Shortcut.Arguments);

        Assert.Equal(@"explorer.exe shell:AppsFolder\{6D809377-6AF0-444B-8957-A3773F02200E}\Notepad++\notepad++.exe", Ok(pc, new(StartupAddKind.StoreApp, "N", @"{6D809377-6AF0-444B-8957-A3773F02200E}\Notepad++\notepad++.exe")).Command);
        foreach (var bad in new[] { "", "a\"b", "a/b", @"a\b", "a|b" })
            Assert.NotNull(Plan(pc, new(StartupAddKind.StoreApp, "Bad", bad)).Problem);
    }

    // ---- When to run, and where it goes ----

    [Fact]
    public void WhenAnyoneSignsInUsesTheMachineRunKeyAndNeedsAdministratorRights()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program() with { Scope = StartupScope.Machine });
        Assert.Equal(@"HKLM\...\Run", plan.Destination);
        Assert.Equal("run|machine|Run|My App", plan.Id);
        Assert.True(plan.NeedsAdministrator);
    }

    [Fact]
    public void NextSignInOnlyGoesToRunOnce()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        var plan = Ok(pc, Program() with { Trigger = StartupAddTrigger.RunOnce });
        Assert.Equal(StartupAddMethod.RegistryRunOnce, plan.Method);
        Assert.Equal("run|user|RunOnce|My App", plan.Id);
        Assert.Equal(@"HKCU\...\RunOnce", plan.Destination);
        Assert.Equal("run|machine|RunOnce|My App", Ok(pc, Program() with { Trigger = StartupAddTrigger.RunOnce, Scope = StartupScope.Machine }).Id);
    }

    [Fact]
    public void UnlockingGoesToTaskSchedulerWithAnUnlockTrigger()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program() with { Trigger = StartupAddTrigger.AtUnlock });
        Assert.Equal(StartupAddMethod.TaskScheduler, plan.Method);
        Assert.Equal(@"\TidyWindow\My App", plan.Key);
        Assert.Equal(@"task|user|\TidyWindow\My App", plan.Id);
        Assert.Contains("Task Scheduler (\\TidyWindow\\My App)", plan.Destination);
        Assert.Contains("<SessionStateChangeTrigger>", plan.TaskXml);
        Assert.Contains("<StateChange>SessionUnlock</StateChange>", plan.TaskXml);
        Assert.False(plan.NeedsAdministrator);
    }

    [Fact]
    public void StartingBeforeSignInIsAMachineTaskRunningAsTheSystemAccount()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program() with { Trigger = StartupAddTrigger.AtBoot, Scope = StartupScope.User });
        Assert.Equal(StartupScope.Machine, plan.Scope);
        Assert.True(plan.NeedsAdministrator);
        Assert.Equal(@"task|machine|\TidyWindow\My App", plan.Id);
        Assert.Contains("<BootTrigger>", plan.TaskXml);
        Assert.Contains("<UserId>S-1-5-18</UserId>", plan.TaskXml);
        Assert.DoesNotContain("LogonType", plan.TaskXml);
        Assert.Contains("before anyone signs in", plan.Note);
    }

    [Fact]
    public void AnyDelayAndRunningAsAdministratorUseTaskScheduler()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        var delayed = Ok(pc, Program() with { DelaySeconds = 30 });
        Assert.Equal(StartupAddMethod.TaskScheduler, delayed.Method);
        Assert.Contains("<Delay>PT30S</Delay>", delayed.TaskXml);
        Assert.False(delayed.NeedsAdministrator);

        var elevated = Ok(pc, Program() with { RunElevated = true });
        Assert.Equal(StartupAddMethod.TaskScheduler, elevated.Method);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", elevated.TaskXml);
        Assert.Contains("<LogonType>InteractiveToken</LogonType>", elevated.TaskXml);
        Assert.True(elevated.NeedsAdministrator);

        Assert.Contains("<RunLevel>LeastPrivilege</RunLevel>", delayed.TaskXml);
        Assert.Contains("<Delay>PT3600S</Delay>", Ok(pc, Program() with { DelaySeconds = 3600 }).TaskXml);
        Assert.DoesNotContain("<Delay>", Ok(pc, Program() with { RunElevated = true }).TaskXml);
    }

    [Fact]
    public void EveryoneWhoSignsInGetsTheInteractiveGroup()
    {
        var plan = Ok(Pc(@"C:\Apps\my app.exe"), Program() with { Scope = StartupScope.Machine, DelaySeconds = 15 });
        Assert.Equal(StartupScope.Machine, plan.Scope);
        Assert.Equal(@"task|machine|\TidyWindow\My App", plan.Id);
        Assert.Contains("<GroupId>S-1-5-4</GroupId>", plan.TaskXml);
        Assert.DoesNotContain("LogonType", plan.TaskXml);
        Assert.DoesNotContain("<UserId>", plan.TaskXml);
        Assert.True(plan.NeedsAdministrator);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3601)]
    [InlineData(int.MaxValue)]
    public void ADelayOutsideTheRangeIsRefused(int seconds) => Assert.Contains("between 0 and 3600", Plan(Pc(@"C:\Apps\my app.exe"), Program() with { DelaySeconds = seconds }).Problem);

    [Fact]
    public void ChoosingAMethodThatCannotDoWhatWasAskedSaysWhatToChooseInstead()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        pc.Directories.Add(@"C:\Apps");
        foreach (var method in new[] { StartupAddMethod.RegistryRun, StartupAddMethod.RegistryRunOnce, StartupAddMethod.StartupFolder })
        {
            Assert.Contains("Task Scheduler", Plan(pc, Program() with { Method = method, DelaySeconds = 5 }).Problem);
            Assert.Contains("Task Scheduler", Plan(pc, Program() with { Method = method, RunElevated = true }).Problem);
            Assert.Contains("Task Scheduler", Plan(pc, Program() with { Method = method, Trigger = StartupAddTrigger.AtUnlock }).Problem);
            Assert.Contains("Task Scheduler", Plan(pc, Program() with { Method = method, Trigger = StartupAddTrigger.AtBoot }).Problem);
        }
        Assert.Contains("Start in", Plan(pc, Program() with { Method = StartupAddMethod.RegistryRun, WorkingDirectory = @"C:\Apps" }).Problem);
        Assert.Contains("RunOnce", Plan(pc, Program() with { Method = StartupAddMethod.RegistryRun, Trigger = StartupAddTrigger.RunOnce }).Problem);
        Assert.Contains("RunOnce", Plan(pc, Program() with { Method = StartupAddMethod.TaskScheduler, Trigger = StartupAddTrigger.RunOnce }).Problem);
        Assert.Contains("delay or administrator", Plan(pc, Program() with { Trigger = StartupAddTrigger.RunOnce, DelaySeconds = 5 }).Problem);
        Assert.True(Plan(pc, Program() with { Method = StartupAddMethod.TaskScheduler }).Ok);
        Assert.True(Plan(pc, Program() with { Method = StartupAddMethod.RegistryRunOnce }).Ok);
    }

    [Fact]
    public void AStartInFolderGoesToTheStartupFolderOrATask()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        pc.Directories.Add(@"C:\Apps");
        var spec = Program() with { WorkingDirectory = @"""C:\Apps""" };

        var folder = Ok(pc, spec);
        Assert.Equal(StartupAddMethod.StartupFolder, folder.Method);
        Assert.Equal(@"C:\Apps", folder.Shortcut!.WorkingDirectory);
        Assert.Equal(@"C:\Apps\my app.exe", folder.Shortcut.Target);
        Assert.Contains(@"<WorkingDirectory>C:\Apps</WorkingDirectory>", Ok(pc, spec with { Method = StartupAddMethod.TaskScheduler }).TaskXml);
        Assert.Contains("not found", Plan(pc, Program() with { WorkingDirectory = @"C:\Missing" }).Problem);
        Assert.Contains("full path", Plan(pc, Program() with { WorkingDirectory = "rel" }).Problem);
    }

    // ---- Window styles ----

    [Fact]
    public void MinimizedAndMaximizedUseTheShortcutsOwnWindowSetting()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        var minimized = Ok(pc, Program() with { WindowStyle = StartupWindowStyle.Minimized });
        Assert.Equal(StartupAddMethod.StartupFolder, minimized.Method);
        Assert.Equal(7, minimized.Shortcut!.ShowCmd);
        Assert.Equal(3, Ok(pc, Program() with { WindowStyle = StartupWindowStyle.Maximized }).Shortcut!.ShowCmd);
        Assert.Equal(1, Ok(pc, Program() with { WorkingDirectory = "" , Method = StartupAddMethod.StartupFolder }).Shortcut!.ShowCmd);
    }

    [Fact]
    public void AHiddenWindowStartsTheProgramThroughPowerShell()
    {
        var pc = Pc(@"C:\Apps\a.exe", @"C:\Apps\o'brien.exe");
        var plain = Ok(pc, new(StartupAddKind.Program, "A", @"C:\Apps\a.exe", WindowStyle: StartupWindowStyle.Hidden));
        Assert.Equal(StartupAddMethod.RegistryRun, plain.Method);
        Assert.Equal("powershell.exe -NoProfile -WindowStyle Hidden -Command \"Start-Process -FilePath 'C:\\Apps\\a.exe' -WindowStyle Hidden\"", plain.Command);

        var withArguments = Ok(pc, new(StartupAddKind.Program, "A", @"C:\Apps\a.exe", "-x", WindowStyle: StartupWindowStyle.Hidden));
        Assert.Equal("powershell.exe -NoProfile -WindowStyle Hidden -Command \"Start-Process -FilePath 'C:\\Apps\\a.exe' -ArgumentList '-x' -WindowStyle Hidden\"", withArguments.Command);

        var apostrophe = Ok(pc, new(StartupAddKind.Program, "O", @"C:\Apps\o'brien.exe", WindowStyle: StartupWindowStyle.Hidden));
        Assert.Contains("'C:\\Apps\\o''brien.exe'", apostrophe.Command);

        var minimized = Ok(pc, new(StartupAddKind.Program, "A", @"C:\Apps\a.exe", WindowStyle: StartupWindowStyle.Minimized, Method: StartupAddMethod.RegistryRun));
        Assert.EndsWith("-WindowStyle Minimized\"", minimized.Command);

        var shortcut = Ok(pc, new(StartupAddKind.Program, "A", @"C:\Apps\a.exe", WindowStyle: StartupWindowStyle.Hidden, Method: StartupAddMethod.StartupFolder));
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", shortcut.Shortcut!.Target);
        Assert.Equal(7, shortcut.Shortcut.ShowCmd);
    }

    [Theory]
    [InlineData("a b", "\"a b\"")]
    [InlineData("plain", "plain")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData("", "\"\"")]
    public void ArgumentsAreQuotedTheWayWindowsReadsThemBack(string text, string expected) => Assert.Equal(expected, StartupAddBuilder.CommandLineArgument(text));

    // ---- The task definition ----

    private static XElement Settings(string xml) => XDocument.Parse(xml.Split("?>", 2)[1]).Root!.Element(XName.Get("Settings", StartupGuard.TaskNamespace))!;

    [Fact]
    public void ATaskIsAlwaysWrittenWithTheSameSettingsAndTheSameBytes()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        var spec = Program() with { DelaySeconds = 30, WindowStyle = StartupWindowStyle.Hidden };
        var first = Ok(pc, spec).TaskXml;

        Assert.Equal(first, Ok(pc, spec).TaskXml);
        var settings = Settings(first);
        string Value(string name) => settings.Element(XName.Get(name, StartupGuard.TaskNamespace))!.Value;
        Assert.Equal("false", Value("DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value("StopIfGoingOnBatteries"));
        Assert.Equal("PT0S", Value("ExecutionTimeLimit"));
        Assert.Equal("true", Value("AllowStartOnDemand"));
        Assert.Equal("IgnoreNew", Value("MultipleInstancesPolicy"));
        Assert.Equal("true", Value("Hidden"));
        Assert.Equal("true", Value("Enabled"));
        Assert.Contains("<Author>TidyWindow</Author>", first);
        Assert.Equal("false", Settings(Ok(pc, Program() with { DelaySeconds = 30 }).TaskXml).Element(XName.Get("Hidden", StartupGuard.TaskNamespace))!.Value);
    }

    [Fact]
    public void ATaskNeverLeavesTidyWindowsFolder()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        foreach (var name in new[] { "x", "My App", "Cafe", "a.b" })
            Assert.Equal($@"\TidyWindow\{name}", Ok(pc, Program(name: name) with { Method = StartupAddMethod.TaskScheduler }).Key);
        Assert.NotNull(Plan(pc, Program(name: @"..\Microsoft\Windows\x") with { Method = StartupAddMethod.TaskScheduler }).Problem);
        Assert.NotNull(Plan(pc, Program(name: @"\Microsoft\Windows\x") with { Method = StartupAddMethod.TaskScheduler }).Problem);
    }

    [Fact]
    public void ATaskForNoKnownAccountOmitsTheUserAndStillPassesTheGuard()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        pc.UserId = "";
        var plan = Ok(pc, Program() with { DelaySeconds = 5 });
        Assert.DoesNotContain("<UserId>", plan.TaskXml);
        Assert.Null(StartupGuard.TaskDefinitionProblem(plan.TaskXml, plan.Scope));
    }

    [Theory]
    [InlineData(StartupAddTrigger.AtLogon, StartupScope.User, 0, false)]
    [InlineData(StartupAddTrigger.AtLogon, StartupScope.User, 90, false)]
    [InlineData(StartupAddTrigger.AtLogon, StartupScope.User, 30, true)]
    [InlineData(StartupAddTrigger.AtLogon, StartupScope.Machine, 15, false)]
    [InlineData(StartupAddTrigger.AtLogon, StartupScope.Machine, 15, true)]
    [InlineData(StartupAddTrigger.AtUnlock, StartupScope.User, 0, false)]
    [InlineData(StartupAddTrigger.AtUnlock, StartupScope.Machine, 120, true)]
    [InlineData(StartupAddTrigger.AtBoot, StartupScope.Machine, 0, false)]
    [InlineData(StartupAddTrigger.AtBoot, StartupScope.Machine, 300, false)]
    public void EveryGeneratedTaskIsReadBackByTheScannerAndAcceptedByTheGuard(StartupAddTrigger trigger, StartupScope scope, int delay, bool elevated)
    {
        if (!OperatingSystem.IsWindows()) return;
        var pc = Pc(@"C:\Apps\my app.exe");
        var plan = Ok(pc, Program(args: "--go") with { Trigger = trigger, Scope = scope, DelaySeconds = delay, RunElevated = elevated, Method = StartupAddMethod.TaskScheduler });

        Assert.Null(StartupGuard.TaskDefinitionProblem(plan.TaskXml, plan.Scope));
        // A definition for the other kind of list is refused, so a copy of one can never be put back as the other.
        Assert.NotNull(StartupGuard.TaskDefinitionProblem(plan.TaskXml, plan.Scope == StartupScope.User ? StartupScope.Machine : StartupScope.User));

        var read = WindowsStartupSystem.ReadTaskXml(plan.Key, plan.TaskXml);
        Assert.NotNull(read);
        Assert.Equal(trigger == StartupAddTrigger.AtLogon, read.AtLogon);
        Assert.Equal(trigger == StartupAddTrigger.AtBoot, read.AtBoot);
        Assert.Equal(trigger == StartupAddTrigger.AtUnlock, read.AtUnlock);
        Assert.Equal(delay, read.DelaySeconds);
        Assert.Equal(trigger == StartupAddTrigger.AtBoot || elevated, read.Elevated);
        Assert.Equal(@"""C:\Apps\my app.exe""", read.Program);
        Assert.Equal("--go", read.Arguments);
        Assert.True(read.Enabled);
        Assert.Equal("TidyWindow", read.Author);
        Assert.Equal(plan.Scope, StartupGuard.TaskScope(read.RunAs));
    }

    [Fact]
    public void TheScannerReadsEveryWayTaskSchedulerWritesADelay()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(30, WindowsStartupSystem.Seconds("PT30S"));
        Assert.Equal(120, WindowsStartupSystem.Seconds("PT2M"));
        Assert.Equal(5400, WindowsStartupSystem.Seconds("PT1H30M"));
        Assert.Equal(3690, WindowsStartupSystem.Seconds("PT1H1M30S"));
        Assert.Equal(90000, WindowsStartupSystem.Seconds("P1DT1H"));
        Assert.Equal(0, WindowsStartupSystem.Seconds("soon"));
        Assert.Equal(0, WindowsStartupSystem.Seconds(""));
    }

    // ---- Refusals ----

    [Fact]
    public void LineBreaksAndControlCharactersAreRefusedEverywhere()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        pc.Directories.Add(@"C:\Apps");
        foreach (var bad in new[] { "a\r\nb", "a\nb", "a\0b", "a\tb" })
        {
            Assert.NotNull(Plan(pc, Program(@"C:\Apps\my app.exe" + bad)).Problem);
            Assert.NotNull(Plan(pc, Program(args: bad)).Problem);
            Assert.NotNull(Plan(pc, Program() with { WorkingDirectory = @"C:\Apps" + bad }).Problem);
            Assert.NotNull(Plan(pc, new(StartupAddKind.Url, "L", "https://example.com/" + bad)).Problem);
            Assert.NotNull(Plan(pc, new(StartupAddKind.Command, "C", "wt.exe " + bad)).Problem);
            Assert.NotNull(Plan(pc, Program(name: "n" + bad)).Problem);
        }
        // The classic way to slip a second line into a shortcut file.
        Assert.NotNull(Plan(pc, new(StartupAddKind.Url, "L", "https://example.com/\r\nIconFile=C:\\evil.exe")).Problem);
    }

    [Fact]
    public void ValuesThatAreNotUnderstoodOrTooLongAreRefused()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        Assert.NotNull(StartupAddBuilder.Plan(null, pc).Problem);
        Assert.Contains("not understood", Plan(pc, Program() with { Kind = (StartupAddKind)99 }).Problem);
        Assert.Contains("not understood", Plan(pc, Program() with { Trigger = (StartupAddTrigger)42 }).Problem);
        Assert.Contains("not understood", Plan(pc, Program() with { Scope = (StartupScope)7 }).Problem);
        Assert.Contains("not understood", Plan(pc, Program() with { WindowStyle = (StartupWindowStyle)9 }).Problem);
        Assert.Contains("not understood", Plan(pc, Program() with { Method = (StartupAddMethod)9 }).Problem);
        Assert.Contains("too long", Plan(pc, Program(args: new string('a', StartupAddBuilder.MaxText + 1))).Problem);
        Assert.True(Plan(pc, Program(args: new string('a', StartupAddBuilder.MaxText))).Ok);
    }

    [Fact]
    public void AMissingNameAndNullTextAreRefusedWithoutThrowing()
    {
        var pc = Pc(@"C:\Apps\my app.exe");
        Assert.NotNull(Plan(pc, new(StartupAddKind.Program, null!, @"C:\Apps\my app.exe")).Problem);
        Assert.NotNull(Plan(pc, new(StartupAddKind.Program, "N", null!)).Problem);
        Assert.True(Plan(pc, new(StartupAddKind.Program, "N", @"C:\Apps\my app.exe", null!, null!)).Ok);
    }
}

public sealed class StartupAddChangeTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-add-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    private sealed class Relay : IStartupChanger
    {
        public int Calls;
        public Func<StartupRequest, StartupOutcome> Run = _ => new(true);
        public StartupOutcome Change(StartupRequest request) { Calls++; return Run(request); }
    }

    private static StartupRequest Add(StartupAddSpec spec) => new("", true, Action: StartupAction.Add, Add: spec);

    private static FakeStartupPc Pc()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Apps\my app.exe");
        pc.Add(@"C:\Windows\explorer.exe", "Microsoft Corporation");
        pc.Directories.Add(@"C:\Projects");
        return pc;
    }

    private static StartupAddSpec Program(string name = "My App") => new(StartupAddKind.Program, name, @"C:\Apps\my app.exe");

    [Fact]
    public void AnAddedRunItemIsInTheListAndOn()
    {
        var pc = Pc();
        var outcome = new LocalStartupChanger(pc, pc).Change(Add(Program()));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("run|user|Run|My App", outcome.Entry!.Id);
        Assert.True(outcome.Entry.Enabled);
        Assert.Equal(StartupKind.RunKey, outcome.Entry.Kind);
        Assert.Equal(@"""C:\Apps\my app.exe""", outcome.Entry.Command);
        Assert.Single(pc.Runs);
        Assert.Equal("add-run User Run My App False", Assert.Single(pc.Writes));
    }

    [Fact]
    public void AnAddedItemClearsAStaleOffRecordSoItStartsOn()
    {
        var pc = Pc();
        pc.ApprovedState["User|Run|My App"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
        pc.ApprovedState["User|StartupFolder|Docs.lnk"] = StartupApproved.Make(false, DateTimeOffset.UnixEpoch);
        pc.Add(@"C:\Docs\a.txt");
        var changer = new LocalStartupChanger(pc, pc);

        Assert.True(changer.Change(Add(Program())).Entry!.Enabled);
        Assert.True(changer.Change(Add(new(StartupAddKind.Program, "Docs", @"C:\Docs\a.txt"))).Entry!.Enabled);
        Assert.Empty(pc.ApprovedState);
    }

    [Fact]
    public void ARegistryCommandWithAVariableIsStoredExpandable()
    {
        var pc = Pc();
        pc.Add(@"C:\Windows\System32\wsl.exe");
        new LocalStartupChanger(pc, pc).Change(Add(new(StartupAddKind.Command, "Linux", @"%SystemRoot%\System32\wsl.exe -d Ubuntu")));
        Assert.Equal("add-run User Run Linux True", Assert.Single(pc.Writes));
        Assert.True(Assert.Single(pc.Runs).Expandable);
    }

    [Fact]
    public void NothingThatAlreadyExistsIsEverReplaced()
    {
        var pc = Pc();
        pc.Runs.Add(new(StartupScope.User, false, "my app", @"C:\Other\a.exe"));
        var changer = new LocalStartupChanger(pc, pc);

        var duplicate = changer.Change(Add(Program()));
        Assert.False(duplicate.Ok);
        Assert.Contains("already", duplicate.Error);
        Assert.Equal(@"C:\Other\a.exe", Assert.Single(pc.Runs).Command);
        Assert.Empty(pc.Writes);

        var shortcut = Program("Site") with { Kind = StartupAddKind.Url, Target = "https://example.com" };
        Assert.True(changer.Change(Add(shortcut)).Ok);
        Assert.False(changer.Change(Add(shortcut)).Ok);
        Assert.Single(pc.Folder);

        var task = Program("Slow") with { DelaySeconds = 5 };
        if (OperatingSystem.IsWindows())
        {
            Assert.True(changer.Change(Add(task)).Ok);
            Assert.False(changer.Change(Add(task)).Ok);
            Assert.Single(pc.TaskList);
        }
    }

    [Fact]
    public void ARefusedPlanWritesNothingAndSaysWhy()
    {
        var pc = Pc();
        var outcome = new LocalStartupChanger(pc, pc).Change(Add(Program("CON")));
        Assert.False(outcome.Ok);
        Assert.NotEmpty(outcome.Error!);
        Assert.Empty(pc.Writes);
        Assert.False(new LocalStartupChanger(pc, pc).Change(new("", true, Action: StartupAction.Add, Add: null)).Ok);
    }

    [Fact]
    public void TheRequestsOwnIdIsNeverTrustedForWhatIsWritten()
    {
        var pc = Pc();
        var outcome = new LocalStartupChanger(pc, pc).Change(new("task|machine|\\Microsoft\\Windows\\Evil", true, Action: StartupAction.Add, Add: Program()));
        Assert.True(outcome.Ok);
        Assert.Equal("run|user|Run|My App", outcome.Entry!.Id);
        Assert.Empty(pc.TaskList);
    }

    [Fact]
    public void ARequestAcrossThePipeCarriesOnlyTheDescription()
    {
        var spec = new StartupAddSpec(StartupAddKind.Url, "Site", "https://example.com", WindowStyle: StartupWindowStyle.Minimized, Trigger: StartupAddTrigger.AtUnlock, Scope: StartupScope.Machine, DelaySeconds: 30, RunElevated: true, Method: StartupAddMethod.TaskScheduler, UsePowerShell7: true);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var json = JsonSerializer.Serialize(new StartupMessage("set", new StartupRequest("", true, Action: StartupAction.Add, Add: spec)), options);
        var back = JsonSerializer.Deserialize<StartupMessage>(json, options)!;

        Assert.Equal(StartupAction.Add, back.Request!.Action);
        Assert.Equal(spec, back.Request.Add);
        Assert.DoesNotContain("<Task", json);
        Assert.Null(back.Request.Vault);
    }

    [Fact]
    public void AnItemThatNeedsAdministratorRightsIsRefusedWithoutThemAndMadeWithThem()
    {
        var pc = Pc();
        var machine = Program() with { Scope = StartupScope.Machine };
        var plain = new LocalStartupChanger(pc, pc, isAdministrator: () => false);

        Assert.Throws<UnauthorizedAccessException>(() => plain.Change(Add(machine)));
        Assert.Throws<UnauthorizedAccessException>(() => plain.Change(Add(Program() with { RunElevated = true })));
        Assert.Throws<UnauthorizedAccessException>(() => plain.Change(Add(Program() with { Trigger = StartupAddTrigger.AtBoot })));
        Assert.Empty(pc.Writes);
        Assert.True(plain.Change(Add(Program())).Ok);

        Assert.True(new LocalStartupChanger(pc, pc, isAdministrator: () => true).Change(Add(machine)).Ok);
        Assert.Contains(pc.Runs, x => x.Scope == StartupScope.Machine);
    }

    [Fact]
    public void WindowsRefusingAWriteReachesTheCallerAsAnUnauthorizedAccess()
    {
        var pc = Pc();
        pc.DenyWrites = true;
        Assert.Throws<UnauthorizedAccessException>(() => new LocalStartupChanger(pc, pc).Change(Add(Program())));
    }

    [Fact]
    public async Task TheHelperBuildsTheItemItselfFromTheDescriptionItWasSentOverThePipe()
    {
        var pc = Pc();
        // A real pipe and the real host loop, with the same changer the elevated helper uses, over the fake PC.
        using var session = new StartupSession(pipe => StartupHost.RunAsync([StartupHost.Command, pipe], new LocalStartupChanger(pc, pc), () => true, TimeSpan.FromSeconds(20)));
        await session.OpenAsync();
        var spec = new StartupAddSpec(StartupAddKind.Program, "Piped", @"C:\Apps\my app.exe", "--x", Scope: StartupScope.Machine, Trigger: StartupAddTrigger.AtLogon);

        var outcome = session.Change(Add(spec));

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal("run|machine|Run|Piped", outcome.Entry!.Id);
        Assert.Equal(@"""C:\Apps\my app.exe"" --x", Assert.Single(pc.Runs).Command);
        // Whatever the request claims, the helper decides from the description: a refused one is refused there too.
        var refused = session.Change(Add(spec with { Name = "bad\\name" }));
        Assert.False(refused.Ok);
        Assert.Single(pc.Runs);
    }

    [Fact]
    public async Task AnAddRequestToAHelperWithoutAdministratorRightsIsNotApplied()
    {
        var pc = Pc();
        var seen = new List<StartupRequest>();
        using var session = new StartupSession(pipe => StartupHost.RunAsync([StartupHost.Command, pipe], new LocalStartupChanger(pc, pc), () => false, TimeSpan.FromSeconds(20)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.OpenAsync());
        Assert.Empty(pc.Writes); Assert.Empty(seen);
    }

    [Fact]
    public async Task APersonalItemIsAddedWithoutAnyPrompt()
    {
        var pc = Pc();
        var helper = new Relay();
        var unlocks = 0;
        var service = new StartupService(new LocalStartupChanger(pc, pc, isAdministrator: () => false), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));

        var outcome = await service.AddAsync(Program());

        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(0, unlocks); Assert.Equal(0, helper.Calls);
        Assert.Single(pc.Runs);
        Assert.Empty(service.History.All());
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task AnItemNeedingAdministratorRightsGoesThroughTheHelperAfterOnePrompt(bool machine, bool elevated, bool boot)
    {
        var pc = Pc();
        var unlocks = 0;
        var helper = new Relay { Run = r => new LocalStartupChanger(pc, pc).Change(r) };
        var service = new StartupService(new LocalStartupChanger(pc, pc, isAdministrator: () => false), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));
        var spec = Program() with { Scope = machine ? StartupScope.Machine : StartupScope.User, RunElevated = elevated, Trigger = boot ? StartupAddTrigger.AtBoot : StartupAddTrigger.AtLogon };

        var outcome = await service.AddAsync(spec);

        Assert.Equal(1, unlocks); Assert.Equal(1, helper.Calls);
        // The helper builds and checks the item itself from the description it was sent.
        Assert.Equal(OperatingSystem.IsWindows() || machine, outcome.Ok);
    }

    [Fact]
    public async Task DecliningThePromptAddsNothing()
    {
        var pc = Pc();
        var service = new StartupService(new LocalStartupChanger(pc, pc, isAdministrator: () => false), new Relay(), () => throw new OperationCanceledException(), new(folder));

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.AddAsync(Program() with { Scope = StartupScope.Machine }));

        Assert.Empty(pc.Writes); Assert.Empty(pc.Runs); Assert.Empty(service.History.All());
    }

    [Fact]
    public async Task AHelperThatStoppedIsAskedForAgainOnce()
    {
        var pc = Pc();
        var unlocks = 0;
        var helper = new Relay();
        helper.Run = r => helper.Calls == 1 ? throw new IOException("The administrator helper stopped. Try again.") : new LocalStartupChanger(pc, pc).Change(r);
        var service = new StartupService(new LocalStartupChanger(pc, pc, isAdministrator: () => false), helper, () => { unlocks++; return Task.CompletedTask; }, new(folder));

        Assert.True((await service.AddAsync(Program() with { Scope = StartupScope.Machine })).Ok);
        Assert.Equal(2, unlocks);
    }

    [Fact]
    public async Task ARefusedDescriptionComesBackAsAnOutcomeNotAnException()
    {
        var pc = Pc();
        var service = new StartupService(new LocalStartupChanger(pc, pc), new Relay(), () => Task.CompletedTask, new(folder));
        var outcome = await service.AddAsync(Program("a\\b"));
        Assert.False(outcome.Ok);
        Assert.NotEmpty(outcome.Error!);
    }
}

public sealed class StartupAddScanCompatibilityTests
{
    private static FakeStartupPc Pc()
    {
        var pc = new FakeStartupPc();
        pc.Add(@"C:\Windows\explorer.exe", "Microsoft Corporation");
        return pc;
    }

    private static StartupEntry Only(FakeStartupPc pc) => Assert.Single(StartupScan.Run(pc).Entries);

    [Theory]
    [InlineData(@"explorer.exe shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")]
    [InlineData(@"explorer.exe ""shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App""")]
    [InlineData(@"explorer.exe ""https://example.com/a?b=1""")]
    [InlineData(@"""C:\Windows\explorer.exe"" ""obsidian://open?vault=notes""")]
    [InlineData(@"explorer.exe ms-settings:network")]
    public void ExplorerOpeningALinkIsAnOrdinaryItemAndNotPartOfWindows(string command)
    {
        var pc = Pc();
        pc.Runs.Add(new(StartupScope.User, false, "Link", command));

        var entry = Only(pc);

        Assert.Equal(StartupRisk.Optional, entry.Risk);
        Assert.True(entry.CanChange);
        Assert.False(entry.FileMissing);
        Assert.Equal("", entry.ExePath);
    }

    [Fact]
    public void ExplorerOpeningAFolderOrFileIsJudgedByThatFolderOrFile()
    {
        var pc = Pc();
        pc.Add(@"C:\Projects");
        pc.Runs.Add(new(StartupScope.User, false, "Folder", @"explorer.exe ""C:\Projects"""));
        pc.Runs.Add(new(StartupScope.User, false, "Gone", @"explorer.exe ""C:\Gone"""));
        pc.Runs.Add(new(StartupScope.User, false, "Select", @"explorer.exe /select,C:\Projects"));

        var entries = StartupScan.Run(pc).Entries.ToDictionary(x => x.Name);
        Assert.False(entries["Folder"].FileMissing);
        Assert.Equal(@"C:\Projects", entries["Folder"].ExePath);
        Assert.Equal(StartupRisk.Optional, entries["Folder"].Risk);
        Assert.True(entries["Gone"].FileMissing);
        Assert.Equal(@"C:\Projects", entries["Select"].ExePath);
    }

    [Fact]
    public void ExplorerAloneAndTheWindowsShellStayProtected()
    {
        var pc = Pc();
        pc.Runs.Add(new(StartupScope.Machine, false, "Explorer", @"C:\Windows\explorer.exe"));
        pc.Settings.Add(new("Winlogon.Shell", "Windows desktop (Shell)", "explorer.exe", "explorer.exe", "Winlogon"));
        var entries = StartupScan.Run(pc).Entries;
        Assert.All(entries, x => Assert.Equal(StartupRisk.Protected, x.Risk));
        Assert.Equal(2, entries.Count);
    }

    [Fact]
    public void ExplorerRunningAProgramInTheWindowsFolderIsStillProtectedAsThatProgram()
    {
        var pc = Pc();
        pc.Add(@"C:\Windows\System32\notepad.exe", "Microsoft Corporation");
        pc.Runs.Add(new(StartupScope.User, false, "Notepad", @"explorer.exe C:\Windows\System32\notepad.exe"));
        Assert.Equal(StartupRisk.Protected, Only(pc).Risk);
    }

    [Fact]
    public void AShortcutToExplorerWithALinkAndAnInternetShortcutAreNotMissingOrProtected()
    {
        var pc = Pc();
        pc.Folder.Add(new(StartupScope.User, "Calc.lnk", @"C:\Startup\Calc.lnk", @"C:\Windows\explorer.exe", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        pc.Folder.Add(new(StartupScope.User, "Site.url", @"C:\Startup\Site.url", "", "https://example.com"));
        pc.Add(@"C:\Startup\Site.url");

        foreach (var entry in StartupScan.Run(pc).Entries)
        {
            Assert.Equal(StartupRisk.Optional, entry.Risk);
            Assert.False(entry.FileMissing);
        }
    }

    [Fact]
    public void AFolderShortcutIsNotCalledMissingWhenTheFolderIsThere()
    {
        var pc = Pc();
        pc.Add(@"C:\Projects");
        pc.Folder.Add(new(StartupScope.User, "Work.lnk", @"C:\Startup\Work.lnk", @"C:\Projects", ""));
        Assert.False(Only(pc).FileMissing);
    }

    private static ScheduledStartup Task(string path, string program, string arguments, int delay = 0, bool elevated = false) =>
        new(path, path[(path.LastIndexOf('\\') + 1)..], "", "TidyWindow", true, program, arguments, true, false, "S-1-5-21-1-2-3-1001", DelaySeconds: delay, Elevated: elevated);

    [Fact]
    public void ATaskThatOpensALinkIsListedUnlessItSitsAmongWindowsOwnTasks()
    {
        var pc = Pc();
        pc.TaskList.Add(Task(@"\TidyWindow\Calc", "explorer.exe", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        pc.TaskList.Add(Task(@"\Microsoft\Windows\Shell\Open", "explorer.exe", @"shell:AppsFolder\X!App"));

        var result = StartupScan.Run(pc);

        var entry = Assert.Single(result.Entries);
        Assert.Equal(@"\TidyWindow\Calc", entry.Key);
        Assert.Equal(StartupRisk.Optional, entry.Risk);
        Assert.False(entry.FileMissing);
        Assert.Equal(1, result.WindowsTasks);
    }

    [Fact]
    public void ADelayAndAdministratorRightsShowInWhenATaskRuns()
    {
        var pc = Pc();
        pc.TaskList.Add(Task(@"\TidyWindow\Slow", "explorer.exe", @"""https://example.com""", delay: 30, elevated: true));
        pc.TaskList.Add(Task(@"\TidyWindow\Plain", "explorer.exe", @"""https://example.org"""));
        pc.TaskList.Add(Task(@"\TidyWindow\Long", "explorer.exe", @"""https://example.net""", delay: 120));

        var entries = StartupScan.Run(pc).Entries.ToDictionary(x => x.Name);
        Assert.Equal("Scheduled task, runs at sign-in, after 30 seconds, as administrator", entries["Slow"].Location);
        Assert.Equal("Scheduled task, runs at sign-in", entries["Plain"].Location);
        Assert.Equal("Scheduled task, runs at sign-in, after 2 minutes", entries["Long"].Location);
    }

    [Fact]
    public void EveryoneWhoSignsInIsAMachineWideTaskButAGroupOfUsersStaysAPersonalOne()
    {
        Assert.Equal(StartupScope.Machine, StartupGuard.TaskScope("S-1-5-4"));
        Assert.Equal(StartupScope.Machine, StartupGuard.TaskScope(@"NT AUTHORITY\INTERACTIVE"));
        Assert.Equal(StartupScope.Machine, StartupGuard.TaskScope("S-1-5-18"));
        Assert.Equal(StartupScope.User, StartupGuard.TaskScope("S-1-5-32-545"));
        Assert.Equal(StartupScope.User, StartupGuard.TaskScope("Users"));
        Assert.Equal(StartupScope.User, StartupGuard.TaskScope(""));
    }

    [Fact]
    public void AnAddedItemOfEveryKindIsFoundByTheScanUnderTheIdThePlanPromised()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pc = Pc();
        pc.Add(@"C:\Apps\my app.exe");
        pc.Add(@"C:\Apps\wt.exe");
        pc.Add(@"C:\Docs\a.txt");
        pc.Directories.Add(@"C:\Projects");
        var changer = new LocalStartupChanger(pc, pc);
        var specs = new StartupAddSpec[]
        {
            new(StartupAddKind.Program, "Prog", @"C:\Apps\my app.exe"),
            new(StartupAddKind.Program, "Doc", @"C:\Docs\a.txt"),
            new(StartupAddKind.Url, "Site", "https://example.com"),
            new(StartupAddKind.Folder, "Work", @"C:\Projects"),
            new(StartupAddKind.Command, "Cmd", "wt.exe"),
            new(StartupAddKind.StoreApp, "Calc", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
            new(StartupAddKind.Program, "Later", @"C:\Apps\my app.exe", DelaySeconds: 20),
            new(StartupAddKind.Program, "Unlock", @"C:\Apps\my app.exe", Trigger: StartupAddTrigger.AtUnlock),
            new(StartupAddKind.Program, "Once", @"C:\Apps\my app.exe", Trigger: StartupAddTrigger.RunOnce),
            new(StartupAddKind.Program, "Boot", @"C:\Apps\my app.exe", Trigger: StartupAddTrigger.AtBoot),
        };
        foreach (var spec in specs)
        {
            var plan = StartupAddBuilder.Plan(spec, pc);
            Assert.True(plan.Ok, $"{spec.Name}: {plan.Problem}");
            var outcome = changer.Change(new("", true, Action: StartupAction.Add, Add: spec));
            Assert.True(outcome.Ok, $"{spec.Name}: {outcome.Error}");
            Assert.Equal(plan.Id, outcome.Entry!.Id);
            Assert.NotNull(StartupScan.Find(pc, plan.Id));
            Assert.Contains(StartupScan.Run(pc).Entries, x => x.Id == plan.Id);
        }
        Assert.Equal(specs.Length, StartupScan.Run(pc).Entries.Count);
    }
}

public sealed class StartupAppCatalogTests
{
    [Theory]
    [InlineData("Uninstall Foo", @"C:\x\foo.exe", "")]
    [InlineData("Foo", @"C:\x\unins000.exe", "")]
    [InlineData("Foo", @"C:\Windows\System32\msiexec.exe", "/x {GUID}")]
    [InlineData("Foo", @"C:\x\foo.exe", "--uninstall")]
    [InlineData("Foo Help", @"C:\x\foo.exe", "")]
    [InlineData("Foo Readme", @"C:\x\foo.exe", "")]
    [InlineData("Foo Release Notes", @"C:\x\foo.exe", "")]
    [InlineData("Foo Website", @"C:\x\foo.exe", "")]
    [InlineData("Foo", @"C:\x\foo.chm", "")]
    [InlineData("Foo", @"C:\x\foo.pdf", "")]
    [InlineData("Foo", @"C:\x\foo.url", "")]
    [InlineData("Foo", "", "")]
    public void ShortcutsThatAreNotAnAppAreLeftOut(string name, string target, string arguments) => Assert.True(StartupAppFilter.IsNoise(name, target, arguments));

    [Theory]
    [InlineData("Visual Studio Code", @"C:\x\Code.exe", "")]
    [InlineData("Spotify", @"C:\x\Spotify.exe", "")]
    [InlineData("Task Scheduler", @"C:\Windows\System32\taskschd.msc", "")]
    [InlineData("Chrome App", @"C:\x\chrome_proxy.exe", "--profile-directory=Default --app-id=abc")]
    [InlineData("Backup", @"C:\x\run.bat", "")]
    [InlineData("Helper", @"C:\x\helper.exe", "")]
    public void RealAppsAreKept(string name, string target, string arguments) => Assert.False(StartupAppFilter.IsNoise(name, target, arguments));

    [Theory]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", true)]
    [InlineData("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", true)]
    [InlineData(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Notepad++\notepad++.exe", false)]
    [InlineData("Chrome", false)]
    [InlineData("", false)]
    public void OnlyPackagedAppsAreStoreApps(string id, bool store) => Assert.Equal(store, StartupAppFilter.IsStoreAppId(id));

    [Fact]
    public void AnAppSaysWhatKindItIsAndWhatToCompareItWith()
    {
        var desktop = new StartupApp("Code", "Microsoft", StartupAppKind.Desktop, @"C:\x\Code.exe", "", "");
        var store = new StartupApp("Calc", "Microsoft", StartupAppKind.Store, "", "", "", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App");
        Assert.Equal("Desktop app", desktop.TypeLabel);
        Assert.Equal("Store app", store.TypeLabel);
        Assert.Equal(@"C:\x\Code.exe", desktop.Key);
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", store.Key);
    }
}

public sealed class StartupAddWindowsTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tw-addwin-" + Guid.NewGuid().ToString("N"));
    public StartupAddWindowsTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    [Fact]
    public void AFolderIsNotCalledAMissingFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var system = new WindowsStartupSystem();
        var facts = system.Describe(folder);
        Assert.True(facts.Exists);
        Assert.Equal(StartupTrust.Unknown, facts.Trust);
        Assert.False(system.Describe(Path.Combine(folder, "nothing")).Exists);
        Assert.True(system.DirectoryExists(folder));
        Assert.False(system.DirectoryExists(Path.Combine(folder, "nothing")));
        Assert.NotEmpty(system.CurrentUserId);
    }

    [Fact]
    public void TheRealCatalogReadsTheStartMenuAndTheStoreAppsWithoutFailing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var apps = new WindowsStartupAppCatalog(new WindowsStartupSystem()).Apps();

        // Reading the Apps folder goes straight into COM, so this also guards against a wrong interface layout, which crashes the whole process.
        Assert.All(apps.Where(x => x.Kind == StartupAppKind.Store), x => { Assert.True(StartupAppFilter.IsStoreAppId(x.AppId)); Assert.NotEmpty(x.Name); });
        Assert.All(apps.Where(x => x.Kind == StartupAppKind.Desktop), x => { Assert.NotEmpty(x.Target); Assert.False(StartupAppFilter.IsNoise(x.Name, x.Target, x.Arguments)); });
        Assert.Equal(apps.Count, apps.Select(x => x.Kind + "|" + x.Key + "|" + x.Arguments).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(apps.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => x.Name), apps.Select(x => x.Name));
    }

    [Fact]
    public void ASavedShortcutIsReadBackAsAnApp()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var file = Path.Combine(folder, "Probe App.lnk");
        WindowsStartupSystem.SaveShortcut(file, new(false, target, "/k", folder, 1, ""));

        var app = new WindowsStartupAppCatalog(new WindowsStartupSystem()).ReadShortcut(file);

        Assert.NotNull(app);
        Assert.Equal("Probe App", app.Name);
        Assert.Equal(target, app.Target, ignoreCase: true);
        Assert.Equal("/k", app.Arguments);
        Assert.Equal(folder, app.WorkingDirectory, ignoreCase: true);
        Assert.Null(new WindowsStartupAppCatalog(new WindowsStartupSystem()).ReadShortcut(Path.Combine(folder, "missing.lnk")));
        Assert.Null(new WindowsStartupAppCatalog(new WindowsStartupSystem()).ReadShortcut(target));
    }

    [Fact]
    public void AShortcutBuiltForTheStartupFolderIsReadBackExactly()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var file = Path.Combine(folder, "t.lnk");

        WindowsStartupSystem.SaveShortcut(file, new(false, target, "/c echo hi", folder, 7, ""));
        var (read, arguments, work) = WindowsStartupSystem.ShortcutDetails(file);

        Assert.Equal(target, read, ignoreCase: true);
        Assert.Equal("/c echo hi", arguments);
        Assert.Equal(folder, work, ignoreCase: true);
        Assert.Null(StartupGuard.FolderItemProblem("t.lnk", File.ReadAllBytes(file)));
    }
}
