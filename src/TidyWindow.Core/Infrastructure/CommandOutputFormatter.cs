using System.Text;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

public enum OutputTone { Normal, Information, Progress, Success, Warning, Error, Muted }
/// <summary>
/// What a line is in the account of a run, so it can be laid out: a <see cref="Heading"/> opens a step ("OK  Stop Windows Update",
/// "Step 2 of 8: …"), and the lines under it are <see cref="FormattedOutputLine.Nested"/>: the <see cref="Command"/> that ran, a
/// <see cref="Meta"/> line (exit code, time), a <see cref="Quote"/> of what it said, or its plain output. A <see cref="Summary"/> closes the run.
/// </summary>
public enum OutputRole { Line, Heading, Command, Meta, Quote, Summary }
public sealed record FormattedOutputLine(string Text, OutputTone Tone, OutputRole Role = OutputRole.Line, string Badge = "", bool Nested = false)
{
    public string Label => Badge.Length > 0 ? Badge : Role != OutputRole.Line ? "" : Tone switch { OutputTone.Error => "ERROR", OutputTone.Warning => "WARN", OutputTone.Success => "OK", OutputTone.Progress => "STEP", _ => "" };
}
public static partial class CommandOutputFormatter
{
    public static IReadOnlyList<FormattedOutputLine> Format(IEnumerable<CommandOutput> segments)
    {
        var result = new List<FormattedOutputLine>();
        var line = new StringBuilder(); var kind = CommandOutputKind.Output;
        // Inside a step every line belongs to it, until the next step or the closing summary.
        FormattedOutputLine? step = null;
        void Flush()
        {
            var text = line.ToString().TrimEnd(); line.Clear();
            if (text.Length == 0) return;
            var shaped = Shape(text, kind, step);
            if (shaped.Role == OutputRole.Heading) step = shaped;
            else if (shaped.Role == OutputRole.Summary) step = null;
            result.Add(shaped);
        }
        foreach (var segment in segments)
        {
            if (segment.Kind != kind && line.Length > 0) Flush();
            kind = segment.Kind;
            foreach (var c in PackageOutputParser.Clean(segment.Text))
            {
                if (c is '\r' or '\n') Flush();
                else if (!char.IsControl(c) || c == '\t') line.Append(c);
            }
        }
        Flush();
        if (result.Count <= 600) return result;
        return [new("Earlier lines omitted; showing the latest 600 lines.", OutputTone.Muted, OutputRole.Summary), .. result.TakeLast(600)];
    }

