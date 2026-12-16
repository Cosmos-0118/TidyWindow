using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

public sealed record DuplicateOptions(IReadOnlyList<string> Folders, long MinBytes = DuplicateOptions.DefaultMinBytes, bool IncludeDeveloperFolders = false)
{
    public const long DefaultMinBytes = 1024 * 1024;
    /// <summary>The sizes the page offers: 64 KB, 1 MB, 10 MB and 100 MB.</summary>
    public static readonly IReadOnlyList<long> MinimumSizes = [64 * 1024, 1024 * 1024, 10L * 1024 * 1024, 100L * 1024 * 1024];
}

public sealed record DuplicateFile(string Path, long Length, DateTimeOffset Modified);

/// <summary>Files with exactly the same content. <see cref="WastedBytes"/> is what is spent on the copies beyond the first.</summary>
public sealed record DuplicateGroup(string Hash, long Length, IReadOnlyList<DuplicateFile> Files)
{
    public long WastedBytes => Length * Math.Max(0, Files.Count - 1);
    public string Name => System.IO.Path.GetFileName(Files[0].Path);
}

public sealed record DuplicateProgress(string Phase, long Done, long Total);

/// <param name="FilesChecked">Files that were big enough to be considered.</param>
/// <param name="Unreadable">Files that could not be read (open in another program, or gone) and so were left out.</param>
public sealed record DuplicateScanResult(IReadOnlyList<DuplicateGroup> Groups, long FilesChecked, int Unreadable, TimeSpan Elapsed)
{
    public long WastedBytes => Groups.Sum(x => x.WastedBytes);
}

/// <summary>
/// Places no duplicate search may look in or touch, however it is asked: the files Windows and the programs depend on, the Recycle Bin, and TidyWindow's own undo folder (which
/// would otherwise show every held file as a copy of its original). Checked when a folder is scanned and again before any file is moved.
/// </summary>
public static class DuplicatePathGuard
{
    private static readonly string[] ProtectedNames = ["$Recycle.Bin", "System Volume Information", "$WinREAgent", "Windows.old"];

    /// <summary>The system folders, worked out once (they cannot change while the program runs) and with no trailing backslash. A folder Windows cannot name is left out.</summary>
    private static readonly string[] SystemRoots = BuildSystemRoots();

