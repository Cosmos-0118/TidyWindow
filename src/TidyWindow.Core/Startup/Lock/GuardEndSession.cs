namespace TidyWindow.Next.Core;

/// <summary>
/// What the startup watcher does when Windows tells it the session is ending. The rules are kept apart from the window that receives the messages so they can be tested.
/// There are two very different endings. Signing out or restarting asks every program to leave, and the watcher takes one last look at the rules after the ordinary programs have
/// written what they write on the way out. An installer's Restart Manager asks the program to close (<see cref="CloseApp"/>) so it can replace the program's file: that last look
/// would start the SYSTEM watcher right in the middle of the upgrade, so it is skipped, and the watcher only has to leave quickly. Either way it never makes Windows wait
/// for it: the first question is answered "yes, end it" without doing anything.
/// </summary>
/// <param name="finalSweep">The last look at the rules.</param>
/// <param name="exit">Ends the watcher: destroys its window, which ends its message loop.</param>
public sealed class GuardEndSession(Action finalSweep, Action exit)
{
    public const uint QueryEndSessionMessage = 0x0011, EndSessionMessage = 0x0016;
    /// <summary>ENDSESSION_CLOSEAPP: the program is asked to close because an installer needs its files, not because the person is signing out.</summary>
    public const long CloseApp = 0x00000001;

    private bool finalSweepDone;

    /// <summary>Whether the last look has been taken. It is taken at most once, however many notices arrive.</summary>
    public bool Swept => finalSweepDone;

    /// <returns>True when <paramref name="message"/> is one of the two session-ending notices; <paramref name="result"/> is then the answer to give Windows.</returns>
    public bool Handle(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        switch (message)
        {
            case QueryEndSessionMessage:
                // Nothing to do while Windows is still asking: a look here (the old behaviour) started a new SYSTEM watcher in the middle of an upgrade.
                result = 1;
                return true;
            case EndSessionMessage:
                result = IntPtr.Zero;
                // The session really is ending (and not an ending that was called off).
                if (wParam == IntPtr.Zero) return true;
                var closeApp = (lParam.ToInt64() & CloseApp) != 0;
                if (!closeApp && !finalSweepDone)
                {
                    finalSweepDone = true;
                    finalSweep();
                }
                // Without this the watcher keeps waiting for a message that never comes, and Restart Manager has to end it after its own timeout.
                exit();
                return true;
            default:
                result = IntPtr.Zero;
                return false;
        }
    }
}
