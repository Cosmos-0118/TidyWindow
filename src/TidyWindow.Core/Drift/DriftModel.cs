namespace TidyWindow.Next.Core;

/// <summary>The four places where TidyWindow records what a person wants, and so can notice that Windows undid it.</summary>
public enum DriftDomain { Tune, Quiet, Debloat, Startup }

/// <summary>One thing TidyWindow changed that no longer matches what was asked for. <see cref="Id"/> is the item's id on its own page.</summary>
/// <param name="Since">When the change that is now undone was made.</param>
/// <param name="CanReapply">False when the item cannot be changed on this PC right now (<see cref="Note"/> says why); it can still be dismissed.</param>
public sealed record DriftItem(DriftDomain Domain, string Id, string Name, string Detail, DateTimeOffset Since, bool CanReapply = true, string? Note = null)
{
    /// <summary>The same item always has the same key, whatever the case of its id.</summary>
    public string Key => $"{Domain}:{Id.ToUpperInvariant()}";

    public string DomainName => Domain switch { DriftDomain.Quiet => "Quiet", DriftDomain.Debloat => "Debloat", DriftDomain.Startup => "Startup", _ => "Tune" };
}

/// <summary>What one page has recorded, and which of it has drifted.</summary>
/// <param name="Tracked">How many items the page's history holds.</param>
public sealed record DriftScan(int Tracked, IReadOnlyList<DriftItem> Drifted);

/// <summary>How a re-apply or a dismissal ended. <see cref="Declined"/> means the person said no to the Windows permission prompt: nothing was changed.</summary>
public sealed record DriftOutcome(bool Ok, string? Error = null, bool Declined = false, string? Note = null)
{
    /// <summary>The same words as a key the app can translate, for the common replies. Logs keep the English.</summary>
    public LocalizableText? ErrorKey { get; init; }
    public LocalizableText? NoteKey { get; init; }

    public static DriftOutcome Done { get; } = new(true);
    public static DriftOutcome WithNote(string? note, LocalizableText? key = null) => string.IsNullOrWhiteSpace(note) ? Done : new(true, Note: note) { NoteKey = key };
    public static DriftOutcome Failed(string? error, LocalizableText? key = null) => string.IsNullOrWhiteSpace(error)
        ? new(false, "Windows did not accept the change.") { ErrorKey = LocalizableText.Get("reply.windows_did_not_accept") }
        : new(false, error) { ErrorKey = key };
    public static DriftOutcome Cancelled { get; } = new(false, "You declined the permission prompt, so nothing was changed.", true) { ErrorKey = LocalizableText.Get("reply.prompt_declined") };
}

/// <summary>Live step progress while scanning domains for drift.</summary>
public sealed record DriftScanProgress(DriftDomain Domain, bool Finished, int Drifted = 0);

/// <summary>Live step progress while re-applying drifted items one by one.</summary>
public sealed record DriftStepProgress(int Index, int Total, DriftItem Item, bool Finished, DriftOutcome? Outcome = null);

/// <summary>What a "re-apply all" did, item by item. When the prompt is declined the remaining items are not tried.</summary>
public sealed record DriftBatch(IReadOnlyList<(DriftItem Item, DriftOutcome Outcome)> Results, bool Declined)
{
    public int Fixed => Results.Count(x => x.Outcome.Ok);
    public int Failed => Results.Count(x => !x.Outcome.Ok && !x.Outcome.Declined);
}

/// <summary>The Windows build an update leaves behind: 26100.3775 is <see cref="Build"/> 26100 and <see cref="Revision"/> 3775.</summary>
public sealed record WindowsBuild(string Name, string DisplayVersion, int Build, int Revision)
{
    public static WindowsBuild Unknown { get; } = new("Windows", "", 0, 0);
    public bool Known => Build > 0;
    /// <summary>"26100.3775", "26100" when the update number is not known, "unknown" when nothing could be read.</summary>
    public string Number => Build <= 0 ? "unknown" : Revision > 0 ? $"{Build}.{Revision}" : Build.ToString();
    /// <summary>"Windows 11 Pro 24H2 (26100.3775)"</summary>
    public string Text => string.Join(' ', new[] { Name, DisplayVersion }.Where(x => x.Length > 0)) + (Known ? $" ({Number})" : "");
}

/// <summary>Windows moved from one build to another between two checks.</summary>
public sealed record BuildChange(string From, string To, DateTimeOffset At)
{
    public string Sentence => $"Windows updated from {From} to {To}";
}

/// <summary>What is kept between checks, in the Drift folder: the build last seen, when, and an update that has not been acknowledged yet.</summary>
public sealed record DriftState(int Build, int Revision, string DisplayVersion, DateTimeOffset CheckedAt, BuildChange? Updated = null);

/// <summary>The result of one check.</summary>
/// <param name="Updated">Windows updated since the person last acknowledged it, or null.</param>
/// <param name="Problems">Pages that could not be read this time. Their items are simply missing from the list.</param>
public sealed record DriftReport(WindowsBuild Windows, BuildChange? Updated, IReadOnlyList<DriftItem> Items, int Tracked, IReadOnlyList<string> Problems, DateTimeOffset CheckedAt)
{
    public int Drifted => Items.Count;
}

/// <summary>Where one page's records and the PC are compared, and where a drifted item is put right or accepted. Every change goes through that page's own manager.</summary>
public interface IDriftSource
{
    DriftDomain Domain { get; }
    Task<DriftScan> ScanAsync(CancellationToken cancellationToken = default);
    /// <exception cref="OperationCanceledException">The person declined the administrator prompt.</exception>
    Task<DriftOutcome> ReapplyAsync(string id, CancellationToken cancellationToken = default);
    /// <summary>Accepts what Windows has now: forgets the item, so it is no longer expected to be as it was.</summary>
    /// <exception cref="OperationCanceledException">Ending a rule that needed the administrator prompt was declined.</exception>
    Task<DriftOutcome> DismissAsync(string id, CancellationToken cancellationToken = default);
}

public interface IDriftStateStore
{
    DriftState? Load();
    void Save(DriftState state);
}

public interface IWindowsBuildReader
{
    WindowsBuild Read();
}
