namespace TidyWindow.Next.Core;

/// <summary>
/// For work that is given up on while it may still be running: a task nobody awaits and that later faults is rethrown by the finalizer as an unobserved exception,
/// which the app logs as a bug. When the failure is expected (a pipe closed under a write, a helper that exited while nobody listened), the task is marked observed here.
/// </summary>
internal static class TaskObservation
{
    /// <summary>Marks a fault of <paramref name="task"/>, now or later, as observed. Returns the same task, so it can still be awaited or waited on.</summary>
    public static Task ObserveFaults(this Task task)
    {
        if (task.IsFaulted) { _ = task.Exception; return task; }
        if (task.IsCompleted) return task;
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <inheritdoc cref="ObserveFaults(Task)"/>
    public static Task<T> ObserveFaults<T>(this Task<T> task)
    {
        _ = ((Task)task).ObserveFaults();
        return task;
    }
}
