using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>Project folders: what counts as a rebuildable build output, and the proof that nothing else is ever offered.</summary>
public sealed class ProjectArtifactDiscoveryTests : IDisposable
{
    private const string Tag = "Signature: 8a477f597d28d172789f06886806bc55\n# This file is a cache directory tag created by a build tool.\n";
    private static readonly DateTime Now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "tw-projects-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Dictionary<string, string> variables;

    public ProjectArtifactDiscoveryTests()
    {
        var profile = Path.Combine(root, "Users", "me");
        variables = new(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = profile, ["LOCALAPPDATA"] = Path.Combine(profile, "AppData", "Local"), ["APPDATA"] = Path.Combine(profile, "AppData", "Roaming"),
            ["TEMP"] = Path.Combine(profile, "AppData", "Local", "Temp"), ["WINDIR"] = Path.Combine(root, "Windows"), ["PROGRAMDATA"] = Path.Combine(root, "ProgramData"),
            ["ProgramFiles"] = Path.Combine(root, "Program Files"), ["SYSTEMDRIVE"] = root
        };
        Directory.CreateDirectory(Dev);
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    private string Dev => Path.Combine(root, "Users", "me", "Developer");

    private CleanupContext Context(GitTrackedCheck? git = null) => new()
    {
        Variable = name => variables.GetValueOrDefault(name), IsAdministrator = false, Now = () => Now, RunningProcesses = () => new HashSet<string>(), Parallelism = 4,
        // Hermetic by default: Git is "not installed", so only the checks of the engine itself are in play. Tests of the guard say otherwise.
        GitTracked = git ?? ((_, _, _) => GitTrackedResult.Unavailable)
    };

    private ProjectArtifactDiscovery Discovery(GitTrackedCheck? git = null) => new(Context(git));

    private static string P(string relative) => relative.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>A file inside the developer folder, with its folders.</summary>
    private string F(string relative, string text = "x")
    {
        var path = Path.Combine(Dev, P(relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string D(string relative) => Directory.CreateDirectory(Path.Combine(Dev, P(relative))).FullName;

    private IReadOnlyList<ProjectArtifacts> Run(GitTrackedCheck? git = null, params string[] folders) =>
        Discovery(git).Discover(folders.Length == 0 ? [Dev] : folders, 2, false);

    /// <summary>The folders found, relative to the developer folder, in order.</summary>
    private string[] Found(GitTrackedCheck? git = null, params string[] folders) =>
        Run(git, folders).SelectMany(x => x.Roots).Select(x => Path.GetRelativePath(Dev, x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    private static string[] Expect(params string[] relative) => relative.Select(P).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

    // ---- Every ecosystem, found by its proof ----

    [Fact]
    public void RustTargetIsFoundByItsCacheTagOrItsOwnFiles()
    {
        F("tagged/Cargo.toml"); F("tagged/target/CACHEDIR.TAG", Tag); F("tagged/target/debug/a.o");
        F("info/Cargo.toml"); F("info/target/.rustc_info.json");
        F("lock/Cargo.toml"); F("lock/target/.cargo-lock");
        Assert.Equal(Expect("tagged/target", "info/target", "lock/target"), Found());
    }

    [Fact]
    public void DotNetObjAndBinAreFoundWhenTheyHoldTheBuildsOwnFiles()
    {
        F("app/App.csproj"); F("app/Program.cs");
        F("app/obj/project.assets.json"); F("app/bin/Debug/net8.0/App.dll");
        F("fs/Lib.fsproj"); F("fs/obj/Debug/net8.0/Lib.AssemblyInfo.fs"); F("fs/bin/Release/net8.0/Lib.deps.json");
        F("vb/Old.vbproj"); F("vb/obj/Old.csproj.nuget.dgspec.json"); F("vb/bin/Debug/Old.pdb");
        Assert.Equal(Expect("app/obj", "app/bin", "fs/obj", "fs/bin", "vb/obj", "vb/bin"), Found());
    }

    [Theory]
    [InlineData("project.nuget.cache")]
    [InlineData("Old.csproj.nuget.dgspec.json")]
    [InlineData("App.csproj.FileListAbsolute.txt")]
    public void DotNetObjIsProvedByAnyOfItsFiles(string proof)
    {
        F("app/App.csproj"); F("app/obj/" + proof);
        Assert.Equal(Expect("app/obj"), Found());
    }

    [Fact]
    public void DotNetBinNeedsNoConfigurationFolderWhenItsObjIsVerified()
    {
        F("app/App.csproj"); F("app/obj/project.assets.json"); F("app/bin/tool.exe");
        Assert.Equal(Expect("app/obj", "app/bin"), Found());
    }

    [Fact]
    public void NodeModulesIsFoundByTheMarkersOfItsPackageManagerOrByAnInstalledPackage()
    {
        F("npm/package.json"); F("npm/node_modules/.package-lock.json"); F("npm/node_modules/left-pad/index.js");
        F("pnpm/package.json"); F("pnpm/node_modules/.modules.yaml");
        F("yarn/package.json"); F("yarn/node_modules/.yarn-integrity");
        F("binary/package.json"); F("binary/node_modules/.bin/tsc.cmd");
        F("pkg/package.json"); F("pkg/node_modules/left-pad/package.json");
        F("scoped/package.json"); F("scoped/node_modules/@types/node/package.json");
        Assert.Equal(Expect("npm/node_modules", "pnpm/node_modules", "yarn/node_modules", "binary/node_modules", "pkg/node_modules", "scoped/node_modules"), Found());
    }

    [Theory]
    [InlineData(".next", "BUILD_ID")]
    [InlineData(".next", "cache/")]
    [InlineData(".nuxt", "nuxt.d.ts")]
    [InlineData(".nuxt", "dist/")]
    [InlineData(".svelte-kit", "generated/")]
    [InlineData(".svelte-kit", "tsconfig.json")]
    [InlineData(".astro", "types.d.ts")]
    [InlineData(".astro", "collections/")]
    [InlineData(".turbo", "cache/")]
    [InlineData(".turbo", "daemon/")]
    public void FrameworkCachesAreFoundByWhatTheFrameworkPutsInThem(string folder, string proof)
    {
        F("web/package.json");
        if (proof.EndsWith('/')) D($"web/{folder}/{proof}"); else F($"web/{folder}/{proof}");
        Assert.Equal(Expect($"web/{folder}"), Found());
    }

    [Fact]
    public void BundlerAndToolCachesNeedTheirProject()
    {
        F("a/package.json"); F("a/.parcel-cache/data.mdb"); F("a/.vite/deps/x.js");
        F("b/package.json"); F("b/.angular/cache/17.0/x.bin");
        F("c/angular.json"); F("c/.angular/cache/y.bin");
        F("d/nx.json"); F("d/.nx/cache/z.bin");
        F("e/package.json"); F("e/.nx/cache/z.bin");
        Assert.Equal(Expect("a/.parcel-cache", "a/.vite", "b/.angular/cache", "c/.angular/cache", "d/.nx/cache", "e/.nx/cache"), Found());
    }

    [Fact]
    public void CMakeOutOfSourceBuildsAreFoundIncludingVisualStudiosPresetFolders()
    {
        F("lib/CMakeLists.txt"); F("lib/build/CMakeCache.txt"); D("lib/build/CMakeFiles");
        F("app/CMakeLists.txt"); F("app/out/build/x64-debug/CMakeCache.txt"); D("app/out/build/x64-debug/CMakeFiles");
        F("deep/CMakeLists.txt"); F("deep/build-release/CMakeCache.txt"); D("deep/build-release/CMakeFiles");
        Assert.Equal(Expect("lib/build", "app/out/build/x64-debug", "deep/build-release"), Found());
    }

    [Fact]
    public void GradleBuildsAreFoundByTheirCachesAndOutputs()
    {
        F("g/build.gradle.kts"); D("g/.gradle/caches"); F("g/build/classes/java/main/A.class");
        F("v/settings.gradle"); F("v/.gradle/8.5/fileHashes/fileHashes.bin");
        F("t/build.gradle"); D("t/build/tmp"); D("t/build/outputs");
        Assert.Equal(Expect("g/.gradle", "g/build", "v/.gradle", "t/build"), Found());
    }

    [Fact]
    public void MavenTargetIsFoundByItsStatusFolders()
    {
        F("m/pom.xml"); F("m/target/classes/A.class"); F("m/target/maven-status/x.lst");
        F("n/pom.xml"); F("n/target/generated-sources/x.java");
        Assert.Equal(Expect("m/target", "n/target"), Found());
    }

    [Fact]
    public void DartAndFlutterFoldersAreFound()
    {
        F("d/pubspec.yaml"); F("d/.dart_tool/package_config.json"); F("d/build/app/x.bin");
        F("f/pubspec.yaml"); F("f/build/.last_build_id");
        Assert.Equal(Expect("d/.dart_tool", "d/build", "f/build"), Found());
    }

    [Fact]
    public void PythonCachesAreFoundButNeverVirtualEnvironments()
    {
        F("py/main.py"); F("py/__pycache__/main.cpython-312.pyc"); F("py/__pycache__/util.cpython-312.opt-1.pyo");
        F("py/.pytest_cache/README.md"); D("py/.pytest_cache/v");
        F("py/.mypy_cache/CACHEDIR.TAG", Tag); F("py/.mypy_cache/3.12/x.json");
        F("py/.ruff_cache/CACHEDIR.TAG", Tag);
        F("py/pyproject.toml"); F("py/.tox/py312/lib/x.txt");
        F("nox/noxfile.py"); F("nox/.nox/tests/x.txt");
        F("py/.venv/pyvenv.cfg"); F("py/.venv/CACHEDIR.TAG", Tag); F("py/.venv/Lib/site-packages/__pycache__/a.cpython-312.pyc");
        Assert.Equal(Expect("py/__pycache__", "py/.pytest_cache", "py/.mypy_cache", "py/.ruff_cache", "py/.tox", "nox/.nox"), Found());
    }

    [Fact]
    public void ZigCachesAreFound()
    {
        F("z/build.zig"); F("z/.zig-cache/h/x"); F("z/zig-out/bin/a.exe");
        F("old/build.zig"); D("old/zig-cache/o");
        Assert.Equal(Expect("z/.zig-cache", "z/zig-out", "old/zig-cache"), Found());
    }

    [Fact]
    public void UnityLibraryTempAndObjAreFoundForARealUnityProject()
    {
        D("game/Assets"); F("game/ProjectSettings/ProjectVersion.txt"); D("game/Library/ScriptAssemblies"); F("game/Temp/x.tmp"); F("game/Obj/y.obj");
        Assert.Equal(Expect("game/Library", "game/Temp", "game/Obj"), Found());
    }

    [Fact]
    public void UnrealIntermediateAndDerivedDataAreFoundButNeverBinariesSavedContentOrSource()
    {
        F("u/Game.uproject"); F("u/Intermediate/Build/x.obj"); F("u/DerivedDataCache/x.ddc");
        F("u/Binaries/Win64/Game.exe"); F("u/Saved/Config/x.ini"); F("u/Content/a.uasset"); F("u/Source/Game/Game.cpp");
        Assert.Equal(Expect("u/Intermediate", "u/DerivedDataCache"), Found());
    }

    [Fact]
    public void GodotImportCacheIsFound()
    {
        F("g/project.godot"); F("g/.godot/imported/a.import");
        Assert.Equal(Expect("g/.godot"), Found());
    }

    [Fact]
    public void AnyFolderTaggedAsACacheIsFoundUnlessItIsAProjectOrAVirtualEnvironment()
    {
        F("misc/tool-cache/CACHEDIR.TAG", Tag); F("misc/tool-cache/a.bin");
        F("misc/project-cache/CACHEDIR.TAG", Tag); F("misc/project-cache/package.json");
        F("misc/env/CACHEDIR.TAG", Tag); F("misc/env/pyvenv.cfg");
        F("misc/sln/CACHEDIR.TAG", Tag); F("misc/sln/App.sln");
        F("misc/forged/CACHEDIR.TAG", "Signature: 0000000000000000000000000000000"); F("misc/forged/a.bin");
        Assert.Equal(Expect("misc/tool-cache"), Found());
    }

    // ---- Zero false positives ----

    [Fact]
    public void GenericFoldersWithoutTheirMarkersAreNeverMatched()
    {
        foreach (var name in new[] { "target", "build", "dist", "out", "bin", "obj", "Library", "Temp", "Intermediate", "node_modules", ".gradle", "__pycache__", ".godot", ".next", ".venv", "zig-out" })
            F($"loose/{name}/file.txt");
        F("loose/readme.md");
        Assert.Empty(Found());
    }

    [Fact]
    public void MarkersWithoutTheBuildToolsOwnProofAreNeverEnough()
    {
        F("rs/Cargo.toml"); F("rs/target/mine.txt");
        F("cs/App.csproj"); F("cs/obj/notes.txt"); F("cs/bin/notes.txt");
        F("js/package.json"); F("js/node_modules/readme.txt");
        F("mvn/pom.xml"); F("mvn/target/data.csv");
        F("gr/build.gradle"); F("gr/build/notes.txt");
        F("dt/pubspec.yaml"); F("dt/build/notes.txt");
        Assert.Empty(Found());
    }

    [Theory]
    [InlineData("dist")]
    [InlineData("build")]
    [InlineData("out")]
    public void NodeDistBuildAndOutAreNeverMatchedEvenNextToAPackageJson(string folder)
    {
        F("web/package.json"); F($"web/{folder}/index.js"); F($"web/{folder}/CACHEDIR.NOT");
        F("web/node_modules/.package-lock.json");
        Assert.Equal(Expect("web/node_modules"), Found());
    }

    [Fact]
    public void ACMakeInSourceBuildIsNeverMatched()
    {
        // The sources and the build share one folder: removing it would remove the sources.
        F("mono/CMakeLists.txt"); F("mono/sub/CMakeLists.txt"); F("mono/sub/CMakeCache.txt"); D("mono/sub/CMakeFiles"); F("mono/sub/main.cpp");
        Assert.Empty(Found(null, Path.Combine(Dev, "mono")));
        // A build folder with no CMakeLists.txt above it at all has no sources to be built from.
        F("orphan/build/CMakeCache.txt"); D("orphan/build/CMakeFiles");
        Assert.Empty(Found(null, Path.Combine(Dev, "orphan")));
    }

    [Theory]
    [InlineData("Program.cs")]
    [InlineData("deploy.ps1")]
    [InlineData("run.sh")]
    [InlineData("go.bat")]
    [InlineData("go.cmd")]
    [InlineData("Other.csproj")]
    [InlineData("All.sln")]
    public void DotNetBinWithSourceOrScriptFilesIsNeverMatched(string file)
    {
        F("app/App.csproj"); F("app/obj/project.assets.json"); F("app/bin/Debug/net8.0/App.dll"); F("app/bin/" + file);
        Assert.Equal(Expect("app/obj"), Found());
    }

    [Fact]
    public void ADotNetObjWithoutProofIsNeverMatchedAndOneWithoutAProjectNeitherIs()
    {
        F("app/App.csproj"); F("app/obj/readme.txt");
        F("noproj/obj/project.assets.json"); F("noproj/bin/Debug/a.dll");
        Assert.Empty(Found());
    }

    [Fact]
    public void AVirtualEnvironmentIsNeverMatchedOrEnteredEvenWithACacheTag()
    {
        // uv and virtualenv put a CACHEDIR.TAG inside .venv.
        F("app/pyproject.toml"); F("app/main.py");
        F("app/.venv/pyvenv.cfg"); F("app/.venv/CACHEDIR.TAG", Tag); F("app/.venv/Lib/site-packages/pkg/__init__.py");
        F("app/.venv/Lib/site-packages/pkg/__pycache__/__init__.cpython-312.pyc");
        F("app/envs/other/pyvenv.cfg"); F("app/envs/other/node_modules/.package-lock.json"); F("app/envs/other/package.json");
        Assert.Empty(Found());
    }

    [Fact]
    public void ABytecodeFolderWithAnythingElseInItIsNeverMatched()
    {
        F("a/x.py"); F("a/__pycache__/x.cpython-312.pyc"); F("a/__pycache__/notes.txt");
        F("b/x.py"); F("b/__pycache__/x.cpython-312.pyc"); F("b/__pycache__/sub/y.pyc");
        F("c/x.py"); D("c/__pycache__");
        F("d/readme.md"); F("d/__pycache__/x.pyc");
        Assert.Empty(Found());
    }

    [Fact]
    public void AnAncestorsPythonProjectMakesBytecodeInASubfolderCountToo()
    {
        F("p/pyproject.toml"); F("p/pkg/data/__pycache__/x.cpython-312.pyc");
        Assert.Equal(Expect("p/pkg/data/__pycache__"), Found());
    }

    [Fact]
    public void AFolderThatHoldsVersionControlIsNeverMatched()
    {
        F("rs/Cargo.toml"); F("rs/target/CACHEDIR.TAG", Tag); D("rs/target/.git");
        F("hg/Cargo.toml"); F("hg/target/CACHEDIR.TAG", Tag); D("hg/target/.hg");
        F("sv/Cargo.toml"); F("sv/target/CACHEDIR.TAG", Tag); F("sv/target/.svn", "file");
        F("wt/package.json"); F("wt/node_modules/.bin/a"); F("wt/node_modules/.git", "gitdir: ../.git/worktrees/x");
        Assert.Empty(Found());
    }

    [Fact]
    public void NothingInsideAFoundFolderIsWalkedOrReported()
    {
        F("rs/Cargo.toml"); F("rs/target/CACHEDIR.TAG", Tag);
        F("rs/target/inner/Cargo.toml"); F("rs/target/inner/target/CACHEDIR.TAG", Tag);
        F("js/package.json"); F("js/node_modules/.bin/a");
        F("js/node_modules/dep/package.json"); F("js/node_modules/dep/node_modules/.bin/b");
        Assert.Equal(Expect("rs/target", "js/node_modules"), Found());
    }

    [Fact]
    public void UnrelatedFoldersBelowAProjectAreStillSearchedButOnlyToTenLevelsDown()
    {
        // The folder that was added is level 0; a build output at level 10 is found, one at level 11 is not.
        var near = string.Join('/', Enumerable.Range(1, 8).Select(i => "l" + i)) + "/proj";
        F(near + "/Cargo.toml"); F(near + "/target/CACHEDIR.TAG", Tag);
        var far = string.Join('/', Enumerable.Range(1, 9).Select(i => "m" + i)) + "/proj";
        F(far + "/Cargo.toml"); F(far + "/target/CACHEDIR.TAG", Tag);
        var found = Found();
        Assert.Equal(Expect(near + "/target"), found);
        Assert.Equal(10, ProjectArtifactDiscovery.MaxDepth);
    }

    [Fact]
    public void LinksAreNeverFollowedOrMatched()
    {
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "node_modules"));
        File.WriteAllText(Path.Combine(outside, "node_modules", ".package-lock.json"), "x");
        File.WriteAllText(Path.Combine(outside, "package.json"), "{}");
        F("proj/package.json");
        // A link in the place of node_modules, and a link to a whole project.
        if (!TryLink(Path.Combine(Dev, "proj", "node_modules"), Path.Combine(outside, "node_modules"))) return;
        Assert.True(TryLink(Path.Combine(Dev, "linked"), outside));
        Assert.Empty(Found());
        Assert.True(File.Exists(Path.Combine(outside, "node_modules", ".package-lock.json")));
    }

    [Fact]
    public void AFolderAddedThroughALinkIsRefused()
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
        var link = Path.Combine(root, "shortcut");
        if (!TryLink(link, real)) return;
        var check = Discovery().ValidateProjectRoot(link);
        Assert.False(check.IsValid);
        Assert.Contains("link", check.Reason);
        Assert.Empty(Discovery().Discover([link], 2, false));
    }

    // ---- The folder that was added ----

    [Theory]
    [InlineData("", false)]
    [InlineData("Users", false)]
    [InlineData("Users/me", false)]
    [InlineData("Users/me/Documents", false)]
    [InlineData("Users/me/Desktop", false)]
    [InlineData("Users/me/Downloads", false)]
    [InlineData("Users/me/AppData", false)]
    [InlineData("Users/me/AppData/Local", false)]
    [InlineData("Windows", false)]
    [InlineData("Windows/Temp/Projects", false)]
    [InlineData("Program Files/Tools", false)]
    [InlineData("Users/me/Developer", true)]
    [InlineData("Users/me/Documents/MyProjects", true)]
    [InlineData("Users/me/Source/Repos", true)]
    [InlineData("Dev", true)]
    public void RootValidationRefusesBroadAndSystemFoldersAndAllowsProjectFolders(string relative, bool allowed)
    {
        var path = relative.Length == 0 ? root : Path.Combine(root, P(relative));
        Directory.CreateDirectory(path);
        var check = Discovery().ValidateProjectRoot(path);
        Assert.Equal(allowed, check.IsValid);
        if (allowed) { Assert.Null(check.Reason); Assert.Equal(CleanupPaths.Normalize(path), check.Path); }
        else Assert.False(string.IsNullOrWhiteSpace(check.Reason));
    }

    [Fact]
    public void RootValidationRefusesDrivesMissingRelativeAndEmptyPathsWithAReason()
    {
        var discovery = Discovery();
        foreach (var bad in new[] { Path.GetPathRoot(root)!, Path.Combine(root, "missing"), @"projects\code", "", "   " })
        {
            var check = discovery.ValidateProjectRoot(bad);
            Assert.False(check.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(check.Reason));
        }
        Assert.False(discovery.ValidateProjectRoot(null).IsValid);
    }

    [Fact]
    public void RootValidationRefusesFoldersInsideVersionControlAndVisualStudiosInstaller()
    {
        var git = Directory.CreateDirectory(Path.Combine(root, "Dev", "repo", ".git", "hooks")).FullName;
        var packages = Directory.CreateDirectory(Path.Combine(root, "Dev", "Microsoft", "VisualStudio", "Packages", "x")).FullName;
        Assert.False(Discovery().ValidateProjectRoot(git).IsValid);
        Assert.False(Discovery().ValidateProjectRoot(packages).IsValid);
        Assert.Contains(".git", Discovery().ValidateProjectRoot(git).Reason);
    }

    [Fact]
    public void RootsAreNormalizedAndOverlappingFoldersAreWalkedOnce()
    {
        var work = D("Work");
        D("Work/api"); D("Personal");
        var roots = Discovery().NormalizeRoots([Dev + Path.DirectorySeparatorChar, work, Path.Combine(Dev, "WORK", "api"), Path.Combine(Dev, "Personal"), Path.Combine(root, "Users", "me"), Path.Combine(root, "missing")]);
        Assert.Equal(new[] { CleanupPaths.Normalize(Dev) }, roots.ToArray());
        Assert.Equal(new[] { work, Path.Combine(Dev, "Personal") }.Order(StringComparer.OrdinalIgnoreCase), Discovery().NormalizeRoots([work, Path.Combine(Dev, "Personal"), Path.Combine(work, "api")]).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnOverlappingRootDoesNotReportAProjectTwice()
    {
        F("proj/Cargo.toml"); F("proj/target/CACHEDIR.TAG", Tag);
        var found = Run(null, Dev, Path.Combine(Dev, "proj"));
        Assert.Single(found);
        Assert.Single(found[0].Roots);
    }

    // ---- The Git guard ----

    [Fact]
    public void ATrackedFileKeepsItsFolderOutAndTheOthersStay()
    {
        D("repo/.git"); F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag); F("repo/target/keep.txt");
        F("repo/web/package.json"); F("repo/web/node_modules/.bin/a");
        string? seen = null; IReadOnlyList<string>? asked = null;
        var found = Found((repository, folders, _) =>
        {
            seen = repository; asked = folders;
            return new GitTrackedResult(GitTrackedStatus.Checked, ["target/keep.txt", "README.md"]);
        });
        Assert.Equal(Expect("repo/web/node_modules"), found);
        Assert.Equal(Path.Combine(Dev, "repo"), seen, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "target", "web/node_modules" }, asked!.Order().ToArray());
    }

    [Fact]
    public void ATrackedFileDeepInsideAFolderCountsAndANameOnlyPartlyEqualDoesNot()
    {
        D("repo/.git"); F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag);
        // "target-docs/x" shares a prefix with "target" but is another folder.
        Assert.Equal(Expect("repo/target"), Found((_, _, _) => new GitTrackedResult(GitTrackedStatus.Checked, ["target-docs/x.md"])));
        Assert.Empty(Found((_, _, _) => new GitTrackedResult(GitTrackedStatus.Checked, ["target/debug/deep/x.rlib"])));
    }

    [Fact]
    public void WhenGitIsInstalledButFailsOrIsTooSlowTheWholeRepositoryIsLeftOut()
    {
        D("repo/.git"); F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag); F("repo/web/package.json"); F("repo/web/node_modules/.bin/a");
        F("free/Cargo.toml"); F("free/target/CACHEDIR.TAG", Tag);
        // Only this test's own repository fails; a repository the machine happens to have above the temp folder answers normally.
        GitTrackedResult Answer(string repository, bool fails) => repository.StartsWith(Path.Combine(Dev, "repo"), StringComparison.OrdinalIgnoreCase) && fails ? GitTrackedResult.Failed : new(GitTrackedStatus.Checked, []);
        Assert.Equal(Expect("free/target"), Found((repository, _, _) => Answer(repository, true)));
        Assert.Equal(Expect("free/target"), Found((repository, _, _) => repository.StartsWith(Path.Combine(Dev, "repo"), StringComparison.OrdinalIgnoreCase) ? throw new InvalidOperationException("boom") : Answer(repository, false)));
    }

    [Fact]
    public void WithoutGitTheEngineChecksStandAlone()
    {
        D("repo/.git"); F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag);
        Assert.Equal(Expect("repo/target"), Found((_, _, _) => GitTrackedResult.Unavailable));
    }

