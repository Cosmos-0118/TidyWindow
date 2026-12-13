using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// One Windows PowerShell 5.1 that stays open for a whole visit of the helper. Starting one costs about half a second (more the first time it loads the app modules), and a removal runs
/// several scripts per app, so a run of forty apps started it a hundred times. Here it is started once, the first time a script needs it, and every script after that is sent down its input.
/// <para>
/// It is the same program, started the same way as every one-shot script (Windows PowerShell 5.1, the same module path, System32 as its folder; see <see cref="DebloatProcess.StartInfo"/>), and it runs the same
/// scripts. Framing: each request is one line, <c>base64(utf-8 script)|sentinel</c>. The worker runs the script, then answers with <c>o:base64(its output)</c>, <c>e:base64(the error it stopped with)</c>
/// and <c>sentinel|exit code</c>. Anything else it prints is ignored. A script that runs too long, a stop that is asked for, or a worker that has died ends the worker;
/// the next script starts a fresh one, so one bad script never leaves the helper without PowerShell.
/// </para>
/// <para>
/// The worker's loop is passed on the command line rather than read from standard input as <c>-Command -</c> would: PowerShell reads ahead on its own input and would take the first requests for commands.
/// </para>
/// </summary>
public sealed class DebloatPowerShellSession : IDisposable
{
    // Reads one request per line and answers it. Every statement is on one line because it travels on the command line.
    internal const string Loop =
        "while($true){$l=[Console]::In.ReadLine();if($null -eq $l){break};$i=$l.LastIndexOf('|');$s=$l.Substring($i+1);$code=0;$o='';$e='';" +
        "try{$c=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($l.Substring(0,$i)));$r=@(& ([scriptblock]::Create($c)));$o=($r|ForEach-Object{\"$_\"}) -join \"`n\"}" +
        "catch{$code=1;$e=$_.Exception.Message};" +
        "[Console]::Out.WriteLine('o:'+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($o)));" +
        "[Console]::Out.WriteLine('e:'+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($e)));" +
        "[Console]::Out.WriteLine($s+'|'+$code)}";

    private const int MaxErrorText = 4000;

    private readonly object gate = new();
    private readonly Func<ProcessStartInfo> start;
    private readonly StringBuilder errors = new();
    private volatile Process? process;
    private StreamWriter? input;
    private BlockingCollection<string?>? lines;
    private volatile bool disposed;

    public DebloatPowerShellSession() : this(null) { }

    /// <param name="start">How the worker is started. Tests give their own; the helper always uses <see cref="DefaultStart"/>.</param>
    internal DebloatPowerShellSession(Func<ProcessStartInfo>? start) => this.start = start ?? DefaultStart;

    /// <summary>How many workers have been started. More than one means an earlier one was ended and replaced.</summary>
    internal int Starts { get; private set; }

    /// <summary>The worker is up now.</summary>
    internal bool IsRunning => process is { } p && !SafeExited(p);

