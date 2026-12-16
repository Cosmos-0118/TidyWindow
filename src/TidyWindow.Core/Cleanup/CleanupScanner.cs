using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Threading.Channels;

namespace TidyWindow.Next.Core;

/// <summary>
/// Measures what each rule would remove without touching anything. Every folder is split into its top-level
/// subfolders and the pieces are walked in parallel; one allocation-free pass per piece counts files and bytes.
/// A rule's finding is reported the moment its last piece finishes, so the list fills in while the scan runs: rules that need no search are
/// scanning straight away, the slow search for Chromium apps in the profile runs beside them, and its folders join the scan when it is done.
/// A few workers (see <see cref="CleanupLoad"/>) each switch to Windows' background mode once, so a small machine stays usable.
/// </summary>
public sealed class CleanupScanner(CleanupContext context)
{
    /// <param name="projectFolders">Folders the person added for their own code. Each is searched for build outputs that are proven rebuildable (see <see cref="ProjectArtifactDiscovery"/>), one rule per project, found beside the catalog's rules and added after them.</param>
    public async Task<IReadOnlyList<CleanupFinding>> ScanAsync(IReadOnlyList<CleanupRule> rules, IProgress<CleanupFinding>? progress = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? projectFolders = null)
    {
        var findings = new CleanupFinding?[rules.Count];
        var projects = new ConcurrentQueue<CleanupFinding>();
        await Task.Run(() => Scan(rules, findings, projects, projectFolders, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        return findings.Select((finding, index) => finding ?? new CleanupFinding(rules[index], [], 0, 0, 0, false)).Concat(projects.OrderBy(x => x.Rule.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    private void Scan(IReadOnlyList<CleanupRule> rules, CleanupFinding?[] findings, ConcurrentQueue<CleanupFinding> projects, IReadOnlyList<string>? projectFolders, IProgress<CleanupFinding>? progress, CancellationToken cancellationToken)
    {
        var load = CleanupLoad.ForContext(context);
        var workers = Math.Max(1, load.Workers);
        var background = load.Background;
        var running = new Lazy<IReadOnlySet<string>>(context.RunningProcesses);
        var now = context.Now();
        using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stopSource.Token;
        var errors = new ConcurrentQueue<Exception>();
        var queue = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        var tasks = new List<Task>();
        // Everything that can still produce work holds one count; the queue is closed when the last of them lets go.
        var outstanding = 1;

        void Release() { if (Interlocked.Decrement(ref outstanding) == 0) queue.Writer.TryComplete(); }
        void Post(Work work) { Interlocked.Increment(ref outstanding); if (!queue.Writer.TryWrite(work)) Release(); }
        void Fail(Exception ex) { errors.Enqueue(ex); try { stopSource.Cancel(); } catch (ObjectDisposedException) { } }
        void Report(int index, CleanupFinding finding) { findings[index] = finding; progress?.Report(finding); }
        // A rule's last piece is done: its finding goes to its place in the catalog, or (a project rule, which has no place there) to the extra findings.
        void ReportDone(RuleState state)
        {
            var finding = Finish(state);
            if (state.Index >= 0) findings[state.Index] = finding; else projects.Enqueue(finding);
            progress?.Report(finding);
        }
        CleanupFinding Finish(RuleState state)
        {
            var rule = state.Rule;
            var active = state.Files > 0 && rule.Processes.Any(running.Value.Contains);
            return new CleanupFinding(rule, state.Roots, state.Bytes, state.Files, state.Unreadable, active, NeedsAdmin: rule.Admin && !context.IsAdministrator, Locations: state.Locations());
        }
        void Spawn(Action action)
        {
            Interlocked.Increment(ref outstanding);
            tasks.Add(Task.Factory.StartNew(() =>
            {
                using var scope = CleanupIo.Background.Begin(background);
                try { action(); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Fail(ex); }
                finally { Release(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        void Process(Work work)
        {
            var state = work.State;
            var top = work.Folder is null;
            var folder = work.Folder ?? state.RootAt(work.Slot);
            var subfolders = top && state.Rule.Recurse ? new List<string>() : null;
            var tally = new Tally(folder, state.Filter, recurse: !top, subfolders, token);
            tally.Run();
            state.Add(tally, work.Slot, top ? null : folder);
            if (subfolders is { Count: > 0 })
            {
                // Counted before they are queued, so the rule cannot look finished while they are waiting.
                Interlocked.Add(ref state.Pending, subfolders.Count);
                foreach (var sub in subfolders) Post(new Work(state, work.Slot, sub));
            }
            if (state.Complete()) ReportDone(state);
        }

        void Worker()
        {
            // The mode is set once per worker thread, not once per folder.
            using var scope = CleanupIo.Background.Begin(background);
            var reader = queue.Reader;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (!reader.TryRead(out var work))
                    {
                        if (!reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult()) return;
                        continue;
                    }
                    try { Process(work); }
                    finally { Release(); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Fail(ex); }
        }

        try
        {
            // What needs no folders is known at once, and the Recycle Bin (a shell call that can be slow) has a thread of its own so it holds nobody up.
            var scanned = new List<int>();
            for (var index = 0; index < rules.Count; index++)
            {
                var rule = rules[index];
                var at = index;
                // Administrator areas are measured too: reading is allowed, and showing the size lets the user decide before any permission prompt.
                var needsAdmin = rule.Admin && !context.IsAdministrator;
                switch (rule.Action)
                {
                    case CleanupAction.RecycleBin:
                        Spawn(() =>
                        {
                            var (bytes, items) = CleanupNative.QueryRecycleBin();
                            Report(at, new CleanupFinding(rule, [], bytes, (int)Math.Min(items, int.MaxValue), 0, false, NeedsAdmin: needsAdmin));
                        });
                        break;
                    case CleanupAction.ComponentStore:
                    case CleanupAction.DiskCleanup:
                        // Windows' own handlers do the work and report no sizes up front; a handler this Windows lacks means nothing to offer.
                        if (rule.Action == CleanupAction.DiskCleanup && !rule.Handlers.Any(handler => context.HandlerFolders(handler) is not null)) Report(index, new CleanupFinding(rule, [], 0, 0, 0, false, NeedsAdmin: needsAdmin));
                        else Report(index, new CleanupFinding(rule, [], 0, 0, 0, false, NeedsAdmin: needsAdmin, Unmeasured: true));
                        break;
                    case CleanupAction.Hibernation:
                        var length = HibernationFileSize();
                        Report(index, new CleanupFinding(rule, [], length, length > 0 ? 1 : 0, 0, false, NeedsAdmin: needsAdmin));
                        break;
                    default:
                        scanned.Add(index);
                        break;
                }
            }

            var plan = new CleanupPaths.RootPlan(rules, context, workers, background, token);
            var states = new RuleState[rules.Count];
            foreach (var index in scanned)
            {
                var discovering = plan.DiscoverRules.Contains(index);
                var state = states[index] = new RuleState(rules[index], index, plan.Roots[index], new CleanupFilter(rules[index], now), discovering);
                if (state.Pending == 0) { ReportDone(state); continue; }
                for (var slot = 0; slot < state.RootCount; slot++) Post(new Work(state, slot, null));
            }

            for (var i = 0; i < workers; i++) tasks.Add(Task.Factory.StartNew(Worker, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));

            if (plan.DiscoverRules.Count > 0)
            {
                // The Chromium search is the slowest step and the least urgent: it runs beside the scan on half the workers, and what it finds is scanned as it arrives.
                Spawn(() =>
                {
                    var found = CleanupPaths.DiscoverChromium(context, plan.Owned, Math.Max(1, workers / 2), background, token);
                    foreach (var index in plan.DiscoverRules)
                    {
                        token.ThrowIfCancellationRequested();
                        var state = states[index];
                        if (state is null) continue;
                        var added = plan.AddDiscovered(index, found);
                        var first = state.AddRoots(added);
                        for (var slot = first; slot < first + added.Length; slot++) Post(new Work(state, slot, null));
                        // The search's own hold on the rule is let go once its folders are queued.
                        if (state.Complete()) ReportDone(state);
                    }
                });
            }

            if (projectFolders is { Count: > 0 })
            {
                // The person's own project folders are searched beside everything else, on half the workers like the Chromium search; each project's build outputs are scanned as soon as it is found.
                Spawn(() =>
                {
                    var found = new ProjectArtifactDiscovery(context).Discover(projectFolders, Math.Max(1, workers / 2), background, token);
                    foreach (var project in found)
                    {
                        token.ThrowIfCancellationRequested();
                        // A folder a catalog rule already cleans whole is counted there; counting it here as well would count (and clean) its files twice.
                        var roots = project.Roots.Where(root => !plan.Overlaps(root)).ToArray();
                        if (roots.Length == 0) continue;
                        var state = new RuleState(project.Rule, -1, roots, new CleanupFilter(project.Rule, now), discovering: false);
                        for (var slot = 0; slot < state.RootCount; slot++) Post(new Work(state, slot, null));
                    }
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(ex); }
        finally { Release(); }

        Task.WaitAll(tasks.ToArray());
        if (errors.TryPeek(out var error)) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private long HibernationFileSize()
    {
        var drive = context.Variable("SYSTEMDRIVE");
        if (string.IsNullOrWhiteSpace(drive)) return 0;
        try { var file = new FileInfo(Path.Combine(drive + Path.DirectorySeparatorChar, "hiberfil.sys")); return file.Exists ? file.Length : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>A walk of one folder: a root's own files (<paramref name="Folder"/> null) or one of its top-level subfolders.</summary>
    private sealed record Work(RuleState State, int Slot, string? Folder);

    private sealed class RuleState
    {
        private readonly List<Slot> slots = [];
        private readonly object gate = new();
        public long Bytes;
        public int Files;
        public int Unreadable;
        public int Pending;
        public CleanupFilter Filter { get; }
        public CleanupRule Rule { get; }
        /// <summary>Where the rule's finding goes in the catalog's list; -1 for a project rule, which is not in it.</summary>
        public int Index { get; }

        /// <param name="discovering">The rule still has folders coming from the Chromium search; it counts one extra piece of work until they have been added.</param>
        public RuleState(CleanupRule rule, int index, string[] roots, CleanupFilter filter, bool discovering)
        {
            Rule = rule; Index = index;
            Filter = filter;
            foreach (var root in roots) slots.Add(new Slot(root));
            Pending = roots.Length + (discovering ? 1 : 0);
        }

        public int RootCount { get { lock (gate) return slots.Count; } }
        public string RootAt(int slot) { lock (gate) return slots[slot].Path; }
        public string[] Roots { get { lock (gate) return slots.Select(x => x.Path).ToArray(); } }

        /// <summary>Adds roots found after the rule started, and returns the slot of the first. Each is counted as work still to do.</summary>
        public int AddRoots(string[] added)
        {
            lock (gate)
            {
                var first = slots.Count;
                foreach (var root in added) slots.Add(new Slot(root));
                Interlocked.Add(ref Pending, added.Length);
                return first;
            }
        }

        /// <summary>Adds a root's own files, or (with <paramref name="folder"/>) one of its top-level subfolders.</summary>
        public void Add(Tally tally, int slot, string? folder = null)
        {
            Interlocked.Add(ref Bytes, tally.Bytes);
            Interlocked.Add(ref Files, tally.Files);
            Interlocked.Add(ref Unreadable, tally.Errors);
            Slot target; lock (gate) target = slots[slot];
            target.Add(tally.Bytes, tally.Files, folder);
        }
        public bool Complete() => Interlocked.Decrement(ref Pending) == 0;

        /// <summary>Non-empty roots with their non-empty subfolders, largest first. Taken from the tallies already made, so it costs no disk access.</summary>
        public IReadOnlyList<CleanupLocation> Locations()
        {
            Slot[] copy; lock (gate) copy = slots.ToArray();
            return copy.Select(x => x.ToLocation()).Where(x => x.Bytes > 0 || x.Files > 0).OrderByDescending(x => x.Bytes).ToArray();
        }
    }

    private sealed class Slot(string path)
    {
        private readonly List<CleanupLocation> children = [];
        private long bytes;
        private int files;

        public string Path { get; } = path;

        public void Add(long addedBytes, int addedFiles, string? folder)
        {
            lock (children)
            {
                bytes += addedBytes; files += addedFiles;
                if (folder is not null && (addedBytes > 0 || addedFiles > 0)) children.Add(new CleanupLocation(folder, addedBytes, addedFiles));
            }
        }

        public CleanupLocation ToLocation()
        {
            lock (children) return new CleanupLocation(Path, bytes, files, children.Count == 0 ? null : children.OrderByDescending(x => x.Bytes).ToArray());
        }
    }

    /// <summary>Adds up the matching files of one folder. Names, sizes and times come from the directory listing itself, so there is no extra lookup per file and nothing is allocated per entry.</summary>
    private sealed class Tally(string folder, CleanupFilter filter, bool recurse, List<string>? subfolders, CancellationToken token)
        : FileSystemEnumerator<byte>(folder, CleanupFilter.Options(recurse))
    {
        private int seen;
        public long Bytes;
        public int Files;
        public int Errors;

        /// <summary>Runs on a worker that has already switched to background mode when the load asks for it.</summary>
        public void Run()
        {
            try { while (MoveNext()) { } }
            finally { Dispose(); }
        }

        protected override byte TransformEntry(ref FileSystemEntry entry) => 0;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            if ((++seen & 0x3FF) == 0) token.ThrowIfCancellationRequested();
            if (entry.IsDirectory) { subfolders?.Add(entry.ToFullPath()); return false; }
            if (filter.Matches(ref entry)) { Bytes += entry.Length; Files++; }
            return false;
        }

        protected override bool ContinueOnError(int error) { Errors++; return true; }
    }
}
