using System.Collections.Concurrent;
using System.IO.Enumeration;

namespace TidyWindow.Next.Core;

/// <summary>
/// Measures what each rule would remove without touching anything. Every folder is split into its top-level
/// subfolders and the pieces are walked in parallel; one allocation-free pass per piece counts files and bytes.
/// A rule's finding is reported the moment its last piece finishes, so the list fills in while the scan runs.
/// </summary>
public sealed class CleanupScanner(CleanupContext context)
{
    public async Task<IReadOnlyList<CleanupFinding>> ScanAsync(IReadOnlyList<CleanupRule> rules, IProgress<CleanupFinding>? progress = null, CancellationToken cancellationToken = default)
    {
        var findings = new CleanupFinding?[rules.Count];
        var running = new Lazy<IReadOnlySet<string>>(context.RunningProcesses);
        var pieces = new ConcurrentBag<Piece>();
        var now = context.Now();
        var options = new ParallelOptions { MaxDegreeOfParallelism = context.Parallelism, CancellationToken = cancellationToken };
        // Reading folders on a spinning disk with dozens of walkers only adds seeking, and a small machine feels it. Decided once the folders are known.
        var background = false;

        void Report(int index, CleanupFinding finding) { findings[index] = finding; progress?.Report(finding); }
        CleanupFinding Finish(int index, RuleState state)
        {
            var rule = rules[index];
            var active = state.Files > 0 && rule.Processes.Any(running.Value.Contains);
            return new CleanupFinding(rule, state.Roots, state.Bytes, state.Files, state.Unreadable, active, NeedsAdmin: rule.Admin && !context.IsAdministrator, Locations: state.Locations());
        }

        await Task.Run(() =>
        {
            var roots = CleanupPaths.Plan(rules, context);
            var load = CleanupLoad.ForScan(context, roots.SelectMany(x => x));
            options.MaxDegreeOfParallelism = load.Workers; background = load.Background;
            // Cheap pass: list each folder's top level, so the expensive walks below can be shared out evenly.
            Parallel.For(0, rules.Count, options, index =>
            {
                var rule = rules[index];
                // Administrator areas are measured too: reading is allowed, and showing the size lets the user decide before any permission prompt.
                var needsAdmin = rule.Admin && !context.IsAdministrator;
                switch (rule.Action)
                {
                    case CleanupAction.RecycleBin:
                        var (bytes, items) = CleanupNative.QueryRecycleBin();
                        Report(index, new CleanupFinding(rule, [], bytes, (int)Math.Min(items, int.MaxValue), 0, false, NeedsAdmin: needsAdmin));
                        return;
                    case CleanupAction.ComponentStore:
                    case CleanupAction.DiskCleanup:
                        // Windows' own handlers do the work and report no sizes up front; a handler this Windows lacks means nothing to offer.
                        if (rule.Action == CleanupAction.DiskCleanup && !rule.Handlers.Any(handler => context.HandlerFolders(handler) is not null)) { Report(index, new CleanupFinding(rule, [], 0, 0, 0, false, NeedsAdmin: needsAdmin)); return; }
                        Report(index, new CleanupFinding(rule, [], 0, 0, 0, false, NeedsAdmin: needsAdmin, Unmeasured: true));
                        return;
                    case CleanupAction.Hibernation:
                        var length = HibernationFileSize();
                        Report(index, new CleanupFinding(rule, [], length, length > 0 ? 1 : 0, 0, false, NeedsAdmin: needsAdmin));
                        return;
                }
                var state = new RuleState(roots[index]);
                var filter = new CleanupFilter(rule, now);
                var queued = new List<Piece>();
                for (var slot = 0; slot < state.Roots.Length; slot++)
                {
                    var folders = new List<string>();
                    var top = new Tally(state.Roots[slot], filter, recurse: false, rule.Recurse ? folders : null, cancellationToken, background);
                    top.Run();
                    state.Add(top, slot);
                    queued.AddRange(folders.Select(folder => new Piece(index, state, slot, folder, filter)));
                }
                state.Pending = queued.Count;
                if (queued.Count == 0) { Report(index, Finish(index, state)); return; }
                foreach (var piece in queued) pieces.Add(piece);
            });
        }, cancellationToken).ConfigureAwait(false);

        await Parallel.ForEachAsync(pieces, options, (piece, token) =>
        {
            var tally = new Tally(piece.Folder, piece.Filter, recurse: true, null, token, background);
            tally.Run();
            piece.State.Add(tally, piece.Slot, piece.Folder);
            if (piece.State.Complete()) Report(piece.Rule, Finish(piece.Rule, piece.State));
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        return findings.Select((finding, index) => finding ?? new CleanupFinding(rules[index], [], 0, 0, 0, false)).ToArray();

        long HibernationFileSize()
        {
            var drive = context.Variable("SYSTEMDRIVE");
            if (string.IsNullOrWhiteSpace(drive)) return 0;
            try { var file = new FileInfo(Path.Combine(drive + Path.DirectorySeparatorChar, "hiberfil.sys")); return file.Exists ? file.Length : 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }
    }

    private sealed class RuleState(string[] roots)
    {
        public string[] Roots { get; } = roots;
        public long Bytes;
        public int Files;
        public int Unreadable;
        public int Pending;
        private readonly Slot[] slots = roots.Select(root => new Slot(root)).ToArray();

        /// <summary>Adds a root's own files, or (with <paramref name="folder"/>) one of its top-level subfolders.</summary>
        public void Add(Tally tally, int slot, string? folder = null)
        {
            Interlocked.Add(ref Bytes, tally.Bytes);
            Interlocked.Add(ref Files, tally.Files);
            Interlocked.Add(ref Unreadable, tally.Errors);
            slots[slot].Add(tally.Bytes, tally.Files, folder);
        }
        public bool Complete() => Interlocked.Decrement(ref Pending) == 0;

        /// <summary>Non-empty roots with their non-empty subfolders, largest first. Taken from the tallies already made, so it costs no disk access.</summary>
        public IReadOnlyList<CleanupLocation> Locations() => slots.Select(x => x.ToLocation()).Where(x => x.Bytes > 0 || x.Files > 0).OrderByDescending(x => x.Bytes).ToArray();
    }

    private sealed class Slot(string path)
    {
        private readonly List<CleanupLocation> children = [];
        private long bytes;
        private int files;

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
            lock (children) return new CleanupLocation(path, bytes, files, children.Count == 0 ? null : children.OrderByDescending(x => x.Bytes).ToArray());
        }
    }

    private sealed record Piece(int Rule, RuleState State, int Slot, string Folder, CleanupFilter Filter);

    /// <summary>Adds up the matching files of one folder. Names, sizes and times come from the directory listing itself, so there is no extra lookup per file and nothing is allocated per entry.</summary>
    private sealed class Tally(string folder, CleanupFilter filter, bool recurse, List<string>? subfolders, CancellationToken token, bool background)
        : FileSystemEnumerator<byte>(folder, CleanupFilter.Options(recurse))
    {
        private int seen;
        public long Bytes;
        public int Files;
        public int Errors;

        public void Run()
        {
            using var scope = CleanupIo.Background.Begin(background);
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
