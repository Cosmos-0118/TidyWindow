using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

// What the startup watcher does when Windows says the session is ending: answer at once, take its last look at the rules only when the person is really signing out
// or restarting, and leave quickly when an installer asked it to close.
public sealed class GuardEndSessionTests
{
    private const uint QueryEndSession = 0x0011, EndSession = 0x0016;
    private const long CloseApp = 0x00000001, Logoff = 0x80000000L;

    private sealed class Calls
    {
        public int Sweeps, Exits;
        public GuardEndSession Session => new(() => Sweeps++, () => Exits++);
    }

    [Fact]
    public void TheMessageNumbersAreWindowsOwn()
    {
        Assert.Equal(QueryEndSession, GuardEndSession.QueryEndSessionMessage);
        Assert.Equal(EndSession, GuardEndSession.EndSessionMessage);
        Assert.Equal(CloseApp, GuardEndSession.CloseApp);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(Logoff)]
    [InlineData(CloseApp)]
    [InlineData(CloseApp | Logoff)]
    public void WhileWindowsIsStillAskingTheAnswerIsYesAndNothingIsDone(long lParam)
    {
        var calls = new Calls();
        var session = calls.Session;

        var handled = session.Handle(QueryEndSession, IntPtr.Zero, (IntPtr)lParam, out var result);

        Assert.True(handled);
        Assert.Equal((IntPtr)1, result);
        Assert.Equal(0, calls.Sweeps);
        Assert.Equal(0, calls.Exits);
        Assert.False(session.Swept);
    }

    [Fact]
    public void AnEndingThatWasCalledOffDoesNothing()
    {
        var calls = new Calls();
        var session = calls.Session;

        var handled = session.Handle(EndSession, IntPtr.Zero, IntPtr.Zero, out var result);

        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, result);
        Assert.Equal(0, calls.Sweeps);
        Assert.Equal(0, calls.Exits);
        Assert.False(session.Swept);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(Logoff)]
    [InlineData(CloseApp)]
    public void AnEndingThatWasCalledOffDoesNothingWhateverItWasAbout(long lParam)
    {
        var calls = new Calls();

        Assert.True(calls.Session.Handle(EndSession, IntPtr.Zero, (IntPtr)lParam, out _));

        Assert.Equal(0, calls.Sweeps);
        Assert.Equal(0, calls.Exits);
    }

    [Fact]
    public void AnInstallerAskingTheWatcherToCloseSkipsTheLastLookAndLeaves()
    {
        var calls = new Calls();
        var session = calls.Session;

        var handled = session.Handle(EndSession, (IntPtr)1, (IntPtr)CloseApp, out var result);

        Assert.True(handled);
        Assert.Equal(IntPtr.Zero, result);
        Assert.Equal(0, calls.Sweeps);
        Assert.Equal(1, calls.Exits);
        Assert.False(session.Swept);
    }

    [Fact]
    public void SigningOutTakesTheLastLookOnceEvenIfToldTwiceAndLeaves()
    {
        var calls = new Calls();
        var session = calls.Session;

        Assert.True(session.Handle(EndSession, (IntPtr)1, IntPtr.Zero, out _));
        Assert.True(session.Handle(EndSession, (IntPtr)1, IntPtr.Zero, out _));

        Assert.Equal(1, calls.Sweeps);
        Assert.True(session.Swept);
        // Leaving is asked for each time: a second notice must still be able to end the window.
        Assert.Equal(2, calls.Exits);
    }

    [Theory]
    [InlineData(Logoff)]
    [InlineData(0x4L)]
    public void RestartingOrShuttingDownAlsoTakesTheLastLook(long lParam)
    {
        var calls = new Calls();
        var session = calls.Session;

        Assert.True(session.Handle(EndSession, (IntPtr)1, (IntPtr)lParam, out _));

        Assert.Equal(1, calls.Sweeps);
        Assert.Equal(1, calls.Exits);
    }

    [Fact]
    public void ACloseThatComesAfterTheLastLookStillLeavesWithoutAnotherLook()
    {
        var calls = new Calls();
        var session = calls.Session;

        session.Handle(EndSession, (IntPtr)1, IntPtr.Zero, out _);
        session.Handle(EndSession, (IntPtr)1, (IntPtr)CloseApp, out _);

        Assert.Equal(1, calls.Sweeps);
        Assert.Equal(2, calls.Exits);
    }

    [Fact]
    public void AnythingElseIsLeftForTheWindowToHandle()
    {
        var calls = new Calls();

        var handled = calls.Session.Handle(0x0010 /* WM_CLOSE */, (IntPtr)1, IntPtr.Zero, out var result);

        Assert.False(handled);
        Assert.Equal(IntPtr.Zero, result);
        Assert.Equal(0, calls.Sweeps);
        Assert.Equal(0, calls.Exits);
    }

    [Fact]
    public void ALastLookThatFailsStillCountsAsTakenSoItIsNeverRepeated()
    {
        var sweeps = 0;
        var session = new GuardEndSession(() => { sweeps++; throw new InvalidOperationException("rules unreadable"); }, () => { });

        Assert.Throws<InvalidOperationException>(() => session.Handle(EndSession, (IntPtr)1, IntPtr.Zero, out _));
        Assert.True(session.Swept);
        Assert.True(session.Handle(EndSession, (IntPtr)1, IntPtr.Zero, out _));
        Assert.Equal(1, sweeps);
    }
}
