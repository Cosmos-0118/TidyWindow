using System.Globalization;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>How far one step of a running or finished fix got.</summary>
public enum FixStepState
{
    Waiting,
    Running,
    Done,
    /// <summary>The check before it found nothing wrong, so it was left alone.</summary>
    NotNeeded,
    /// <summary>A check or verification that found something wrong.</summary>
    Found,
    /// <summary>It gave a warning, or did not work and the fix went on.</summary>
    Warned,
    Failed,
    /// <summary>The fix ended before its turn came.</summary>
    NotRun
}

/// <summary>
/// Follows a fix from the lines <see cref="FixRunner"/> writes, so a page can show each step's state while it runs. What was read stays known:
/// the output kept for the screen is limited, and its oldest lines are dropped first.
/// </summary>
public sealed partial class FixProgress(int count)
{
    private readonly FixStepState[] states = new FixStepState[count];

    /// <summary>One state for each step, in the order they run.</summary>
    public IReadOnlyList<FixStepState> States => states;

    /// <summary>Reads the output so far. <paramref name="ended"/> says that nothing more will come.</summary>
    public void Read(IReadOnlyList<CommandOutput> output, bool ended)
    {
        var current = -1;
        foreach (var part in output)
        {
            // What a script prints is Output; only the runner's own lines say where the fix is.
            if (part.Kind is CommandOutputKind.Output or CommandOutputKind.Command or CommandOutputKind.Transfer) continue;
            foreach (var line in part.Text.Split('\n'))
            {
                if (part.Kind == CommandOutputKind.Progress && Step().Match(line) is { Success: true } step
                    && int.Parse(step.Groups[2].Value, CultureInfo.InvariantCulture) == states.Length
                    && int.Parse(step.Groups[1].Value, CultureInfo.InvariantCulture) is var number && number >= 1 && number <= states.Length)
                {
                    current = number - 1;
                    // Steps come one after another, so an earlier one still marked as running lost its last line to the limit.
                    for (var i = 0; i < current; i++) if (states[i] == FixStepState.Running) states[i] = FixStepState.Done;
                    if (states[current] == FixStepState.Waiting) states[current] = FixStepState.Running;
                }
                else if (current >= 0 && Outcome(part.Kind, line) is { } outcome) states[current] = outcome;
            }
        }
        // A step that was passed over was not run: after a failure or a stop, only those that put things back still are.
        var last = Array.FindLastIndex(states, x => x != FixStepState.Waiting);
        for (var i = 0; i < states.Length; i++)
        {
            if (states[i] == FixStepState.Waiting && (ended || i < last)) states[i] = FixStepState.NotRun;
            else if (states[i] == FixStepState.Running && ended) states[i] = FixStepState.Failed;
        }
    }

    private static FixStepState? Outcome(CommandOutputKind kind, string line) => kind switch
    {
        CommandOutputKind.Success when line.StartsWith("Done in ", StringComparison.Ordinal) => FixStepState.Done,
        CommandOutputKind.Information when line.StartsWith("Not needed: ", StringComparison.Ordinal) => FixStepState.NotNeeded,
        CommandOutputKind.Warning when line.StartsWith("Checked in ", StringComparison.Ordinal) => FixStepState.Found,
        CommandOutputKind.Warning when line.StartsWith("Finished with exit code ", StringComparison.Ordinal) || line.StartsWith("This step did not work ", StringComparison.Ordinal)
            || line.StartsWith("This clean-up step did not work ", StringComparison.Ordinal) => FixStepState.Warned,
        CommandOutputKind.Warning when line.StartsWith("Stopped before it finished", StringComparison.Ordinal) => FixStepState.Failed,
        CommandOutputKind.Error when line.StartsWith("Failed with exit code ", StringComparison.Ordinal) => FixStepState.Failed,
        _ => null
    };

    [GeneratedRegex(@"^Step (\d{1,3}) of (\d{1,3}): ", RegexOptions.CultureInvariant)]
    private static partial Regex Step();
}