    /// <summary>
    /// Gives one line its place in the run's account. Two shapes are recognised: the record a fix keeps ("OK       title", then lines indented
    /// nine spaces: "ran: …", "exit code 0, took …", quoted output), and the live output of a fix ("Step 2 of 8: title", "Running: …", the
    /// command's own output, "Done in 1.2 s."). Anything else is an ordinary line, toned by <see cref="Classify"/>.
    /// </summary>
    private static FormattedOutputLine Shape(string text, CommandOutputKind kind, FormattedOutputLine? step)
    {
        var nested = step is not null;
        try
        {
            if (kind is CommandOutputKind.Output or CommandOutputKind.Information or CommandOutputKind.Notice)
            {
                if (RecordHead().Match(text) is { Success: true } head)
                {
                    var (badge, headTone) = head.Groups[1].Value switch
                    {
                        "OK" => ("OK", OutputTone.Success),
                        "WARNING" => ("WARN", OutputTone.Warning),
                        "SKIPPED" => ("SKIPPED", OutputTone.Warning),
                        "FAILED" => ("FAILED", OutputTone.Error),
                        "STOPPED" => ("STOPPED", OutputTone.Warning),
                        _ => ("NOT RUN", OutputTone.Muted)
                    };
                    return new(head.Groups[2].Value, headTone, OutputRole.Heading, badge);
                }
                if (nested && RecordBody().Match(text) is { Success: true } body)
                {
                    var rest = body.Groups[1].Value;
                    if (rest.StartsWith("ran: ", StringComparison.Ordinal)) return new(rest[5..], OutputTone.Information, OutputRole.Command, Nested: true);
                    if (rest.StartsWith("would have run: ", StringComparison.Ordinal)) return new(rest[16..], OutputTone.Muted, OutputRole.Command, Nested: true);
                    if (rest.StartsWith("exit code ", StringComparison.Ordinal) || rest.StartsWith("did not finish", StringComparison.Ordinal))
                        return new(rest, step!.Tone is OutputTone.Success or OutputTone.Muted ? OutputTone.Muted : step.Tone, OutputRole.Meta, Nested: true);
                    if (rest.Length >= 2 && rest[0] == '“' && rest[^1] == '”')
                    {
                        var said = rest[1..^1];
                        return new(said, Classify(said) is var t && t is OutputTone.Error or OutputTone.Warning ? t : OutputTone.Normal, OutputRole.Quote, Nested: true);
                    }
                    return new(rest, Classify(rest), OutputRole.Line, Nested: true);
                }
                if (RecordTook().IsMatch(text)) return new(text, OutputTone.Muted, OutputRole.Summary);
                if (RecordStoppedAt().IsMatch(text)) return new(text, OutputTone.Error, OutputRole.Summary);
            }
            if (kind == CommandOutputKind.Progress && LiveStep().Match(text) is { Success: true } live)
                return new(live.Groups[3].Value, OutputTone.Information, OutputRole.Heading, $"{live.Groups[1].Value}/{live.Groups[2].Value}");
            if (nested && kind == CommandOutputKind.Command && text.StartsWith("Running: ", StringComparison.Ordinal))
                return new(text[9..], OutputTone.Information, OutputRole.Command, Nested: true);
            if (nested && kind is CommandOutputKind.Success or CommandOutputKind.Warning && !StepEnd().IsMatch(text) && LiveClose().IsMatch(text))
                return new(text, kind == CommandOutputKind.Success ? OutputTone.Success : OutputTone.Warning, OutputRole.Summary);
        }
        catch (RegexMatchTimeoutException) { }
        var tone = Classify(text, kind);
        if (!nested) return new(text, tone);
        // A step's own result ("Done in 1.2 s.", "Failed with exit code 5.") reads as its outcome, not as one more line of output.
        return kind is CommandOutputKind.Success or CommandOutputKind.Warning or CommandOutputKind.Error && StepEnd().IsMatch(text)
            ? new(text, tone, OutputRole.Meta, Nested: true)
            : new(text, tone, OutputRole.Line, Nested: true);
    }
    public static OutputTone Classify(string text, CommandOutputKind kind = CommandOutputKind.Output)
    {
        if (kind == CommandOutputKind.Warning) return OutputTone.Warning;
        if (kind == CommandOutputKind.Progress) return OutputTone.Progress;
        if (kind == CommandOutputKind.Success) return OutputTone.Success;
        // An echoed command is shown as written: its text (for example "$_.Exception.Message") is not output to judge.
        if (kind == CommandOutputKind.Command) return OutputTone.Information;
        try
        {
            if (Failure().IsMatch(NoFailure().Replace(text, ""))) return OutputTone.Error;
            if (Warning().IsMatch(text)) return OutputTone.Warning;
            if (kind == CommandOutputKind.Error) return OutputTone.Error;
            if (Success().IsMatch(text)) return OutputTone.Success;
            if (Step().IsMatch(text)) return OutputTone.Progress;
        }
        // Output is only semi-trusted text: a line built to make the patterns crawl is shown plainly rather than holding up the page.
        catch (RegexMatchTimeoutException) { return kind == CommandOutputKind.Error ? OutputTone.Error : OutputTone.Normal; }
        return kind is CommandOutputKind.Information or CommandOutputKind.Notice ? OutputTone.Information : OutputTone.Normal;
    }
    /// <summary>Like <see cref="Classify"/> for a finished step written in plain words: a non-zero exit code ("it returned 1603") is a failure, and the restart codes are a warning.</summary>
    public static OutputTone ClassifyStep(string text)
    {
        var tone = Classify(text);
        if (tone is not (OutputTone.Normal or OutputTone.Information or OutputTone.Progress)) return tone;
        Match exit;
        try { exit = ExitCode().Match(text); }
        catch (RegexMatchTimeoutException) { return tone; }
        if (!exit.Success) return tone;
        return exit.Groups[1].Value is "3010" or "1641" ? OutputTone.Warning : OutputTone.Error;
    }
    // Every pattern has a time limit, and none may look an unbounded distance ahead: a line can be as long as the whole captured output.
    private const int PatternTimeout = 250;
    [GeneratedRegex(@"\b(?:returned|exit code|exited with(?: code)?)\s+(?!0\b)(\d+)\b", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex ExitCode();
    [GeneratedRegex(@"\b(error|failed|failure|fatal|exception|access denied|permission denied|could not|couldn.t)\b", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex Failure();
    [GeneratedRegex(@"\b(no errors?|0 errors?|without errors?|no failures?|0 failures?)\b", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex NoFailure();
    [GeneratedRegex(@"\b(warning|warn|restart required|reboot required|deprecated|checksum.{0,200}skip)\b", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex Warning();
    [GeneratedRegex(@"\bsuccess(?:ful(?:ly)?)?\b|\b(?:installed|updated|uninstalled|completed) successfully\b|^(?:done|complete|verified|already installed)\b", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex Success();
    [GeneratedRegex(@"^\s*(?:downloading|extracting|installing|updating|uninstalling|checking|verifying|linking|creating|adding|setting|removing)\b|\b\d{1,3}(?:\.\d+)?%", RegexOptions.IgnoreCase, PatternTimeout)]
    private static partial Regex Step();
    [GeneratedRegex(@"^(OK|WARNING|SKIPPED|FAILED|NOT RUN|STOPPED) {2,}(\S.*)$", RegexOptions.None, PatternTimeout)]
    private static partial Regex RecordHead();
    [GeneratedRegex(@"^ {9}(\S.*)$", RegexOptions.None, PatternTimeout)]
    private static partial Regex RecordBody();
    [GeneratedRegex(@"^Took \d[\d.,]* ?\w*\.?$", RegexOptions.None, PatternTimeout)]
    private static partial Regex RecordTook();
    [GeneratedRegex(@"^(?:Stopped at “|It was stopped before it finished\.$)", RegexOptions.None, PatternTimeout)]
    private static partial Regex RecordStoppedAt();
    [GeneratedRegex(@"^Step (\d+) of (\d+): (\S.*)$", RegexOptions.None, PatternTimeout)]
    private static partial Regex LiveStep();
    [GeneratedRegex(@"^\S.{0,300}? (?:finished|was stopped before it finished)(?:[.,]| but)", RegexOptions.None, PatternTimeout)]
    private static partial Regex LiveClose();
    [GeneratedRegex(@"^(?:Done in |Finished with exit code |Failed with exit code |This step did not work|This clean-up step did not work|Stopped before it finished|Stopped\. Only)", RegexOptions.None, PatternTimeout)]
    private static partial Regex StepEnd();
}
