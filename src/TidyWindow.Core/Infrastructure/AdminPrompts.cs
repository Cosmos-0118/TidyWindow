namespace TidyWindow.Next.Core;

/// <summary>
/// Whether a tool is expected to put up its own Windows permission prompt. Hints such as "Windows asks when you tick one" are only true while the administrator session
/// (<see cref="ElevationBrokerSession"/>) is not running: once it is active, or being started, every tool runs through it and nothing asks again, so those hints are left out.
/// </summary>
public static class AdminPrompts
{
    private static Func<bool> brokerOn = static () => false;

    /// <summary>True when a tool that needs administrator rights will ask Windows for permission itself; false while the administrator session covers it.</summary>
    public static bool WillAsk => !brokerOn();

    /// <summary>Raised, on whichever thread made the change, when <see cref="WillAsk"/> may have changed.</summary>
    public static event Action? Changed;

    /// <summary>Follows <paramref name="session"/>: its running (or starting) state turns the prompt hints off.</summary>
    public static void Follow(ElevationBrokerSession session)
    {
        brokerOn = () => session.State is ElevationBrokerState.Active or ElevationBrokerState.Starting;
        session.StateChanged += () => Changed?.Invoke();
    }

    /// <summary>Replaces the source of the answer. For tests and for a session that is not the app's own.</summary>
    public static void Use(Func<bool> brokerIsOn) { brokerOn = brokerIsOn; Changed?.Invoke(); }
}
