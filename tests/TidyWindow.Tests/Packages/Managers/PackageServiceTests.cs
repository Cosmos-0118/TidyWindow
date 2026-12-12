using System.Diagnostics;
using System.Runtime.Versioning;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The administrator helper's service operations: it takes package full names and nothing else, and only touches services that run from inside a plain package folder.</summary>
[SupportedOSPlatform("windows")]
[Collection("Processes")]
public sealed class PackageServiceTests : IDisposable
{
    private const string Claude = "Claude_18.57950.2.0_x64__pzs8sxrjxfjjc";
    private const string Other = "Other_1.0.0.0_x64__pzs8sxrjxfjjc";

    private readonly string folder = Path.Combine(Path.GetTempPath(), "TidyWindow-PackageServices-Tests", Guid.NewGuid().ToString("N"));
    private string Apps => Path.Combine(folder, "WindowsApps");

    public PackageServiceTests()
    {
        Directory.CreateDirectory(Path.Combine(Apps, Claude, "app", "resources"));
        Directory.CreateDirectory(Path.Combine(Apps, Other, "app"));
        Directory.CreateDirectory(Path.Combine(Apps, Claude + "-evil"));
    }

    public void Dispose() { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    private string Exe(string package, string name = @"app\resources\cowork-svc.exe") => Path.Combine(Apps, package, name);

    private sealed class FakeServices : IServiceBackend
    {
        public List<ServiceInfo> All = [];
        public HashSet<string> Running_ = new(StringComparer.OrdinalIgnoreCase), Refuse = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Stopped = [], Started = [];
        public IReadOnlyList<ServiceInfo> Running() => [.. All.Where(x => Running_.Contains(x.Name))];
        public ServiceInfo? Find(string name) => All.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        public bool Stop(string name, TimeSpan wait) { Stopped.Add(name); return !Refuse.Contains(name) && Running_.Remove(name); }
        public bool Start(string name) { Started.Add(name); return Running_.Add(name); }
    }

    private FakeServices Services()
    {
        var fake = new FakeServices
        {
            All =
            [
                new("CoworkVMService", "Claude", $"\"{Exe(Claude)}\" --service", true),
                new("ManualHelper", "Helper", Exe(Claude, @"app\helper.exe"), false),
                new("OtherService", "Other", Exe(Other, @"app\other.exe"), true),
                new("Svchost", "Windows", @"C:\Windows\System32\svchost.exe -k netsvcs", true),
                new("Sneaky", "Sneaky", $"\"{Apps}\\{Claude}\\..\\{Other}\\app\\other.exe\"", true),
                new("Lookalike", "Lookalike", Path.Combine(Apps, Claude + "-evil", "x.exe"), true)
            ]
        };
        foreach (var service in fake.All) fake.Running_.Add(service.Name);
        return fake;
    }

    private PackageServiceOps Ops(FakeServices fake) => new(fake, Apps) { StopWait = TimeSpan.FromMilliseconds(10) };

    // ---- What counts as a package full name ----

    [Theory]
    [InlineData(Claude, true)]
    [InlineData("Claude_8.19396.0.0_x64__pzs8sxrjxfjjc", true)]
    [InlineData("Microsoft.WindowsTerminal_1.20.1.0_x64__8wekyb3d8bbwe", true)]
    [InlineData("Pkg_1.0.0.0_neutral_split.scale-100_8wekyb3d8bbwe", false)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("Claude", false)]
    [InlineData(@"..\Claude_18.57950.2.0_x64__pzs8sxrjxfjjc", false)]
    [InlineData("Claude_18.57950.2.0_x64__pzs8sxrjxfjjc\\..", false)]
    [InlineData("Claude_18.57950.2.0_x64__pzs8sxrjxfjjc/x", false)]
    [InlineData("Claude_18.57950.2.0_x64__pzs8sxrjxfjjc\n", false)]
    [InlineData(@"C:\Program Files\WindowsApps\Claude_18.57950.2.0_x64__pzs8sxrjxfjjc", false)]
    [InlineData("Claude_18.57950.2.0_x64__pzs8sxrjxfjj", false)]
    public void OnlyAPackageFullNameIsOne(string name, bool valid) => Assert.Equal(valid, PackageFullName.IsValid(name));

    [Fact]
    public void ANullNameIsNotAPackageFullName() => Assert.False(PackageFullName.IsValid(null));

    // ---- A service's program ----

    [Theory]
    [InlineData(@"""C:\Program Files\WindowsApps\Pkg\app\svc.exe"" --run", @"C:\Program Files\WindowsApps\Pkg\app\svc.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Pkg\app\svc.exe /x", @"C:\Program Files\WindowsApps\Pkg\app\svc.exe")]
    [InlineData(@"\??\C:\Program Files\WindowsApps\Pkg\svc.exe", @"C:\Program Files\WindowsApps\Pkg\svc.exe")]
    [InlineData(@"C:\Apps\Pkg\..\Other\x.exe", @"C:\Apps\Other\x.exe")]
    public void ThePathOfAServicesProgramIsReadFromItsImagePath(string raw, string expected) => Assert.Equal(expected, ServiceImagePath.Parse(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("svc.exe")]
    [InlineData("\"C:\\unterminated\\svc.exe")]
    public void AnImagePathThatNamesNoFullPathIsNotAProgram(string? raw) => Assert.Null(ServiceImagePath.Parse(raw));

    [Fact]
    public void AProgramIsInsideAFolderOnlyWhenItReallyIs()
    {
        Assert.True(ServiceImagePath.IsInside(@"C:\Apps\Pkg\a\x.exe", @"C:\Apps\Pkg"));
        Assert.False(ServiceImagePath.IsInside(@"C:\Apps\Pkg-evil\x.exe", @"C:\Apps\Pkg"));
        Assert.False(ServiceImagePath.IsInside(@"C:\Apps\Pkg\..\Other\x.exe", @"C:\Apps\Pkg"));
        Assert.False(ServiceImagePath.IsInside(@"C:\Apps\Pkg", @"C:\Apps\Pkg"));
    }

    // ---- Where a package is ----

    [Fact]
    public void APackageNotInThePersonsOwnListIsFoundInTheMachineWideFolder()
    {
        Assert.Equal(Path.Combine(Apps, Claude), PackageFolders.Resolve(Claude, _ => null, Apps));
        Assert.Equal(@"C:\From\Registry", PackageFolders.Resolve(Claude, _ => @"C:\From\Registry", Apps));
        Assert.Null(PackageFolders.Resolve("Missing_1.0.0.0_x64__pzs8sxrjxfjjc", _ => null, Apps));
    }

    [Fact]
    public void AFolderIsNeverResolvedFromAnythingButAFullName()
    {
        Directory.CreateDirectory(Path.Combine(folder, "Escape"));
        Assert.Null(PackageFolders.Resolve(@"..\Escape", _ => null, Apps));
        Assert.Null(PackageFolders.Resolve("..", _ => null, Apps));
        Assert.Null(PackageFolders.Resolve(null, _ => null, Apps));
        Assert.Null(PackageFolders.Resolve(@"C:\Windows", _ => @"C:\Windows", Apps));
    }

    // ---- Stopping ----

    [Fact]
    public void OnlyServicesThatRunFromInsideThePackageFolderAreStopped()
    {
        var fake = Services();
        var reply = Ops(fake).Stop(new([Claude]));

        Assert.Equal(["CoworkVMService", "ManualHelper"], reply.Done.Select(x => x.ServiceName));
        Assert.Empty(reply.Failed);
        Assert.Equal(["CoworkVMService", "ManualHelper"], fake.Stopped);
        // What it reports lets the app put back only what Windows starts by itself.
        Assert.True(reply.Done.Single(x => x.ServiceName == "CoworkVMService").AutoStart);
        Assert.False(reply.Done.Single(x => x.ServiceName == "ManualHelper").AutoStart);
    }

    [Fact]
    public void AServiceThatDoesNotStopIsReportedAsStillRunning()
    {
        var fake = Services(); fake.Refuse.Add("CoworkVMService");
        var reply = Ops(fake).Stop(new([Claude]));
        Assert.Equal(["CoworkVMService"], reply.Failed.Select(x => x.ServiceName));
        Assert.Equal(["ManualHelper"], reply.Done.Select(x => x.ServiceName));
    }

    [Fact]
    public void ANotInstalledPackageHasNothingToStop()
    {
        var fake = Services();
        var reply = Ops(fake).Stop(new(["Missing_1.0.0.0_x64__pzs8sxrjxfjjc"]));
        Assert.Empty(reply.Done); Assert.Empty(reply.Failed); Assert.Empty(fake.Stopped);
    }

    public static TheoryData<string[]?> BadPackages() => new()
    {
        null, new string[0], new[] { "Claude" }, new[] { @"..\Other_1.0.0.0_x64__pzs8sxrjxfjjc" }, new[] { Claude, ".." }, new[] { @"C:\Windows\System32" },
        new[] { Claude + @"\..\" + Other }, Enumerable.Range(0, 9).Select(i => $"P{i}_1.0.0.0_x64__pzs8sxrjxfjjc").ToArray()
    };

    [Theory]
    [MemberData(nameof(BadPackages))]
    public void AnythingButPackageFullNamesIsRefusedAndNothingIsStoppedOrStarted(string[]? packages)
    {
        var fake = Services();
        var ops = Ops(fake);
        Assert.Throws<PackageHostException>(() => ops.Stop(new(packages!)));
        Assert.Throws<PackageHostException>(() => ops.Start(new(packages!, ["CoworkVMService"])));
        Assert.Throws<PackageHostException>(() => ops.Stop(null));
        Assert.Empty(fake.Stopped); Assert.Empty(fake.Started);
    }

    [Fact]
    public void APackageFolderThatIsALinkIsRefused()
    {
        var target = Path.Combine(folder, "Elsewhere");
        Directory.CreateDirectory(target);
        var linked = "Linked_1.0.0.0_x64__pzs8sxrjxfjjc";
        var make = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(Apps, linked)}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        make.WaitForExit();
        Assert.Equal(0, make.ExitCode);
        var fake = Services();
        Assert.Throws<PackageHostException>(() => Ops(fake).Stop(new([linked])));
        Assert.Empty(fake.Stopped);
    }

    // ---- Starting again ----

    [Fact]
    public void AServiceIsStartedOnlyWhileItStillRunsFromThePackageFolder()
    {
        var fake = Services();
        foreach (var name in fake.Running_.ToList()) fake.Running_.Remove(name);
        var reply = Ops(fake).Start(new([Claude], ["CoworkVMService", "OtherService", "Svchost", "Sneaky", "Lookalike", "NoSuchService"]));

        Assert.Equal(["CoworkVMService"], reply.Done.Select(x => x.ServiceName));
        Assert.Equal(["CoworkVMService"], fake.Started);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"a\b")]
    [InlineData("a/b")]
    [InlineData("a\u0001b")]
    public void AServiceNameThatIsNotOneIsRefused(string? name)
    {
        var fake = Services();
        Assert.Throws<PackageHostException>(() => Ops(fake).Start(new([Claude], [name!])));
        Assert.Throws<PackageHostException>(() => Ops(fake).Start(new([Claude])));
        Assert.Throws<PackageHostException>(() => Ops(fake).Start(new([Claude], [])));
        Assert.Empty(fake.Started);
    }

    // ---- Over the helper's pipe ----

    private PackageSession Session(FakeServices fake, bool admin = true) =>
        new(pipe => PackageHost.RunAsync([PackageHost.Command, pipe], new PackagePlanner(), new NeverRuns(), () => admin, TimeSpan.FromSeconds(30), Ops(fake)));

    private sealed class NeverRuns : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => throw new InvalidOperationException("The helper must not run a command for a services request.");
    }

    [Fact]
    public async Task TheAppStopsAndStartsThePackagesServicesThroughTheHelper()
    {
        var fake = Services();
        using var session = Session(fake);
        await session.OpenAsync();
        var controller = new PackageSessionServices(session);

        var stopped = await controller.StopPackageServicesAsync([Claude], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["CoworkVMService", "ManualHelper"], stopped.Done.Select(x => x.ServiceName));
        Assert.True(stopped.Done[0].AutoStart);

        var started = await controller.StartPackageServicesAsync([Claude], ["CoworkVMService"], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["CoworkVMService"], started.Done.Select(x => x.ServiceName));
        Assert.Equal(["CoworkVMService"], fake.Started);
    }

    [Fact]
    public async Task TheHelperRefusesAHostileRequestAndStaysUsable()
    {
        var fake = Services();
        using var session = Session(fake);
        await session.OpenAsync();
        var controller = new PackageSessionServices(session);

        await Assert.ThrowsAsync<PackageHostException>(() => controller.StopPackageServicesAsync([@"..\..\Windows"], CancellationToken.None));
        await Assert.ThrowsAsync<PackageHostException>(() => controller.StartPackageServicesAsync([Claude], [@"..\x"], CancellationToken.None));
        await Assert.ThrowsAsync<PackageHostException>(() => session.ServicesAsync(new("stop-package-services")));
        Assert.Empty(fake.Stopped); Assert.Empty(fake.Started);

        // The same helper still answers a good request.
        Assert.NotEmpty((await controller.StopPackageServicesAsync([Claude], CancellationToken.None)).Done);
    }

    [Fact]
    public async Task OnlyServicesRequestsAreAcceptedByTheServicesCall()
    {
        using var session = Session(Services());
        await session.OpenAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => session.ServicesAsync(new("package")));
    }
}