    private static string[] BuildSystemRoots()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDrive = Path.GetPathRoot(windows) ?? @"C:\";
        string[] roots =
        [
            windows, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.Combine(systemDrive, "Windows"), Path.Combine(systemDrive, "Program Files"),
            Path.Combine(systemDrive, "Program Files (x86)"), Path.Combine(systemDrive, "ProgramData")
        ];
        return roots.Where(x => x.Length > 0).Select(x => x.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <param name="extraProtected">More folders to keep out, such as the undo folder.</param>
    public static bool IsProtected(string path, IEnumerable<string>? extraProtected = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
        // A drive's root is not a place to look for copies; the person picks a folder.
        if (full.Length <= 3) return true;
        if (HasProtectedName(full)) return true;
        foreach (var root in SystemRoots)
            if (Inside(full, root)) return true;
        if (extraProtected is string[] folders)
        {
            foreach (var folder in folders)
                if (folder.Length > 0 && Inside(full, folder)) return true;
        }
        else if (extraProtected is not null)
        {
            foreach (var folder in extraProtected)
                if (folder.Length > 0 && Inside(full, folder)) return true;
        }
        return false;
    }

    /// <summary>Whether any folder name along the path is one of <see cref="ProtectedNames"/>, found without splitting the path into strings.</summary>
    private static bool HasProtectedName(string full)
    {
        var rest = full.AsSpan();
        while (!rest.IsEmpty)
        {
            var end = rest.IndexOf('\\');
            var segment = end < 0 ? rest : rest[..end];
            if (!segment.IsEmpty)
                foreach (var name in ProtectedNames)
                    if (segment.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            if (end < 0) break;
            rest = rest[(end + 1)..];
        }
        return false;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or something inside it. A folder whose name merely starts the same does not count.</summary>
    private static bool Inside(string path, string folder)
    {
        var length = folder.Length;
        while (length > 0 && folder[length - 1] == '\\') length--;
        if (path.Length < length || !path.AsSpan(0, length).Equals(folder.AsSpan(0, length), StringComparison.OrdinalIgnoreCase)) return false;
        return path.Length == length || path[length] == '\\';
    }
}

/// <summary>
/// Finds files that are exactly the same, as cheaply as the machine allows. Hashing every file would read the whole drive, so each step throws away what cannot be a copy before the
/// next, dearer, step:
/// (1) list the folders on several threads at once, with no file opened, and keep only files of a size shared with another, dropping names of one file (hard links) as they are found;
/// (2) read the first 4 KB of what is left (a file of 16 KB or less is read whole, and is done); (3) for files still tied, the middle and the last 4 KB;
/// (4) only the files that still agree are read in full, with BLAKE3. What a search learns about a file is remembered while the program runs, so the next search of a folder that has
/// not changed opens nothing. Files open elsewhere, hidden or system files, links, and files that exist only in the cloud (reading one would download it) are never looked at.
/// All the work runs on its own low-priority threads: the caller is never blocked, and the rest of the machine keeps its share.
/// </summary>
public sealed class DuplicateScanner(IEnumerable<string>? extraProtected = null)
{
    private const int PrefixBytes = 4096, InlineBytes = 16 * 1024, TailBytes = 4096, FullBufferBytes = 1024 * 1024, ProgressIntervalMilliseconds = 100;
    private readonly string[] protectedFolders = (extraProtected ?? []).ToArray();
    private readonly DuplicateHashCache cache = new();
    private int activeWorkers;

    /// <summary>How many search threads are running right now, over all searches of this scanner. Nothing is left running once a search has returned or been stopped.</summary>
    internal int ActiveWorkers => Volatile.Read(ref activeWorkers);

    /// <summary>What searches with this scanner remember about files, so that a second search of an unchanged folder opens nothing.</summary>
    internal DuplicateHashCache Cache => cache;

    /// <summary>The personal folders the page offers first: Downloads, Documents, Pictures, Videos, Music and Desktop, wherever Windows keeps them. Only those that exist.</summary>
    public static IReadOnlyList<string> DefaultFolders() =>
        new[] { "DOWNLOADS", "DOCUMENTS", "PICTURES", "VIDEOS", "MUSIC", "DESKTOP" }.Select(CleanupNative.Variable).OfType<string>().Where(Directory.Exists).ToList();

    /// <summary>
    /// Starts the search and returns at once; nothing, not even the first folder listing, runs on the calling thread. Cancelling stops every worker and ends the task as cancelled.
    /// </summary>
    public Task<DuplicateScanResult> ScanAsync(DuplicateOptions options, IProgress<DuplicateProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<DuplicateScanResult>(cancellationToken);
        var completion = new TaskCompletionSource<DuplicateScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = new Run(this, options, progress, cancellationToken);
        var coordinator = new Thread(() =>
        {
            try { completion.SetResult(run.Execute()); }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Duplicate search" };
        coordinator.Start();
        return completion.Task;
    }

    // ---- What the search keeps about each file ----

    /// <summary>A file seen by the walk, held as a plain value until it is known to share its size with another.</summary>
    private readonly record struct Candidate(string Path, long Length, long Written, long Changed, long FileId, uint Volume);

    /// <summary>A file still in the running. Its hashes fill in as the steps go on.</summary>
    private sealed class Entry(Candidate seen)
    {
        public readonly string Path = seen.Path;
        public readonly long Length = seen.Length, Written = seen.Written, Changed = seen.Changed, FileId = seen.FileId;
        public readonly uint Volume = seen.Volume;
        public Hash256 Prefix, MidSuffix, Full;
        public bool HasFull, Dead;
        public uint IdVolume;
        public ulong IdIndex;

        public DuplicateCacheKey Key => new(Volume, FileId, Length, Written, Changed);
    }

    private readonly record struct Place(string Path, Drive Drive);

    private sealed record Drive(string Root, uint Serial, bool Fast);

    private readonly record struct LengthAndHash(long Length, Hash256 Hash);

    private readonly record struct LengthAndTwoHashes(long Length, Hash256 First, Hash256 Second);

    private readonly record struct VolumeIndex(uint Volume, long Index);

    /// <summary>A worker's own buffers, so that no file costs an allocation.</summary>
    private sealed class Reader : IDisposable
    {
        public readonly Blake3Hasher Hasher = new();
        public readonly byte[] Small = new byte[InlineBytes];
        private byte[]? large;

        public byte[] Large => large ??= System.Buffers.ArrayPool<byte>.Shared.Rent(FullBufferBytes);

        public void Dispose()
        {
            if (large is null) return;
            System.Buffers.ArrayPool<byte>.Shared.Return(large);
            large = null;
        }
    }

    /// <summary>Folders waiting to be listed. A worker that finds nothing to take sleeps until another adds something or everything is done.</summary>
    private sealed class WorkList
    {
        private readonly object gate = new();
        private readonly Stack<Place> stack = new();
        private int pending;
        private bool stopped;

        public void Add(Place place)
        {
            lock (gate)
            {
                stack.Push(place);
                pending++;
                Monitor.Pulse(gate);
            }
        }

        public void Add(List<Place> places)
        {
            lock (gate)
            {
                foreach (var place in places) stack.Push(place);
                pending += places.Count;
                Monitor.PulseAll(gate);
            }
        }

        public bool TryTake(out Place place, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                while (true)
                {
                    place = default;
                    if (stopped || cancellationToken.IsCancellationRequested) return false;
                    if (stack.TryPop(out place)) return true;
                    if (pending == 0) return false;
                    Monitor.Wait(gate, 50);
                }
            }
        }

        public void Finish()
        {
            lock (gate)
            {
                if (--pending == 0) Monitor.PulseAll(gate);
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                stopped = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    /// <summary>One search from start to end. Kept apart from the scanner so that two searches never share counters.</summary>
    private sealed class Run
    {
        private readonly DuplicateScanner owner;
        private readonly DuplicateOptions options;
        private readonly IProgress<DuplicateProgress>? progress;
        private readonly CancellationToken cancellationToken;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly long minimum;
        private int unreadable, parallelism = 4;
        private long lastReport, listed;
        private bool allFast = true;

        public Run(DuplicateScanner owner, DuplicateOptions options, IProgress<DuplicateProgress>? progress, CancellationToken cancellationToken)
        {
            this.owner = owner;
            this.options = options;
            this.progress = progress;
            this.cancellationToken = cancellationToken;
            minimum = Math.Max(options.MinBytes, 1);
        }

        public DuplicateScanResult Execute()
        {
            Phase("Looking through folders", 0, 0);

            // Step 0: which folders, which drives, how many threads.
            var places = ChooseFolders();
            allFast = places.All(x => x.Drive.Fast);
            parallelism = allFast ? Math.Clamp(Environment.ProcessorCount, 4, 12) : 2;

            // Step 1: list everything, in parallel and with no file opened.
            var (entries, considered) = Walk(places);

            // Step 2: the first 4 KB (all of a small file).
            var finished = new List<Entry>();
            Order(entries, bySize: false);
            var tied = Stage(entries, "Comparing file starts", (file, reader) => ReadStart(file, reader));
            var sameStart = new List<List<Entry>>();
            foreach (var bucket in GroupBy(tied, x => new LengthAndHash(x.Length, x.Prefix)))
            {
                var files = WithoutHardLinks(bucket);
                if (files.Count < 2) continue;
                if (files[0].HasFull) finished.AddRange(files); else sameStart.Add(files);
            }

            // Step 3: the middle and the end, for files longer than 16 KB that still look alike.
            var large = sameStart.SelectMany(x => x).ToList();
            if (large.Count > 0)
            {
                Order(large, bySize: false);
                var read = Stage(large, "Comparing file starts", (file, reader) => ReadMiddleAndEnd(file, reader));
                var tiedLarge = new List<Entry>();
                foreach (var bucket in GroupBy(read, x => new LengthAndTwoHashes(x.Length, x.Prefix, x.MidSuffix)))
                {
                    if (bucket.Count < 2) continue;
                    tiedLarge.AddRange(bucket);
                }

                // Step 4: read in full only what is left.
                var needed = tiedLarge.Where(x => !x.HasFull).ToList();
                finished.AddRange(tiedLarge.Where(x => x.HasFull));
                if (needed.Count > 0)
                {
                    Phase("Reading files in full", 0, needed.Count);
                    Order(needed, bySize: true);
                    var hashed = Stage(needed, "Reading files in full", (file, reader) => ReadInFull(file, reader), phaseAlreadyReported: true);
                    finished.AddRange(hashed);
                }
            }

            var groups = GroupBy(finished.Where(x => x.HasFull && !x.Dead), x => new LengthAndHash(x.Length, x.Full))
                .Where(x => x.Count >= 2)
                .Select(x => new DuplicateGroup(x[0].Full.ToHexString(), x[0].Length, x.Select(y => new DuplicateFile(y.Path, y.Length, SpaceTreeBuilder.ToTime(y.Written))).OrderBy(y => y.Path, StringComparer.OrdinalIgnoreCase).ToList()))
                .OrderByDescending(x => x.WastedBytes).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            return new DuplicateScanResult(groups, considered, Volatile.Read(ref unreadable), clock.Elapsed);
        }

        // ---- Reporting ----

        /// <summary>A change of phase is always reported, at once.</summary>
        private void Phase(string phase, long done, long total)
        {
            if (progress is null) return;
            Volatile.Write(ref lastReport, Environment.TickCount64);
            progress.Report(new DuplicateProgress(phase, done, total));
        }

        /// <summary>A count moving on is reported at most every 100 ms however many threads are counting, so the page is never flooded.</summary>
        private void Tick(string phase, long done, long total)
        {
            if (progress is null) return;
            var now = Environment.TickCount64;
            var last = Volatile.Read(ref lastReport);
            if (now - last < ProgressIntervalMilliseconds || Interlocked.CompareExchange(ref lastReport, now, last) != last) return;
            progress.Report(new DuplicateProgress(phase, done, total));
        }

        // ---- Step 0: folders and drives ----

        private List<Place> ChooseFolders()
        {
            var drives = new Dictionary<string, Drive>(StringComparer.OrdinalIgnoreCase);
            var folders = new List<string>();
            foreach (var folder in options.Folders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                string full;
                try { full = Path.GetFullPath(folder); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                // Judged before the trailing backslash goes: "C:" alone would mean the current folder of the drive, and "C:\" is a whole drive.
                if (DuplicatePathGuard.IsProtected(full, owner.protectedFolders)) continue;
                full = full.TrimEnd('\\');
                if (Directory.Exists(full)) folders.Add(full);
            }

            // Shortest first, so that a folder inside one already chosen is found to be redundant (and a folder chosen twice is dropped).
            folders.Sort((a, b) => a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
            var kept = new List<string>();
            foreach (var folder in folders)
            {
                var redundant = false;
                foreach (var earlier in kept)
                {
                    if (folder.Length >= earlier.Length && folder.StartsWith(earlier, StringComparison.OrdinalIgnoreCase) && (folder.Length == earlier.Length || folder[earlier.Length] == '\\')) { redundant = true; break; }
                }
                if (!redundant) kept.Add(folder);
            }

            var places = new List<Place>(kept.Count);
            foreach (var folder in kept)
            {
                var root = Path.GetPathRoot(folder) ?? folder;
                if (!drives.TryGetValue(root, out var drive))
                    drives[root] = drive = new Drive(root, StorageWin32.VolumeSerial(folder), StorageWin32.IsSsd(folder) ?? true);
                places.Add(new Place(folder, drive));
            }
            return places;
        }

        // ---- Step 1: the walk ----

        private (List<Entry> Entries, long Considered) Walk(List<Place> places)
        {
            if (places.Count == 0) return ([], 0);
            var work = new WorkList();
            foreach (var place in places) work.Add(place);
            var walkers = new Walker[parallelism];
            for (var i = 0; i < walkers.Length; i++) walkers[i] = new Walker(this, work);

            RunWorkers(walkers.Length, index => walkers[index].Run(), work.Stop);

            var total = 0;
            foreach (var walker in walkers) total += walker.Files.Count;
            var all = new Candidate[total];
            var at = 0;
            foreach (var walker in walkers)
            {
                CollectionsMarshal.AsSpan(walker.Files).CopyTo(all.AsSpan(at));
                at += walker.Files.Count;
            }

            // Two chosen folders can only overlap through a different spelling of one path, which is gone by now; but a path is only ever listed once.
            if (places.Count > 1)
            {
                var seen = new HashSet<string>(total, StringComparer.OrdinalIgnoreCase);
                var distinct = new List<Candidate>(total);
                foreach (var candidate in all)
                    if (seen.Add(candidate.Path)) distinct.Add(candidate);
                all = distinct.ToArray();
            }
            var considered = (long)all.Length;

            // A size nobody else has cannot be a copy: no file with it is ever opened.
            var shared = WithSharedSize(all);

            // Two names of one file are one file: the one with the shortest path is kept. (An index of 0 means the listing could not say; those are sorted out when opened.)
            var byFile = new Dictionary<VolumeIndex, int>();
            var kept = new List<Candidate>(shared.Count);
            foreach (var candidate in shared)
            {
                if (candidate.FileId == 0) { kept.Add(candidate); continue; }
                ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(byFile, new VolumeIndex(candidate.Volume, candidate.FileId), out var known);
                if (!known) { slot = kept.Count; kept.Add(candidate); }
                else if (Shorter(candidate.Path, kept[slot].Path)) kept[slot] = candidate;
            }

            var entries = WithSharedSize(kept.ToArray()).Select(x => new Entry(x)).ToList();
            return (entries, considered);
        }

        private static List<Candidate> WithSharedSize(Candidate[] candidates)
        {
            var counts = new Dictionary<long, int>();
            foreach (var candidate in candidates)
                CollectionsMarshal.GetValueRefOrAddDefault(counts, candidate.Length, out _)++;
            var shared = new List<Candidate>();
            foreach (var candidate in candidates)
                if (counts[candidate.Length] >= 2) shared.Add(candidate);
            return shared;
        }

        private static bool Shorter(string a, string b) => a.Length != b.Length ? a.Length < b.Length : string.Compare(a, b, StringComparison.OrdinalIgnoreCase) < 0;

        /// <summary>One thread of the walk. It gathers what it finds in its own list, so the threads never wait on one another for that.</summary>
        private sealed class Walker
        {
            private const uint Skipped = StorageWin32.ReparseAttribute | StorageWin32.HiddenAttribute | StorageWin32.SystemAttribute | StorageWin32.OfflineAttribute | StorageWin32.RecallOnOpenAttribute | StorageWin32.RecallOnDataAccessAttribute;

            private readonly Run run;
            private readonly WorkList work;
            private readonly List<Place> found = [];
            private readonly StorageWin32.IdEntryHandler handler;
            private string folder = "";
            private Drive drive = null!;

            public readonly List<Candidate> Files = [];

            public Walker(Run run, WorkList work)
            {
                this.run = run;
                this.work = work;
                handler = Entry;
            }

            public void Run()
            {
                while (work.TryTake(out var place, run.cancellationToken))
                {
                    try
                    {
                        folder = place.Path;
                        drive = place.Drive;
                        var before = Files.Count;
                        StorageWin32.ListWithIds(folder, handler);
                        if (found.Count > 0)
                        {
                            work.Add(found);
                            found.Clear();
                        }
                        if (Files.Count > before)
                            run.Tick("Looking through folders", Interlocked.Add(ref run.listed, Files.Count - before), 0);
                    }
                    finally { work.Finish(); }
                }
            }

            private void Entry(ReadOnlySpan<char> name, uint attributes, long size, long written, long changed, long fileId)
            {
                if ((attributes & StorageWin32.DirectoryAttribute) != 0)
                {
                    if ((attributes & (StorageWin32.ReparseAttribute | StorageWin32.HiddenAttribute | StorageWin32.SystemAttribute)) != 0) return;
                    if (!run.options.IncludeDeveloperFolders && (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))) return;
                    var path = Join(name);
                    if (!DuplicatePathGuard.IsProtected(path, run.owner.protectedFolders)) found.Add(new Place(path, drive));
                    return;
                }
                // Nothing is allocated for a file that is too small, hidden, a link, or not on this machine.
                if ((attributes & Skipped) != 0 || size < run.minimum) return;
                Files.Add(new Candidate(Join(name), size, written, changed, fileId, drive.Serial));
            }

            private string Join(ReadOnlySpan<char> name) => folder.EndsWith('\\') ? string.Concat(folder, name) : string.Concat(folder.AsSpan(), @"\", name);
        }

        // ---- Running threads ----

        /// <summary>
        /// Runs <paramref name="body"/> on <paramref name="count"/> threads (this one is the first), each one low priority, and returns when all have ended. A failure on any of them stops the
        /// others and is thrown here, so that no thread outlives the search.
        /// </summary>
        private void RunWorkers(int count, Action<int> body, Action? stop = null)
        {
            Exception? fault = null;
            void Guard(int index)
            {
                Interlocked.Increment(ref owner.activeWorkers);
                try { body(index); }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref fault, ex, null);
                    stop?.Invoke();
                }
                finally { Interlocked.Decrement(ref owner.activeWorkers); }
            }

            var threads = new List<Thread>(Math.Max(0, count - 1));
            for (var i = 1; i < count; i++)
            {
                var index = i;
                var thread = new Thread(() => Guard(index)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Duplicate search worker" };
                try { thread.Start(); threads.Add(thread); }
                catch (OutOfMemoryException) { break; }
            }
            Guard(0);
            foreach (var thread in threads) thread.Join();
            if (fault is not null) ExceptionDispatchInfo.Capture(fault).Throw();
            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>Gives every file to <paramref name="step"/> on several threads, a few files at a time. Files that could not be read are counted and left out of what is returned.</summary>
        private List<Entry> Stage(List<Entry> files, string phase, Action<Entry, Reader> step, bool phaseAlreadyReported = false)
        {
            if (files.Count == 0) return [];
            if (!phaseAlreadyReported) Phase(phase, 0, files.Count);
            const int Batch = 16;
            var next = 0;
            long done = 0;
            var workers = Math.Clamp((files.Count + Batch - 1) / Batch, 1, parallelism);
            RunWorkers(workers, _ =>
            {
                using var reader = new Reader();
                while (true)
                {
                    var start = Interlocked.Add(ref next, Batch) - Batch;
                    if (start >= files.Count) return;
                    var end = Math.Min(start + Batch, files.Count);
                    for (var i = start; i < end; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        step(files[i], reader);
                    }
                    Tick(phase, Interlocked.Add(ref done, end - start), files.Count);
                }
            });
            Phase(phase, files.Count, files.Count);
            var alive = new List<Entry>(files.Count);
            foreach (var file in files)
                if (!file.Dead) alive.Add(file);
            return alive;
        }

        /// <summary>On a spinning disk, files are read in the order they lie on it, so the heads sweep instead of jumping; otherwise the biggest go first so that no big file is left for last.</summary>
        private void Order(List<Entry> files, bool bySize)
        {
            if (!allFast) files.Sort((a, b) => a.Volume != b.Volume ? a.Volume.CompareTo(b.Volume) : a.FileId.CompareTo(b.FileId));
            else if (bySize) files.Sort((a, b) => b.Length.CompareTo(a.Length));
        }

        private static List<List<Entry>> GroupBy<TKey>(IEnumerable<Entry> files, Func<Entry, TKey> key) where TKey : notnull
        {
            var buckets = new Dictionary<TKey, List<Entry>>();
            foreach (var file in files)
            {
                var bucket = key(file);
                if (!buckets.TryGetValue(bucket, out var list)) buckets[bucket] = list = [];
                list.Add(file);
            }
            return buckets.Values.ToList();
        }

        /// <summary>Names of one file are one file: where the listing could not say which are, the open files can, and only the shortest path of each is kept.</summary>
        private static List<Entry> WithoutHardLinks(List<Entry> files)
        {
            if (files.All(x => x.FileId != 0)) return files;
            var byFile = new Dictionary<VolumeIndex, Entry>();
            var kept = new List<Entry>(files.Count);
            foreach (var file in files)
            {
                if (file.FileId != 0) { kept.Add(file); continue; }
                var identity = new VolumeIndex(file.IdVolume, (long)file.IdIndex);
                if (!byFile.TryGetValue(identity, out var other)) { byFile[identity] = file; kept.Add(file); }
                else if (Shorter(file.Path, other.Path))
                {
                    kept[kept.IndexOf(other)] = file;
                    byFile[identity] = file;
                }
            }
            return kept;
        }

        // ---- Reading ----

        private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

        private static SafeFileHandle Open(string path, FileOptions options) =>
            File.OpenHandle(CleanupIo.Extended(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);

        /// <summary>Reads exactly <paramref name="buffer"/>.Length bytes from <paramref name="offset"/>, however many reads Windows splits that into. False if the file ends first.</summary>
        private static bool ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
        {
            while (!buffer.IsEmpty)
            {
                var got = RandomAccess.Read(handle, buffer, offset);
                if (got <= 0) return false;
                buffer = buffer[got..];
                offset += got;
            }
            return true;
        }

        private void Fail(Entry file)
        {
            if (file.Dead) return;
            file.Dead = true;
            Interlocked.Increment(ref unreadable);
        }

        /// <summary>Step 2: a file of 16 KB or less is read whole and hashed, which settles it; a bigger one has its first 4 KB hashed.</summary>
        private void ReadStart(Entry file, Reader reader)
        {
            var cacheable = file.FileId != 0;
            if (cacheable && owner.cache.TryGet(file.Key, out var known))
            {
                if (file.Length <= InlineBytes ? known.Has(DuplicateCacheRecord.HasFull) : known.Has(DuplicateCacheRecord.HasPrefix))
                {
                    if (file.Length <= InlineBytes) { file.Full = known.Full; file.HasFull = true; file.Prefix = known.Full; }
                    else file.Prefix = known.Prefix;
                    return;
                }
            }

            try
            {
                using var handle = Open(file.Path, FileOptions.None);
                if (RandomAccess.GetLength(handle) != file.Length) { Fail(file); return; }
                if (!cacheable)
                {
                    if (StorageWin32.Identity(handle) is not { } identity) { Fail(file); return; }
                    file.IdVolume = identity.Volume;
                    file.IdIndex = identity.Index;
                }

                var inline = file.Length <= InlineBytes;
                var bytes = reader.Small.AsSpan(0, inline ? (int)file.Length : PrefixBytes);
                if (!ReadExactly(handle, bytes, 0)) { Fail(file); return; }
                reader.Hasher.Reset();
                reader.Hasher.Update(bytes);
                file.Prefix = reader.Hasher.FinalizeHash256();
                if (inline)
                {
                    file.Full = file.Prefix;
                    file.HasFull = true;
                }
                if (cacheable) owner.cache.Store(file.Key, inline ? DuplicateCacheRecord.HasFull : DuplicateCacheRecord.HasPrefix, file.Prefix);
            }
            catch (Exception ex) when (IsFileError(ex)) { Fail(file); }
        }

        /// <summary>Step 3: a hash of 4 KB from the middle (at a 4 KB boundary) and the last 4 KB together.</summary>
        private void ReadMiddleAndEnd(Entry file, Reader reader)
        {
            var cacheable = file.FileId != 0;
            if (cacheable && owner.cache.TryGet(file.Key, out var known) && known.Has(DuplicateCacheRecord.HasMidSuffix))
            {
                file.MidSuffix = known.MidSuffix;
                if (known.Has(DuplicateCacheRecord.HasFull))
                {
                    file.Full = known.Full;
                    file.HasFull = true;
                }
                return;
            }

            try
            {
                using var handle = Open(file.Path, FileOptions.None);
                if (RandomAccess.GetLength(handle) != file.Length) { Fail(file); return; }
                var middle = Math.Clamp((file.Length / 2) & ~4095L, PrefixBytes, file.Length - TailBytes);
                var bytes = reader.Small.AsSpan(0, TailBytes * 2);
                if (!ReadExactly(handle, bytes[..TailBytes], middle) || !ReadExactly(handle, bytes[TailBytes..], file.Length - TailBytes)) { Fail(file); return; }
                reader.Hasher.Reset();
                reader.Hasher.Update(bytes);
                file.MidSuffix = reader.Hasher.FinalizeHash256();
                if (cacheable) owner.cache.Store(file.Key, DuplicateCacheRecord.HasMidSuffix, file.MidSuffix);
            }
            catch (Exception ex) when (IsFileError(ex)) { Fail(file); }
        }

        /// <summary>
        /// Step 4: the whole file, read once from start to end and hashed as it streams by. A file that is not the length it was, before or after, or that gives fewer bytes than it
        /// should, was being changed while it was read, and is left out rather than risk calling it a copy.
        /// </summary>
        private void ReadInFull(Entry file, Reader reader)
        {
            try
            {
                using var handle = Open(file.Path, FileOptions.SequentialScan);
                if (RandomAccess.GetLength(handle) != file.Length) { Fail(file); return; }
                var buffer = reader.Large;
                reader.Hasher.Reset();
                long offset = 0;
                while (offset < file.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var got = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, file.Length - offset)), offset);
                    if (got <= 0) { Fail(file); return; }
                    reader.Hasher.Update(buffer.AsSpan(0, got));
                    offset += got;
                }
                if (offset != file.Length || RandomAccess.GetLength(handle) != file.Length) { Fail(file); return; }
                file.Full = reader.Hasher.FinalizeHash256();
                file.HasFull = true;
                if (file.FileId != 0) owner.cache.Store(file.Key, DuplicateCacheRecord.HasFull, file.Full);
            }
            catch (Exception ex) when (IsFileError(ex)) { Fail(file); }
        }
    }
}
