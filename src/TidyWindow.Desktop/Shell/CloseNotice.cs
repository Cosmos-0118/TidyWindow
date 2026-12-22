using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>What the window says while it waits for running work to reach a safe stop before it closes.</summary>
internal static class CloseNotice
{
    public static string Finishing(QueueEntry? running)
    {
        if (running is null) return L.Get("app.wrapping_up_this_window_closes_by_itself");
        if (running.Operation.Fix is not null)
            return L.Format("app.is_finishing_the_step_it_is_on_ending", ("name", running.Operation.Name));
        return L.Format("app.stopping_this_window_closes_by_itself", ("name", running.Operation.Name));
    }
}