    /// <summary>The hardened start of the worker: Windows PowerShell 5.1, no profile, nothing to ask, only the modules Windows ships, System32 as its folder.</summary>
    internal static ProcessStartInfo DefaultStart()
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(DebloatProcess.Prelude + Loop));
        return DebloatProcess.StartInfo(DebloatProcess.PowerShell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded]);
    }

    internal static string Request(string script, string sentinel) => Convert.ToBase64String(Encoding.UTF8.GetBytes(script)) + "|" + sentinel;

    internal static string Text(string base64)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(base64)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>Runs a script in the worker and returns what it printed. Like <see cref="DebloatProcess.Script"/>, a script that runs past <paramref name="timeout"/> ends the worker and comes back as timed out.</summary>
    /// <exception cref="OperationCanceledException">A stop was asked for; the worker was ended.</exception>
    internal DebloatProcess.Result Run(string script, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!cancellationToken.CanBeCanceled) cancellationToken = DebloatProcess.CurrentStop;
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Held until the script is really done, so closing the app waits for it, as it does for a one-shot script.
            using var lease = ChildProcesses.Begin();
            EnsureStarted();
            var sentinel = "TW" + Guid.NewGuid().ToString("N");
            var deadline = Stopwatch.StartNew();
            string? output = null, error = null;
            try
            {
                lock (errors) errors.Clear();
                input!.WriteLine(Request(script, sentinel));
                input.Flush();
                while (true)
                {
                    var left = timeout - deadline.Elapsed;
                    if (left <= TimeSpan.Zero || !lines!.TryTake(out var line, (int)Math.Min(int.MaxValue, Math.Ceiling(left.TotalMilliseconds)), cancellationToken))
                    {
                        // Still running: it cannot be told to stop, so it is ended and the next script gets a fresh one.
                        Reset();
                        return new(-1, "", true);
                    }
                    if (line is null) return Died();
                    if (line.StartsWith("o:", StringComparison.Ordinal)) output = Text(line[2..]);
                    else if (line.StartsWith("e:", StringComparison.Ordinal)) error = Text(line[2..]);
                    else if (line.StartsWith(sentinel + "|", StringComparison.Ordinal))
                    {
                        var code = int.TryParse(line.AsSpan(sentinel.Length + 1), out var parsed) ? parsed : 1;
                        return new(code, (output ?? "").Trim(), false, (error ?? "").Trim());
                    }
                }
            }
            catch (OperationCanceledException)
            {
                Reset();
                throw;
            }
            catch (IOException)
            {
                // The worker went away while it was being written to.
                return Died();
            }
        }
    }

    private DebloatProcess.Result Died()
    {
        string text;
        lock (errors) text = errors.ToString().Trim();
        Reset();
        // What it printed on its error output arrives as PowerShell's serialised records (progress included), so it is turned back into plain messages first.
        var detail = DebloatProcess.Decode(text);
        return new(-1, "", false, "Windows PowerShell stopped before it answered." + (detail.Length > 0 ? " " + detail : ""));
    }

    private void EnsureStarted()
    {
        if (process is { } running && !SafeExited(running)) return;
        Reset();
        var info = start();
        info.RedirectStandardInput = true;
        // No byte order mark: it would sit in front of the first request.
        info.StandardInputEncoding = new UTF8Encoding(false);
        var worker = Process.Start(info) ?? throw new InvalidOperationException("Windows PowerShell could not be started.");
        ProcessJob.TryAttach(worker);
        worker.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errors) if (errors.Length < MaxErrorText) errors.AppendLine(e.Data);
        };
        worker.BeginErrorReadLine();
        var queue = new BlockingCollection<string?>();
        var reader = worker.StandardOutput;
        // One thread reads the worker's output for as long as it lives, so waiting for an answer can have a time limit.
        _ = Task.Factory.StartNew(() =>
        {
            try
            {
                string? line;
                while ((line = reader.ReadLine()) is not null) queue.Add(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { try { queue.Add(null); } catch (InvalidOperationException) { } }
        }, TaskCreationOptions.LongRunning);
        input = worker.StandardInput;
        lines = queue;
        process = worker;
        Starts++;
    }

    /// <summary>Ends the worker and everything it started. The next script starts another.</summary>
    private void Reset()
    {
        var worker = process;
        process = null;
        input = null;
        lines = null;
        if (worker is null) return;
        Kill(worker);
        worker.Dispose();
    }

    private static bool SafeExited(Process worker)
    {
        try { return worker.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { return true; }
    }

    private static void Kill(Process worker)
    {
        try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException or AggregateException) { }
    }

    /// <summary>Ends the worker at once, without waiting for a script that is still running; that script ends as stopped.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var worker = process;
        if (worker is not null) Kill(worker);
        // When no script is running the worker is tidied up here; one that is running notices the ended worker and tidies up itself.
        if (Monitor.TryEnter(gate))
        {
            try { Reset(); }
            finally { Monitor.Exit(gate); }
        }
    }
}
