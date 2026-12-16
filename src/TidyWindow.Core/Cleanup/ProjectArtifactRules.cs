using System.IO.Enumeration;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>The names directly inside one folder, links excluded (a link is never followed, so it is as if it were not there). One directory listing answers every question about the folder.</summary>
internal sealed class DirListing
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false, MatchType = MatchType.Win32, RecurseSubdirectories = false, BufferSize = 16 * 1024
    };

    private DirListing(HashSet<string> files, HashSet<string> dirs) { Files = files; Dirs = dirs; }

    public HashSet<string> Files { get; }
    public HashSet<string> Dirs { get; }

    /// <summary>Null when the folder cannot be read at all.</summary>
    public static DirListing? Read(string folder)
    {
        try
        {
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, isDirectory) in new FileSystemEnumerable<(string Name, bool IsDirectory)>(folder, static (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.IsDirectory), Options))
                (isDirectory ? dirs : files).Add(name);
            return new DirListing(files, dirs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool HasFile(string name) => Files.Contains(name);
    public bool Has(string name) => Files.Contains(name) || Dirs.Contains(name);
    public bool HasAny(params string[] names) => names.Any(Has);
    public bool HasAnyFile(params string[] names) => names.Any(Files.Contains);
    public bool AnyFile(Func<string, bool> predicate) => Files.Any(predicate);
    public bool HasExtension(params string[] extensions) => Files.Any(file => extensions.Any(extension => file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>A folder met during the walk, with the listings of the folders above it (as far as the person's own folder), so a marker next to or above it can be looked up without touching the disk again.</summary>
internal sealed class DirNode(string path, DirListing listing, DirNode? parent)
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public DirListing Listing { get; } = listing;
    public DirNode? Parent { get; } = parent;
    /// <summary>0 for the folder the person added.</summary>
    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;
}

/// <summary>A build output that passed its ecosystem's proof, and the folder of the project it belongs to.</summary>
internal readonly record struct ArtifactMatch(string Ecosystem, string ProjectDir);

/// <summary>
/// What counts as a build output, per ecosystem. A folder is matched only when two things hold: its parent (or the project above it) carries the project's own marker file,
/// and the folder itself carries a signature only the build tool writes. A folder named like a build output but lacking either (a hand-made <c>build</c> or <c>dist</c>,
/// <c>bin</c> with scripts in it) is never matched. Everything here only reads names; nothing is ever changed.
/// </summary>
internal static class ProjectArtifactRules
{
    /// <summary>The first 43 bytes of a <c>CACHEDIR.TAG</c> that follows the standard (bford.info/cachedir): the tool that made the folder says it can be rebuilt.</summary>
    internal const string CacheTagSignature = "Signature: 8a477f597d28d172789f06886806bc55";

    private static readonly string[] SourceExtensions = [".cs", ".fs", ".vb", ".csproj", ".fsproj", ".vbproj", ".sln", ".ps1", ".sh", ".bat", ".cmd"];
    private static readonly string[] JsConfigPrefixes = ["next.config.", "nuxt.config.", "svelte.config.", "astro.config.", "vite.config.", "turbo.json", "angular.json", "nx.json"];

    internal static bool IsVersionControl(string name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".hg", StringComparison.OrdinalIgnoreCase) || name.Equals(".svn", StringComparison.OrdinalIgnoreCase);

    internal static bool HasVersionControl(DirListing listing) => listing.Has(".git") || listing.Has(".hg") || listing.Has(".svn");

    /// <summary>The ecosystem and project of a folder that is a proven, rebuildable build output; null for everything else.</summary>
    public static ArtifactMatch? Match(DirNode folder)
    {
        // The folder the person added is never a build output itself, and a folder that holds version control is a repository, not something to throw away.
        if (folder.Parent is not { } parent || HasVersionControl(folder.Listing)) return null;
        var listing = folder.Listing;
        var above = parent.Listing;
        var ecosystem = folder.Name.ToLowerInvariant() switch
        {
            "target" => Rust(folder, above) ? "Rust" : Maven(folder, above) ? "Maven" : null,
            "obj" => DotNetObj(folder, above) ? ".NET" : Unity(parent) ? "Unity" : null,
            "bin" => DotNetBin(folder, parent) ? ".NET" : null,
            "node_modules" => NodeModules(folder, above) ? "Node.js" : null,
            ".next" => JsProject(above) && listing.HasAny("BUILD_ID", "cache", "server", "static", "trace", "types") ? "Next.js" : null,
            ".nuxt" => JsProject(above) && listing.HasAny("nuxt.d.ts", "tsconfig.json", "dist", "schema") ? "Nuxt" : null,
            ".svelte-kit" => JsProject(above) && listing.HasAny("generated", "output", "tsconfig.json") ? "SvelteKit" : null,
            ".astro" => JsProject(above) && listing.HasAny("types.d.ts", "data-store.json", "collections") ? "Astro" : null,
            ".turbo" => JsProject(above) && listing.HasAny("cache", "daemon", "cookies", "runs") ? "Turborepo" : null,
            ".parcel-cache" => JsProject(above) ? "Parcel" : null,
            ".vite" => JsProject(above) ? "Vite" : null,
            ".gradle" => GradleProject(above) && GradleCache(folder) ? "Gradle" : null,
            "build" => GradleBuild(folder, above) ? "Gradle" : DartBuild(folder, parent) ? "Dart / Flutter" : null,
            ".dart_tool" => DartTool(folder, above) ? "Dart / Flutter" : null,
            ".pytest_cache" or ".mypy_cache" or ".ruff_cache" => PythonToolCache(folder, parent) ? "Python" : null,
            "__pycache__" => PythonBytecode(folder, parent) ? "Python" : null,
            ".tox" or ".nox" => above.HasAnyFile("pyproject.toml", "tox.ini", "noxfile.py", "setup.py", "setup.cfg") ? "Python" : null,
            ".zig-cache" or "zig-cache" => above.HasFile("build.zig") && listing.HasAny("h", "o", "z", "tmp") ? "Zig" : null,
            "zig-out" => above.HasFile("build.zig") ? "Zig" : null,
            "library" => Unity(parent) && listing.HasAny("ArtifactDB", "ScriptAssemblies", "Bee", "PackageCache", "SourceAssetDB") ? "Unity" : null,
            "temp" => Unity(parent) ? "Unity" : null,
            "intermediate" or "deriveddatacache" => above.HasExtension(".uproject") ? "Unreal Engine" : null,
            ".godot" => above.HasFile("project.godot") && listing.HasAny("imported", "editor", "global_script_class_cache.cfg") ? "Godot" : null,
            _ => null
        };
        if (ecosystem is not null) return new(ecosystem, parent.Path);

        // Caches that sit one folder further in: .angular\cache and .nx\cache, belonging to the project that holds the dot folder.
        if (folder.Name.Equals("cache", StringComparison.OrdinalIgnoreCase) && parent.Parent is { } grand)
        {
            if (parent.Name.Equals(".angular", StringComparison.OrdinalIgnoreCase) && grand.Listing.HasAnyFile("package.json", "angular.json")) return new("Angular", grand.Path);
            if (parent.Name.Equals(".nx", StringComparison.OrdinalIgnoreCase) && grand.Listing.HasAnyFile("package.json", "nx.json")) return new("Nx", grand.Path);
        }

        if (CMakeBuild(folder) is { } source) return new("C / C++ (CMake)", source);

        // Any other folder its own tool marked as a cache, unless it also looks like a project or a virtual environment (uv and virtualenv tag a .venv).
        if (ValidCacheTag(folder) && !listing.Has("pyvenv.cfg") && !listing.HasAny("Cargo.toml", "package.json", "pyproject.toml", "CMakeLists.txt", "pom.xml", "build.gradle", "build.gradle.kts", "pubspec.yaml", "project.godot")
            && !listing.HasExtension(".sln", ".slnx", ".csproj", ".fsproj", ".vbproj", ".uproject"))
            return new("Cache folder", parent.Path);
        return null;
    }

    /// <summary>Whether the folder holds a <c>CACHEDIR.TAG</c> that starts with the standard signature.</summary>
    internal static bool ValidCacheTag(DirNode folder)
    {
        if (!folder.Listing.HasFile("CACHEDIR.TAG")) return false;
        try
        {
            using var stream = new FileStream(Path.Combine(folder.Path, "CACHEDIR.TAG"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[CacheTagSignature.Length];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = stream.Read(buffer, read, buffer.Length - read);
                if (count == 0) return false;
                read += count;
            }
            return Encoding.ASCII.GetString(buffer) == CacheTagSignature;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- Rust and Maven ----

    private static bool Rust(DirNode folder, DirListing above) =>
        above.HasFile("Cargo.toml") && (ValidCacheTag(folder) || folder.Listing.HasAny(".rustc_info.json", ".cargo-lock"));

    private static bool Maven(DirNode folder, DirListing above) =>
        above.HasFile("pom.xml") && folder.Listing.HasAny("maven-status", "maven-archiver", "classes", "test-classes", "generated-sources") && !folder.Listing.HasAny("pom.xml", "src", ".git");

    // ---- .NET ----

    private static bool DotNetProject(DirListing listing) => listing.HasExtension(".csproj", ".fsproj", ".vbproj");

    private static bool DotNetObj(DirNode folder, DirListing above)
    {
        if (!DotNetProject(above)) return false;
        var listing = folder.Listing;
        if (listing.HasAnyFile("project.assets.json", "project.nuget.cache") || listing.AnyFile(file => file.EndsWith(".nuget.dgspec.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".FileListAbsolute.txt", StringComparison.OrdinalIgnoreCase))) return true;
        // Debug and Release, or the target framework folder inside them, hold the compiler's own cache and assembly-info files.
        return InConfigurations(folder, files => files.AnyFile(file => file.EndsWith(".cache", StringComparison.OrdinalIgnoreCase) || file.Contains("AssemblyInfo.", StringComparison.OrdinalIgnoreCase)));
    }

    private static bool DotNetBin(DirNode folder, DirNode project)
    {
        if (!DotNetProject(project.Listing)) return false;
        // A folder with a script or a source file directly in it is somebody's own, whatever else is there.
        if (folder.Listing.HasExtension(SourceExtensions)) return false;
        if (project.Listing.Dirs.Contains("obj") && DirListing.Read(Path.Combine(project.Path, "obj")) is { } obj && DotNetObj(new DirNode(Path.Combine(project.Path, "obj"), obj, project), project.Listing)) return true;
        return InConfigurations(folder, files => files.AnyFile(file => file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Whether a Debug or Release folder of the folder (or a target framework folder inside one) satisfies the test.</summary>
    private static bool InConfigurations(DirNode folder, Func<DirListing, bool> test)
    {
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            if (!folder.Listing.Dirs.Contains(configuration)) continue;
            var path = Path.Combine(folder.Path, configuration);
            if (DirListing.Read(path) is not { } inside) continue;
            if (test(inside)) return true;
            foreach (var framework in inside.Dirs)
                if (DirListing.Read(Path.Combine(path, framework)) is { } deeper && test(deeper)) return true;
        }
        return false;
    }

    // ---- JavaScript and TypeScript ----

    private static bool JsProject(DirListing above) => above.HasFile("package.json") || above.AnyFile(file => JsConfigPrefixes.Any(prefix => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Dependencies the package manager installed. Generic dist, build and out folders are never matched: they are too often committed, or hand-written scripts.</summary>
    private static bool NodeModules(DirNode folder, DirListing above)
    {
        if (!above.HasFile("package.json")) return false;
        var listing = folder.Listing;
        if (listing.HasAny(".package-lock.json", ".modules.yaml", ".yarn-integrity", ".pnpm", ".bin", ".cache")) return true;
        // Otherwise it must hold at least one installed package: a folder with a package.json, or one inside a @scope.
        foreach (var name in listing.Dirs)
        {
            var path = Path.Combine(folder.Path, name);
            if (!name.StartsWith('@')) { if (File.Exists(Path.Combine(path, "package.json"))) return true; continue; }
            if (DirListing.Read(path) is { } scope && scope.Dirs.Any(package => File.Exists(Path.Combine(path, package, "package.json")))) return true;
        }
        return false;
    }

    // ---- Gradle ----

    private static bool GradleProject(DirListing listing) => listing.HasAnyFile("build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts");

    private static bool GradleCache(DirNode folder)
    {
        var listing = folder.Listing;
        if (listing.HasAny("caches", "checksums", "file-changes", "vcs-1", "buildOutputCleanup")) return true;
        // Gradle's own folders are named after its version (8.5); one of them holds its file hashes or its execution history.
        return listing.Dirs.Any(version => DirListing.Read(Path.Combine(folder.Path, version)) is { } inside && inside.HasAny("fileHashes", "executionHistory"));
    }

    private static bool GradleBuild(DirNode folder, DirListing above) =>
        GradleProject(above) && folder.Listing.HasAny("tmp", "intermediates", "generated", "classes", "kotlin", "outputs", "reports", "libs")
        && !folder.Listing.HasAny("build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts", "src", ".git");

    // ---- Dart and Flutter ----

    private static bool DartTool(DirNode folder, DirListing above) => above.HasFile("pubspec.yaml") && folder.Listing.HasAny("package_config.json", "version", "flutter_build");

    private static bool DartBuild(DirNode folder, DirNode project)
    {
        if (!project.Listing.HasFile("pubspec.yaml") || folder.Listing.HasAny("pubspec.yaml", "lib", ".git")) return false;
        if (folder.Listing.HasAny(".last_build_id", "flutter_assets", "unit_test_assets")) return true;
        return project.Listing.Dirs.Contains(".dart_tool") && DirListing.Read(Path.Combine(project.Path, ".dart_tool")) is { } tool && DartTool(new DirNode(Path.Combine(project.Path, ".dart_tool"), tool, project), project.Listing);
    }

    // ---- Python ----

    private static readonly string[] PythonMarkers = ["pyproject.toml", "setup.py", "setup.cfg", "requirements.txt", "Pipfile", "tox.ini", "pytest.ini", "noxfile.py"];

    private static bool PythonNearby(DirListing listing) => listing.HasExtension(".py") || listing.HasAnyFile(PythonMarkers);

    /// <summary>pytest, mypy and ruff caches. Never a virtual environment: those are not matched by anything here.</summary>
    private static bool PythonToolCache(DirNode folder, DirNode project) =>
        ValidCacheTag(folder) || ((folder.Listing.HasFile("README.md") || folder.Listing.Dirs.Contains("v")) && PythonNearby(project.Listing));

    /// <summary>Compiled bytecode. Every entry must be a .pyc or .pyo file: a folder that also holds anything else is not just bytecode.</summary>
    private static bool PythonBytecode(DirNode folder, DirNode project)
    {
        var listing = folder.Listing;
        if (listing.Dirs.Count > 0 || listing.Files.Count == 0) return false;
        if (!listing.Files.All(file => file.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase))) return false;
        for (var up = project; up is not null; up = up.Parent)
            if (up == project ? PythonNearby(up.Listing) : up.Listing.HasAnyFile("pyproject.toml", "setup.py", "setup.cfg", "requirements.txt", "Pipfile")) return true;
        return false;
    }

    // ---- Unity ----

    private static bool Unity(DirNode project) => project.Listing.Dirs.Contains("Assets") && File.Exists(Path.Combine(project.Path, "ProjectSettings", "ProjectVersion.txt"));

    // ---- CMake ----

    /// <summary>
    /// An out-of-source build: it holds CMake's cache file and its CMakeFiles folder, and no CMakeLists.txt of its own (an in-source build, where the sources sit in the same folder, is never matched).
    /// The sources are one to three folders up, which covers build, build\debug and Visual Studio's out\build\preset. Returns the folder of the CMakeLists.txt.
    /// </summary>
    private static string? CMakeBuild(DirNode folder)
    {
        var listing = folder.Listing;
        if (!listing.HasFile("CMakeCache.txt") || !listing.Dirs.Contains("CMakeFiles") || listing.Has("CMakeLists.txt")) return null;
        var up = folder.Parent;
        for (var level = 0; level < 3 && up is not null; level++, up = up.Parent)
            if (up.Listing.HasFile("CMakeLists.txt")) return up.Path;
        return null;
    }
}
