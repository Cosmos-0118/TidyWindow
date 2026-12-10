using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TidyWindow.Next.Core;

// Only this helper loads the native SDK, so a native failure ends this process and never the app.
// --serve keeps it running and answers one JSON line per request; otherwise it answers a single request given as an argument.
try
{
    var library = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "Assets", "Everything64.dll"));
    NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, (name, _, _) => name == "Everything64.dll" ? library : IntPtr.Zero);
}
catch (Exception ex)
{
    // The parent reads this to tell the user what is wrong instead of reporting a bare exit code.
    Console.Error.WriteLine("Everything64.dll could not be loaded: " + ex.Message);
    return 2;
}

var utf8 = new UTF8Encoding(false);
if (args.Contains("--serve"))
{
    // The app names itself, and this helper leaves the moment that process ends, however it ends. Closing its end of the input is not enough: a program started beside this
    // one can inherit the input and hold it open, and a helper that stays alive keeps Everything64.dll and its own program file locked, which stops an update from replacing them.
    var parentAt = Array.IndexOf(args, "--parent-pid");
    using var parentWatch = parentAt >= 0 && parentAt + 1 < args.Length && int.TryParse(args[parentAt + 1], out var parentId) ? HelperPipe.WatchProcessExit(parentId, static () => Environment.Exit(0)) : null;
    // Windows (and the installer's Restart Manager) closing the console, signing out or shutting down: leave at once instead of being ended mid-query.
    HelperPipe.InstallConsoleExitHandler(static () => Environment.Exit(0));
    using var input = new StreamReader(Console.OpenStandardInput(), utf8);
    using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
    // Ends when the app closes its end of the pipe, so the helper never outlives TidyWindow.
    while (input.ReadLine() is { } line)
    {
        ScoutWorkerRequest? request;
        try { request = JsonSerializer.Deserialize<ScoutWorkerRequest>(line); }
        catch (JsonException) { continue; }
        if (request is null) continue;
        ScoutReply reply;
        try
        {
            reply = request.Op switch
            {
                "status" => ScoutHost.Status(refresh: true),
                "touch" => ScoutHost.Touch(request.Path),
                _ => ScoutHost.Search(request.Request ?? throw new ArgumentException("Missing search request."), request.Fuzzy, inlineFuzzy: false)
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { reply = new(false, [], Error: ex.Message); }
        output.WriteLine(JsonSerializer.Serialize(new ScoutWorkerReply(request.Id, reply)));
    }
    return 0;
}

Console.OutputEncoding = utf8;
try
{
    if (args.Length == 2 && args[0] == "--touch") { Print(ScoutHost.Touch(args[1])); return 0; }
    var status = ScoutHost.Status(refresh: true);
    if (!status.Ready || args.Length == 0 || args[0] == "--status") { Print(status); return 0; }
    var request = JsonSerializer.Deserialize<ScoutRequest>(Encoding.UTF8.GetString(Convert.FromBase64String(args[0]))) ?? throw new ArgumentException("Missing search request.");
    Print(ScoutHost.Search(request, fuzzyOnly: false, inlineFuzzy: true, trace: args.Contains("--diagnostic") ? Console.Error.WriteLine : null));
    return 0;
}
catch (Exception ex) { Print(new(false, [], Error: ex.Message)); return 0; }

static void Print(ScoutReply value)
{
    var json = JsonSerializer.Serialize(value);
    while (Encoding.UTF8.GetByteCount(json) > 120000 && value.Entries.Count > 0)
    { value = value with { Entries = value.Entries.Take(value.Entries.Count / 2).ToArray(), Limited = true, HasMore = true }; json = JsonSerializer.Serialize(value); }
    Console.WriteLine(json);
}

internal static class ScoutHost
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    // The orders Everything can keep ready on its own: name, path, size, date modified, run count, recently changed, date run (each ascending and descending).
    private static readonly uint[] KnownSorts = [1, 2, 3, 4, 5, 6, 13, 14, 19, 20, 21, 22, 25, 26];
    private const uint FileName = 0x1, PathPart = 0x2, Size = 0x10, DateModified = 0x40, RunCount = 0x400;
    private const uint SizeInfo = 1, DateModifiedInfo = 4;

    /// <summary>What this Everything can do, asked once the index is loaded and kept until the status is checked again.</summary>
    private sealed record Capabilities(string Version, long IndexedItems, uint FastSorts, uint Flags, bool FastSort)
    {
        public bool IsFast(uint sort) => sort is > 0 and < 32 && (FastSorts & (1u << (int)sort)) != 0;
    }
    private static Capabilities? known;

    public static ScoutReply Status(bool refresh = false)
    {
        if (Native.Everything_GetMajorVersion() == 0) { known = null; return new(false, [], Error: "The default Everything index is unavailable. Start its stable/default instance, or choose a folder to search directly."); }
        if (!Native.Everything_IsDBLoaded()) return new(false, [], Error: "Everything is still building its index. Try again shortly.", Indexing: true);
        var caps = Probe(refresh);
        return new(true, [], EngineVersion: caps.Version, IndexedItems: caps.IndexedItems, FastSort: caps.FastSort);
    }

    private static Capabilities Probe(bool refresh)
    {
        if (!refresh && known is { } cached) return cached;
        var version = $"{Native.Everything_GetMajorVersion()}.{Native.Everything_GetMinorVersion()}.{Native.Everything_GetRevision()}";
        uint fast = 0;
        foreach (var sort in KnownSorts) if (Native.Everything_IsFastSort(sort)) fast |= 1u << (int)sort;
        // Only what the index already keeps is asked for: date created and attributes are not kept by default, and asking for them (or searching them) makes Everything read them from disk.
        var flags = FileName | PathPart | RunCount;
        if (Native.Everything_IsFileInfoIndexed(SizeInfo)) flags |= Size;
        if (Native.Everything_IsFileInfoIndexed(DateModifiedInfo)) flags |= DateModified;
        long items = 0;
        try
        {
            Native.Everything_Reset();
            Native.Everything_SetRequestFlags(FileName);
            Native.Everything_SetSearchW("");
            Native.Everything_SetMax(1);
            if (Native.Everything_QueryW(true)) items = Native.Everything_GetTotResults();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        var fastSorts = (fast & (1u << 1)) != 0 && (fast & (1u << 14)) != 0 && (fast & (1u << 6)) != 0;
        return known = new(version, items, fast, flags, fastSorts);
    }

    /// <summary>Counts a file as opened in Everything's run history, so it comes first in searches from then on.</summary>
    public static ScoutReply Touch(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !Path.IsPathFullyQualified(fullPath)) return new(false, [], Error: "Missing path.");
        if (Native.Everything_GetMajorVersion() == 0) return new(false, [], Error: "Everything is unavailable.");
        Native.Everything_IncRunCountFromFileNameW(fullPath);
        return new(true, []);
    }

    /// <param name="fuzzyOnly">Runs only the slower search for typos and abbreviations (used by the separate near-match helper).</param>
    /// <param name="inlineFuzzy">Runs that search after the exact one when it found little, as the one-shot helper does.</param>
    public static ScoutReply Search(ScoutRequest request, bool fuzzyOnly, bool inlineFuzzy, Action<string>? trace = null)
    {
        var status = Status();
        if (!status.Ready) return status;
        var caps = Probe(false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Trace(string stage) => trace?.Invoke($"{clock.ElapsedMilliseconds} ms: {stage}");
        var query = new ScoutQuery(request.Query, Home);
        var kind = request.Kind;
        var limit = Math.Clamp(request.Limit, 1, 500);
        var offset = Math.Clamp(request.Offset, 0, 1_000_000);
        var candidates = new List<ScoutEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootPrefix = request.Root is { } selected ? Path.GetFullPath(selected).TrimEnd('\\') + "\\" : null;
        var homePrefix = Home.Length > 0 ? Home.TrimEnd('\\') + "\\" : null;
        uint total = 0, totalFiles = 0, totalFolders = 0, lastFiles = 0, lastFolders = 0;
        // The SDK keeps the previous query's settings between requests, so each one starts from nothing.
        Native.Everything_Reset();
        Native.Everything_SetMatchCase(false);
        Native.Everything_SetMatchWholeWord(false);
        Native.Everything_SetRegex(false);
        Native.Everything_SetRequestFlags(caps.Flags);

        ScoutReply Reply(IReadOnlyList<ScoutEntry> entries, bool limited, bool more) =>
            new(true, entries, Math.Max(total, (uint)candidates.Count), limited, null, false, totalFiles, totalFolders, (int)clock.ElapsedMilliseconds, more, caps.Version, caps.IndexedItems, caps.FastSort);

        // Everything puts the matches in the order asked for and counts them all: one query returns a page of a globally sorted list and says whether more follow.
        var sort = query.NativeSort;
        if (!fuzzyOnly && query.Filter.IsFullyNative && caps.IsFast(sort) && (query.Terms.Count == 0 || query.Filter.Sort != ScoutSort.Best))
        {
            var expression = query.NeedsPathMatch ? query.PathExpression(kind, request.Root) : query.NameExpression(kind, request.Root);
            Run(expression, query.NeedsPathMatch, sort, (uint)limit, (uint)offset, rootPrefix, out total);
            (totalFiles, totalFolders) = (lastFiles, lastFolders);
            Trace("sorted page");
            return Reply(candidates, false, total > offset + candidates.Count);
        }

        // The broad passes are capped, so a very common word is ranked from the candidates that fit rather than from every match.
        var broadMax = query.Terms.Count > 1 ? 300u : 2000u;
        if (!fuzzyOnly)
        {
            // Cheapest queries first. Name matches take a few milliseconds; matching inside full paths costs several times that, so it runs only when it can add something.
            // The name itself, or the name with any extension (readme -> readme.txt), before the capped broad passes can crowd it out with a thousand README.md.
            if (query.ExactAndStemExpression(kind, request.Root) is { } exact) { Run(exact, false, sort, 128, 0, rootPrefix, out _); Trace("exact name"); }
            // Your own files first: a search of the profile cannot be crowded out by millions of system files.
            if (rootPrefix is null && homePrefix is not null) { Run(query.NameExpression(kind, Home), query.NeedsPathMatch, sort, 1000, 0, homePrefix, out _); Trace("your files"); }
            Run(query.NameExpression(kind, request.Root), query.NeedsPathMatch, sort, broadMax, 0, rootPrefix, out total);
            (totalFiles, totalFolders) = (lastFiles, lastFolders);
            Trace("names");
            // The alphabetical cut of a very common word drops everything from b to z; the names that begin with it, newest first, make sure the recent ones are considered.
            if (query.Terms.Count == 1 && !query.HasWildcards && query.Filter.Sort == ScoutSort.Best && total > 1000
                && query.StartWithExpression(kind, request.Root ?? Home) is { } starts)
            {
                Run(starts, false, 14, 150, 0, rootPrefix ?? homePrefix, out _);
                Trace("names that begin with it");
            }
            if (query.Terms.Count > 1 && !query.NeedsPathMatch)
            {
                // The last word in the name and the rest in the path (and the other way round) is far cheaper than every word against whole paths.
                foreach (var split in query.SplitNameExpressions(kind, request.Root))
                {
                    Run(split, false, sort, 500, 0, rootPrefix, out var narrowed);
                    total = Math.Max(total, narrowed);
                }
                Trace("words split between name and folders");
                if (candidates.Count < 50)
                {
                    Run(query.PathExpression(kind, request.Root), true, sort, 2000, 0, rootPrefix, out var inPaths);
                    total = Math.Max(total, inPaths);
                    Trace("paths");
                }
            }
            else if (query.Terms.Count == 1 && candidates.Count < 25 && !query.NeedsPathMatch)
            {
                Run(query.PathExpression(kind, request.Root), true, sort, 2000, 0, rootPrefix, out var inPaths);
                total = Math.Max(total, inPaths);
                Trace("paths");
            }
        }
        if (fuzzyOnly || inlineFuzzy && candidates.Count < ScoutService.FuzzyBelow && query.Terms.Count is > 0 and <= 3 && !query.HasWildcards && !candidates.Any(x => query.Score(x) >= ScoutQuery.ExactScore))
        {
            var found = 0;
            // Swapped letters first, in your own files when the whole computer is being searched; the wider net (which tries swaps too) only when that found little.
            var nearRoot = rootPrefix is null && homePrefix is not null ? Home : request.Root;
            if (query.SmartExpression(kind, nearRoot, ScoutSmartTier.Swaps) is { } swaps)
            {
                found = (int)Run(swaps, false, sort, 2000, 0, rootPrefix ?? homePrefix, out _);
                Trace("swapped letters");
            }
            if (found < 10 && query.SmartExpression(kind, request.Root, ScoutSmartTier.Full) is { } smart)
            {
                Run(smart, false, sort, 2000, 0, rootPrefix, out var near);
                total = Math.Max(total, near);
                Trace("close matches");
            }
        }
        // Ranking looks at everything gathered and keeps the best page; one more than a page tells whether another follows.
        var ranked = query.Rank(candidates, kind, offset + limit + 1);
        var page = ranked.Skip(offset).Take(limit).ToArray();
        return Reply(page, total > broadMax, ranked.Count > offset + limit);

        uint Run(string expression, bool matchPath, uint order, uint max, uint skip, string? prefix, out uint count)
        {
            Native.Everything_SetSearchW(expression);
            Native.Everything_SetMatchPath(matchPath);
            // A person can turn fast sorting off in Everything's settings; name order is always kept ready.
            Native.Everything_SetSort(caps.IsFast(order) ? order : 1);
            Native.Everything_SetOffset(skip);
            Native.Everything_SetMax(max);
            if (!Native.Everything_QueryW(true)) throw new InvalidOperationException("Everything query failed (" + Native.Everything_GetLastError() + ").");
            count = Native.Everything_GetTotResults();
            // Not every Everything build reports the split; one that does not says 0 for both, and the page then shows no breakdown.
            lastFiles = Native.Everything_GetTotFileResults();
            lastFolders = Native.Everything_GetTotFolderResults();
            if ((ulong)lastFiles + lastFolders != count) lastFiles = lastFolders = 0;
            return ReadResults(candidates, seen, prefix);
        }
    }

    /// <summary>Reads the results of the last query. The folder and the name are pointers into the SDK's own results, so nothing is copied but the two strings that are kept.</summary>
    /// <returns>How many entries were added that were not there already.</returns>
    private static uint ReadResults(List<ScoutEntry> into, HashSet<string> seen, string? prefix)
    {
        var count = Native.Everything_GetNumResults();
        uint added = 0;
        for (uint index = 0; index < count; index++)
        {
            var name = Marshal.PtrToStringUni(Native.Everything_GetResultFileNameW(index));
            var folderPath = Marshal.PtrToStringUni(Native.Everything_GetResultPathW(index));
            if (string.IsNullOrEmpty(name) || folderPath is null) continue;
            // A drive has no folder: it is C: with nothing before it.
            var path = folderPath.Length == 0 ? (name.EndsWith(':') ? name + "\\" : name) : Path.Join(folderPath, name);
            if (!Path.IsPathFullyQualified(path)) continue;
            if (prefix is not null && !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(path)) continue;
            var folder = Native.Everything_IsFolderResult(index);
            long? size = Native.Everything_GetResultSize(index, out var bytes) && bytes >= 0 && !folder ? bytes : null;
            DateTimeOffset? modified = null;
            if (Native.Everything_GetResultDateModified(index, out var date))
                try { modified = DateTimeOffset.FromFileTime(date); } catch (ArgumentOutOfRangeException) { }
            var runs = Native.Everything_GetResultRunCount(index);
            into.Add(new(path, folder, size, modified, RunCount: (int)Math.Min(runs, int.MaxValue)));
            added++;
        }
        return added;
    }
}

internal static class Native
{
    private const string Library = "Everything64.dll";
    [DllImport(Library)] internal static extern uint Everything_GetMajorVersion();
    [DllImport(Library)] internal static extern uint Everything_GetMinorVersion();
    [DllImport(Library)] internal static extern uint Everything_GetRevision();
    [DllImport(Library)] internal static extern uint Everything_GetBuildNumber();
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_IsDBLoaded();
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_IsFastSort(uint sortType);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_IsFileInfoIndexed(uint fileInfoType);
    [DllImport(Library)] internal static extern void Everything_Reset();
    [DllImport(Library, CharSet = CharSet.Unicode)] internal static extern void Everything_SetSearchW(string value);
    [DllImport(Library)] internal static extern void Everything_SetMatchPath([MarshalAs(UnmanagedType.Bool)] bool value);
    [DllImport(Library)] internal static extern void Everything_SetMatchCase([MarshalAs(UnmanagedType.Bool)] bool value);
    [DllImport(Library)] internal static extern void Everything_SetMatchWholeWord([MarshalAs(UnmanagedType.Bool)] bool value);
    [DllImport(Library)] internal static extern void Everything_SetRegex([MarshalAs(UnmanagedType.Bool)] bool value);
    [DllImport(Library)] internal static extern void Everything_SetRequestFlags(uint value);
    [DllImport(Library)] internal static extern void Everything_SetMax(uint value);
    [DllImport(Library)] internal static extern void Everything_SetOffset(uint value);
    [DllImport(Library)] internal static extern void Everything_SetSort(uint value);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_QueryW([MarshalAs(UnmanagedType.Bool)] bool wait);
    [DllImport(Library)] internal static extern uint Everything_GetLastError();
    [DllImport(Library)] internal static extern uint Everything_GetTotResults();
    [DllImport(Library)] internal static extern uint Everything_GetTotFileResults();
    [DllImport(Library)] internal static extern uint Everything_GetTotFolderResults();
    [DllImport(Library)] internal static extern uint Everything_GetNumResults();
    // The SDK keeps these strings itself until the next query, so they are read in place and never copied into a buffer.
    [DllImport(Library)] internal static extern IntPtr Everything_GetResultFileNameW(uint index);
    [DllImport(Library)] internal static extern IntPtr Everything_GetResultPathW(uint index);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_IsFolderResult(uint index);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_GetResultSize(uint index, out long size);
    [DllImport(Library)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool Everything_GetResultDateModified(uint index, out long date);
    [DllImport(Library)] internal static extern uint Everything_GetResultRunCount(uint index);
    [DllImport(Library, CharSet = CharSet.Unicode)] internal static extern uint Everything_IncRunCountFromFileNameW(string fileName);
}