    [Fact]
    public void ACancelledSearchStopsInsteadOfGuessing()
    {
        D("repo/.git"); F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag);
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Discovery().Discover([Dev], 2, false, source.Token));
    }

    [Fact]
    public void RealGitKeepsTrackedFoldersOutAndOffersTheRest()
    {
        if (!GitInstalled()) return;
        var repo = Path.Combine(Dev, "repo");
        Directory.CreateDirectory(repo);
        RunGit(repo, "init", "-q");
        F("repo/Cargo.toml"); F("repo/target/CACHEDIR.TAG", Tag); F("repo/target/debug/a.o");
        F("repo/web/package.json"); F("repo/web/node_modules/.bin/a"); F("repo/web/node_modules/pkg/package.json");
        // The project committed its node_modules on purpose.
        RunGit(repo, "add", "-f", "web/node_modules/pkg/package.json");
        var found = Found(GitTrackedGuard.Check);
        Assert.Equal(Expect("repo/target"), found);
    }

    [Fact]
    public void RealGitIsAskedForManyFoldersInBatches()
    {
        if (!GitInstalled()) return;
        var repo = Path.Combine(root, "batch");
        Directory.CreateDirectory(repo);
        RunGit(repo, "init", "-q");
        for (var i = 0; i < 200; i++) File.WriteAllText(Directory.CreateDirectory(Path.Combine(repo, "d" + i)).FullName + "/f.txt", "x");
        RunGit(repo, "add", "d150/f.txt");
        var answer = GitTrackedGuard.Check(repo, Enumerable.Range(0, 200).Select(i => "d" + i).ToArray(), default);
        Assert.Equal(GitTrackedStatus.Checked, answer.Status);
        Assert.Equal(new[] { "d150/f.txt" }, answer.TrackedFiles);
    }

    [Fact]
    public void RealGitThatCannotAnswerIsAFailureNotAnEmptyAnswer()
    {
        if (!GitInstalled()) return;
        var notARepository = Directory.CreateDirectory(Path.Combine(root, "plain")).FullName;
        Assert.Equal(GitTrackedStatus.Failed, GitTrackedGuard.Check(notARepository, ["target"], default).Status);
        Assert.Equal(GitTrackedStatus.Failed, GitTrackedGuard.Check(Path.Combine(root, "nowhere"), ["target"], default).Status);
    }

    [Fact]
    public void ACancelledGitQueryStops()
    {
        if (!GitInstalled()) return;
        using var source = new CancellationTokenSource();
        source.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => GitTrackedGuard.Check(Dev, ["target"], source.Token));
    }

    // ---- Grouping into projects ----

    [Fact]
    public void AMonorepoIsOneProjectNamedAfterItsRepository()
    {
        D("mono/.git");
        F("mono/src/A/A.csproj"); F("mono/src/A/obj/project.assets.json"); F("mono/src/A/bin/Debug/net8.0/A.dll");
        F("mono/src/B/B.csproj"); F("mono/src/B/obj/project.assets.json");
        F("mono/web/package.json"); F("mono/web/node_modules/.bin/vite");
        var projects = Run();
        var mono = Assert.Single(projects);
        Assert.Equal("mono", mono.Rule.Name);
        Assert.Equal(Path.Combine(Dev, "mono"), mono.ProjectPath, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(4, mono.Roots.Count);
        Assert.Contains(".NET (", mono.Rule.Detail);
        Assert.Contains("Node.js (node_modules)", mono.Rule.Detail);
        Assert.Contains(Path.Combine(Dev, "mono"), mono.Rule.Detail);
    }

    [Fact]
    public void WithoutARepositoryTheOutermostProjectFolderGroupsItsInnerProjects()
    {
        F("outer/Outer.csproj"); F("outer/obj/project.assets.json");
        F("outer/tools/inner/Inner.csproj"); F("outer/tools/inner/obj/project.assets.json");
        F("sep/Cargo.toml"); F("sep/target/CACHEDIR.TAG", Tag);
        var projects = Run();
        Assert.Equal(new[] { "outer", "sep" }, projects.Select(x => x.Rule.Name).ToArray());
        Assert.Equal(2, projects.Single(x => x.Rule.Name == "outer").Roots.Count);
    }

    [Fact]
    public void ARepositoryOutsideTheAddedFolderDoesNotBecomeTheProject()
    {
        // The developer folder itself is a repository, but only Work\api was added: the project is api, not everything above it.
        D(".git");
        var scoped = D("Work/api");
        F("Work/api/Cargo.toml"); F("Work/api/target/CACHEDIR.TAG", Tag);
        var project = Assert.Single(Discovery().Discover([scoped], 2, false));
        Assert.Equal("api", project.Rule.Name);
        Assert.Equal(CleanupPaths.Normalize(scoped), project.ProjectPath, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProjectsWithTheSameFolderNameAreToldApart()
    {
        F("Work/api/Cargo.toml"); F("Work/api/target/CACHEDIR.TAG", Tag);
        F("Personal/api/Cargo.toml"); F("Personal/api/target/CACHEDIR.TAG", Tag);
        F("Personal/web/package.json"); F("Personal/web/node_modules/.bin/a");
        var names = Run().Select(x => x.Rule.Name).ToArray();
        Assert.Equal(new[] { @"Personal\api", "web", @"Work\api" }, names);
    }

    [Fact]
    public void EveryProjectRuleIsAReviewRuleWithAStableSlugId()
    {
        F("Work/api/Cargo.toml"); F("Work/api/target/CACHEDIR.TAG", Tag);
        F("Personal/api/Cargo.toml"); F("Personal/api/target/CACHEDIR.TAG", Tag);
        F("one/package.json"); F("one/node_modules/.bin/a");
        var first = Run(); var second = Run();
        Assert.Equal(first.Select(x => x.Rule.Id), second.Select(x => x.Rule.Id));
        Assert.Equal(3, first.Select(x => x.Rule.Id).Distinct().Count());
        Assert.All(first, project =>
        {
            Assert.Matches(new Regex(@"^project-[0-9a-f]{10}$"), project.Rule.Id);
            Assert.Equal("Projects", project.Rule.Group);
            Assert.Equal(CleanupLevel.Review, project.Rule.Level);
            Assert.True(project.Rule.RemoveRoot);
            Assert.False(project.Rule.Quarantine);
            Assert.Contains("Source files and Git-tracked files are not touched", project.Rule.Detail);
            Assert.Contains("your next build recreates them", project.Rule.Detail);
        });
        Assert.Equal($"Node.js (node_modules). Verified build outputs in {Path.Combine(Dev, "one")} — your next build recreates them. Source files and Git-tracked files are not touched.",
            first.Single(x => x.Rule.Name == "one").Rule.Detail);
    }

    // ---- Scanning and cleaning ----

    private sealed class Collector : IProgress<CleanupFinding>
    {
        public ConcurrentQueue<CleanupFinding> Items { get; } = new();
        public void Report(CleanupFinding value) => Items.Enqueue(value);
    }

    private void Bytes(string relative, int bytes) => File.WriteAllBytes(F(relative), new byte[bytes]);

    [Fact]
    public async Task AScanListsEachProjectAndCleaningRemovesOnlyItsBuildOutput()
    {
        F("proj/Cargo.toml"); F("proj/src/main.rs", "fn main() {}");
        F("proj/target/CACHEDIR.TAG", Tag); Bytes("proj/target/debug/a.rlib", 1000); Bytes("proj/target/debug/deps/b.rlib", 500);
        F("web/package.json"); F("web/src/index.js"); Bytes("web/node_modules/.package-lock.json", 10); Bytes("web/node_modules/pkg/package.json", 20);
        F("web/dist/bundle.js", "committed output");
        var context = Context();
        var progress = new Collector();
        var findings = await new CleanupScanner(context).ScanAsync([], progress, default, [Dev]);

        Assert.Equal(new[] { "proj", "web" }, findings.Select(x => x.Rule.Name).ToArray());
        Assert.Equal(2, progress.Items.Count);
        Assert.All(findings, finding => { Assert.Equal("Projects", finding.Rule.Group); Assert.True(finding.HasContent); Assert.False(finding.NeedsAdmin); });
        var proj = findings.Single(x => x.Rule.Name == "proj");
        Assert.Equal(1000 + 500 + Tag.Length, proj.Bytes);
        Assert.Equal(3, proj.Files);
        Assert.Equal(Path.Combine(Dev, "proj", "target"), Assert.Single(proj.Roots), StringComparer.OrdinalIgnoreCase);

        var result = await new CleanupCleaner(context).CleanAsync(findings);
        Assert.False(result.Stopped);
        Assert.Equal(0, result.Skipped);
        Assert.False(Directory.Exists(Path.Combine(Dev, "proj", "target")));
        Assert.False(Directory.Exists(Path.Combine(Dev, "web", "node_modules")));
        Assert.True(File.Exists(Path.Combine(Dev, "proj", "Cargo.toml")));
        Assert.True(File.Exists(Path.Combine(Dev, "proj", "src", "main.rs")));
        Assert.True(File.Exists(Path.Combine(Dev, "web", "src", "index.js")));
        Assert.True(File.Exists(Path.Combine(Dev, "web", "dist", "bundle.js")));
        Assert.True(File.Exists(Path.Combine(Dev, "web", "package.json")));
    }

    [Fact]
    public async Task AFolderWithAFileInUseKeepsItsRootAndItsFileAndEverythingElseGoes()
    {
        F("web/package.json"); Bytes("web/node_modules/.package-lock.json", 10); Bytes("web/node_modules/pkg/a.js", 20);
        var busy = F("web/node_modules/pkg/busy.node", "locked");
        var context = Context();
        var findings = await new CleanupScanner(context).ScanAsync([], null, default, [Dev]);
        CleanupResult result;
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None))
            result = await new CleanupCleaner(context).CleanAsync(findings);
        Assert.Equal(1, result.InUse);
        Assert.True(File.Exists(busy));
        Assert.True(Directory.Exists(Path.Combine(Dev, "web", "node_modules")));
        Assert.False(File.Exists(Path.Combine(Dev, "web", "node_modules", ".package-lock.json")));
        Assert.False(File.Exists(Path.Combine(Dev, "web", "node_modules", "pkg", "a.js")));
        Assert.True(File.Exists(Path.Combine(Dev, "web", "package.json")));
    }

    [Fact]
    public async Task ARootThatWasSwappedForALinkAfterTheScanIsNeverCleaned()
    {
        F("web/package.json"); Bytes("web/node_modules/.package-lock.json", 10);
        var context = Context();
        var findings = await new CleanupScanner(context).ScanAsync([], null, default, [Dev]);
        var outside = Directory.CreateDirectory(Path.Combine(root, "precious")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "mine");
        Directory.Delete(Path.Combine(Dev, "web", "node_modules"), true);
        if (!TryLink(Path.Combine(Dev, "web", "node_modules"), outside)) return;
        await new CleanupCleaner(context).CleanAsync(findings);
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public async Task AScanWithoutProjectFoldersFindsNoProjectsAndWithEmptyFoldersNeither()
    {
        F("proj/Cargo.toml"); F("proj/target/CACHEDIR.TAG", Tag);
        Assert.Empty(await new CleanupScanner(Context()).ScanAsync([]));
        Assert.Empty(await new CleanupScanner(Context()).ScanAsync([], null, default, []));
        Assert.Empty(await new CleanupScanner(Context()).ScanAsync([], null, default, [Path.Combine(root, "Users", "me")]));
    }

    [Fact]
    public async Task FoldersACatalogRuleAlreadyCleansWholeAreNotCountedAgain()
    {
        F("proj/Cargo.toml"); F("proj/target/CACHEDIR.TAG", Tag); Bytes("proj/target/a.bin", 100);
        var whole = new CleanupRule { Id = "mine", Group = "Test", Name = "mine", Detail = "d", Paths = [Dev.Replace(root, "%SYSTEMDRIVE%") + @"\proj\target"] };
        var findings = await new CleanupScanner(Context()).ScanAsync([whole], null, default, [Dev]);
        Assert.Single(findings);
        Assert.Equal("mine", findings[0].Rule.Name);
    }

    [Fact]
    public async Task OnlyAWholeFolderRuleThatHoldsNothingBackRemovesItsRoot()
    {
        var temp = variables["TEMP"];
        Directory.CreateDirectory(temp);
        foreach (var name in new[] { "whole", "masked", "aged", "kept" })
        {
            Directory.CreateDirectory(Path.Combine(temp, name));
            File.WriteAllText(Path.Combine(temp, name, "a.log"), "x");
            File.SetLastWriteTimeUtc(Path.Combine(temp, name, "a.log"), Now.AddDays(-9));
        }
        CleanupRule Rule(string name, string? files = null, int age = 0, bool remove = true) =>
            new() { Id = name, Group = "Test", Name = name, Detail = "d", Paths = ["%TEMP%\\" + name], Files = files, MinAgeDays = age, RemoveRoot = remove };
        var context = Context();
        var rules = new[] { Rule("whole"), Rule("masked", files: "*.log"), Rule("aged", age: 3), Rule("kept", remove: false) };
        var findings = await new CleanupScanner(context).ScanAsync(rules);
        await new CleanupCleaner(context).CleanAsync(findings);
        Assert.False(Directory.Exists(Path.Combine(temp, "whole")));
        Assert.True(Directory.Exists(Path.Combine(temp, "masked")));
        Assert.True(Directory.Exists(Path.Combine(temp, "aged")));
        // Without the flag the files go and the folder itself stays, as it always did.
        Assert.True(Directory.Exists(Path.Combine(temp, "kept")));
        Assert.False(File.Exists(Path.Combine(temp, "kept", "a.log")));
    }

    // ---- helpers ----

    private static bool GitInstalled()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "--version") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            process!.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }

    private static void RunGit(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        foreach (var argument in new[] { "-c", "safe.directory=*", "-c", "user.name=t", "-c", "user.email=t@t" }.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static bool TryLink(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
        process!.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
}
