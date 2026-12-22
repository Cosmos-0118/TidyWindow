using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.Store.Preview.InstallControl;
using Windows.Foundation;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Updates a Store (MSIX) app through Windows' own Store install service (<see cref="AppInstallManager"/>), the way the Microsoft Store and WinGet's own Store code do. It works in process, without
/// administrator rights, and sees products that WinGet's <c>msstore</c> source does not list (device-manufacturer, unlisted and system-component products, 0x8A150014). The update is found by product id,
/// then by package family; a queued item that is stuck is restarted or cancelled first, as WinGet does. Nothing is started when the service cannot be used: the result is then null and the caller uses WinGet.
/// </summary>
/// <param name="timeout">How long to wait for the Store to finish one update. Ten minutes by default.</param>
public sealed class WindowsStoreAppUpdater(TimeSpan? timeout = null) : IStoreAppUpdater
{
    private const string StoreClient = "Microsoft.WindowsStore";
    private const string StorePublisher = "CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US";
    private const string ClientId = "TidyWindow";
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan RestartAfter = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(10);

    private static readonly CommandResult NoUpdate = new(unchecked((int)0x8A15002B), "No applicable update found in the Microsoft Store.", "");
    private readonly TimeSpan limit = timeout ?? TimeSpan.FromMinutes(10);

    private enum Existing { None, Restarted, Canceled }

    /// <summary>What was found for the app: its queue items, or an answer that ends the update (a policy block, nothing offered).</summary>
    private sealed record Acquired(IReadOnlyList<AppInstallItem> Items, CommandResult? Answer = null);

    public async Task<CommandResult?> UpdateAsync(StoreAppUpdateRequest request, IProgress<CommandOutput>? progress = null, CancellationToken token = default)
    {
        AppInstallManager manager;
        try { manager = new AppInstallManager(); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PlatformNotSupportedException or TypeLoadException) { return null; }

        Acquired acquired;
        try { acquired = await AcquireAsync(manager, request, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        // The install service itself cannot be reached (access denied, switched off, not installed): nothing was started, so WinGet is asked instead.
        catch (Exception ex) when (ServiceUnavailable(ex)) { return null; }
        catch (COMException ex) { return Failure(ex.HResult, ex.Message); }
        if (acquired.Answer is not null) return acquired.Answer;

        try { return await WaitAsync(manager, acquired.Items, request, progress, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (COMException ex) { return Failure(ex.HResult, ex.Message); }
    }

    /// <summary>The service cannot be reached at all: access denied, the Store install service disabled or missing, its class not registered, or no Windows runtime for it.</summary>
    internal static bool ServiceUnavailable(Exception ex) =>
        ex is UnauthorizedAccessException or NotSupportedException or PlatformNotSupportedException or TypeLoadException
        || ex is COMException com && IsUnavailableCode(unchecked((uint)com.HResult));

    /// <summary>E_ACCESSDENIED, the service disabled (0x80070422), missing (0x80070424) or not running (0x80070426), the class not registered (0x80040154), the RPC server unavailable (0x800706BA).</summary>
    internal static bool IsUnavailableCode(uint code) => code is 0x80070005 or 0x80070422 or 0x80070424 or 0x80070426 or 0x80040154 or 0x800706BA;

    private static CommandResult Failure(int code, string? message) =>
        new(code, "", string.IsNullOrWhiteSpace(message) ? $"Microsoft Store error 0x{unchecked((uint)code):X8}." : message.Trim());

    // ---- Finding the update -------------------------------------------------------------------------------------------------------------------------------------------

    private static async Task<Acquired> AcquireAsync(AppInstallManager manager, StoreAppUpdateRequest request, CancellationToken token)
    {
        var productId = ManagedPackage.IsMsixStoreProductId(request.ProductId) ? request.ProductId : null;

        // What the organization allows, asked the way WinGet asks it. A policy that cannot be read is not a block.
        if (await AskAsync(() => manager.IsStoreBlockedByPolicyAsync(StoreClient, StorePublisher), false, token).ConfigureAwait(false))
            return new([], new(unchecked((int)0x8A150051), "", "Microsoft Store is blocked by Windows policy."));
        if (productId is not null && !await AskAsync(() => manager.GetIsAppAllowedToInstallAsync(productId), true, token).ConfigureAwait(false))
            return new([], new(unchecked((int)0x8A150052), "", $"{request.Name} is blocked by Windows policy."));

        // A free product needs its (free) entitlement before the Store will install it. A paid app the person already owns has none to get, so a failure here is not one.
        var freeEntitlementAcquired = false;
        if (productId is not null)
        {
            try
            {
                var entitlement = await manager.GetFreeUserEntitlementAsync(productId, "", "").AsTask(token).ConfigureAwait(false);
                if (entitlement is null || entitlement.Status == GetEntitlementStatus.NoStoreAccount)
                    entitlement = await manager.GetFreeDeviceEntitlementAsync(productId, "", "").AsTask(token).ConfigureAwait(false);
                freeEntitlementAcquired = entitlement?.Status == GetEntitlementStatus.Succeeded;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* Best effort: the update itself says whether the entitlement was needed. */ }
        }

        IReadOnlyList<AppInstallItem> items = [];
        // Strategy 1: by the Store's product id.
        if (productId is not null)
        {
            var options = new AppUpdateOptions { AutomaticallyDownloadAndInstallUpdateIfFound = true, AllowForcedAppRestart = request.AllowForcedRestart };
            async Task<AppInstallItem?> SearchAsync()
            {
                try { return await manager.SearchForUpdatesAsync(productId, "", "", ClientId, options).AsTask(token).ConfigureAwait(false); }
                // A lookup error is not the end when the package family can still be asked about; an unreachable service is.
                catch (COMException ex) when (!ServiceUnavailable(ex) && request.PackageFamilyName is { Length: > 0 }) { return null; }
            }
            var found = await SearchAsync().ConfigureAwait(false);
            if (found is not null)
            {
                var existing = await RestartOrCancelExistingAsync(manager, found, token).ConfigureAwait(false);
                if (existing == Existing.Canceled) found = await SearchAsync().ConfigureAwait(false);
                else if (existing == Existing.Restarted) found = await SearchAsync().ConfigureAwait(false) ?? found;
            }
            if (found is not null) items = [found];
        }

        // Strategy 2: by the package family, which also reaches the product that shares a package with another (the device-manufacturer and the paid HEVC extensions).
        if (items.Count == 0 && request.PackageFamilyName is { Length: > 0 } family)
        {
            async Task<AppInstallItem?> UpdateByFamilyAsync()
            {
                try { return await manager.UpdateAppByPackageFamilyNameAsync(family).AsTask(token).ConfigureAwait(false); }
                catch (COMException ex) when (!ServiceUnavailable(ex) && productId is not null && freeEntitlementAcquired) { return null; }
            }
            var found = await UpdateByFamilyAsync().ConfigureAwait(false);
            if (found is not null)
            {
                var existing = await RestartOrCancelExistingAsync(manager, found, token).ConfigureAwait(false);
                if (existing == Existing.Canceled) found = await UpdateByFamilyAsync().ConfigureAwait(false);
                else if (existing == Existing.Restarted) found = await UpdateByFamilyAsync().ConfigureAwait(false) ?? found;
            }
            if (found is not null) items = [found];
        }

        // Strategy 3: ask the Store to install the product, which it does as an update over the installed one. Only for a product the Store entitled this PC to, and only when it says the product applies.
        if (items.Count == 0 && productId is not null && freeEntitlementAcquired)
        {
            var applicable = true;
            try { applicable = await manager.GetIsApplicableAsync(productId, "0010").AsTask(token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* Best effort. */ }
            if (!applicable) return new([], NoUpdate);
            var install = new AppInstallOptions
            {
                AllowForcedAppRestart = request.AllowForcedRestart,
                InstallInProgressToastNotificationMode = AppInstallationToastNotificationMode.NoToast,
                CompletedInstallToastNotificationMode = AppInstallationToastNotificationMode.NoToast
            };
            var started = await manager.StartProductInstallAsync(productId, "", ClientId, "", install).AsTask(token).ConfigureAwait(false);
            if (started is { Count: > 0 })
            {
                var changed = false;
                foreach (var item in started) changed |= await RestartOrCancelExistingAsync(manager, item, token).ConfigureAwait(false) != Existing.None;
                if (changed) started = await manager.StartProductInstallAsync(productId, "", ClientId, "", install).AsTask(token).ConfigureAwait(false);
                if (started is { Count: > 0 }) items = [.. started];
            }
        }

        if (items.Count == 0) return new([], NoUpdate);

        // Put the update first in the Store's queue, and keep the Store from announcing it: TidyWindow shows the progress itself.
        foreach (var item in items)
        {
            try { manager.MoveToFrontOfDownloadQueue(item.ProductId, ""); } catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Best effort. */ }
            try
            {
                item.InstallInProgressToastNotificationMode = AppInstallationToastNotificationMode.NoToast;
                item.CompletedInstallToastNotificationMode = AppInstallationToastNotificationMode.NoToast;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Best effort. */ }
        }
        return new(items);
    }

    /// <summary>One policy question. An unreachable service is passed on (nothing can be started); any other failure to ask is answered <paramref name="whenUnknown"/>.</summary>
    private static async Task<bool> AskAsync(Func<IAsyncOperation<bool>> ask, bool whenUnknown, CancellationToken token)
    {
        try { return await ask().AsTask(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException && !ServiceUnavailable(ex)) { return whenUnknown; }
    }

    /// <summary>
    /// An item already in the Store's queue that is stuck is dealt with first, as WinGet does: a failed or cancelled one is removed (and waited for, up to ten seconds), a paused or not yet started one is restarted.
    /// </summary>
    private static async Task<Existing> RestartOrCancelExistingAsync(AppInstallManager manager, AppInstallItem item, CancellationToken token)
    {
        var productId = item.ProductId;
        switch (item.GetCurrentStatus().InstallState)
        {
            case AppInstallState.Canceled or AppInstallState.Error:
                manager.Cancel(productId);
                var waited = Stopwatch.StartNew();
                while (waited.Elapsed < CancelWait && manager.AppInstallItems.Any(x => x.ProductId.Equals(productId, StringComparison.OrdinalIgnoreCase)))
                    await Task.Delay(Poll, token).ConfigureAwait(false);
                return Existing.Canceled;
            case AppInstallState.Paused or AppInstallState.PausedLowBattery or AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired or AppInstallState.ReadyToDownload:
                manager.Restart(productId);
                return Existing.Restarted;
            default:
                return Existing.None;
        }
    }

    // ---- Waiting for it ------------------------------------------------------------------------------------------------------------------------------------------------

    private static bool IsPaused(AppInstallState state) =>
        state is AppInstallState.Paused or AppInstallState.PausedLowBattery or AppInstallState.PausedWiFiRecommended or AppInstallState.PausedWiFiRequired or AppInstallState.ReadyToDownload;

    /// <summary>What a person can do about an update the Store keeps paused.</summary>
    internal static string PausedReason(string name, AppInstallState state) => state switch
    {
        AppInstallState.PausedLowBattery => $"The Microsoft Store paused the update of {name} because the battery is low. Plug in the PC and try again.",
        AppInstallState.PausedWiFiRequired => $"The Microsoft Store paused the update of {name} until the PC is on a Wi-Fi network. Connect to Wi-Fi and try again.",
        AppInstallState.PausedWiFiRecommended => $"The Microsoft Store paused the update of {name} because the connection is metered (it recommends Wi-Fi). Connect to Wi-Fi, or resume it in the Microsoft Store’s Downloads, and try again.",
        AppInstallState.ReadyToDownload => $"The Microsoft Store did not start the update of {name}: it is waiting in the Store’s download queue. Open Downloads in the Microsoft Store to see what it is waiting for.",
        _ => $"The Microsoft Store paused the update of {name} and did not resume it. Open Downloads in the Microsoft Store to resume it, then try again."
    };

    private static string Describe(AppInstallState state, int percent) => state switch
    {
        AppInstallState.Downloading => percent > 0 ? L.Format("installed.downloading_from_microsoft_store", ("percent", percent)) : L.Get("installed.downloading_from_microsoft_store_2"),
        AppInstallState.Installing or AppInstallState.RestoringData => L.Get("installed.installing_from_microsoft_store"),
        AppInstallState.AcquiringLicense => L.Get("installed.getting_the_license_from_the_microsoft"),
        AppInstallState.Completed => L.Get("installed.finished_in_the_microsoft_store"),
        _ when IsPaused(state) => L.Get("installed.waiting_for_the_microsoft_store_to_resume"),
        _ => L.Get("installed.waiting_for_the_microsoft_store")
    };

    private async Task<CommandResult> WaitAsync(AppInstallManager manager, IReadOnlyList<AppInstallItem> items, StoreAppUpdateRequest request, IProgress<CommandOutput>? progress, CancellationToken token)
    {
        // The Store's own events wake the loop at once; the poll is only the safety net for an event that never comes.
        using var wake = new SemaphoreSlim(0, 1);
        void OnChanged(AppInstallItem sender, object args)
        {
            try { wake.Release(); }
            catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { /* Already awake, or finished. */ }
        }
        var handler = new TypedEventHandler<AppInstallItem, object>(OnChanged);
        var subscribed = new List<AppInstallItem>();
        foreach (var item in items)
        {
            try { item.StatusChanged += handler; item.Completed += handler; subscribed.Add(item); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Polling alone still works. */ }
        }

        var clock = Stopwatch.StartNew();
        AppInstallState? shownState = null; var shownPercent = -1;
        TimeSpan? pausedSince = null; var pausedPercent = -1; var restarted = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var current = items.Select(x => (Item: x, Status: x.GetCurrentStatus())).ToList();

                foreach (var (item, status) in current)
                {
                    if (status.ErrorCode is { } error && error.HResult != 0)
                    {
                        CancelQuietly(manager, item);
                        return Failure(error.HResult, error.Message);
                    }
                }
                foreach (var (item, status) in current)
                {
                    if (status.InstallState == AppInstallState.Canceled) return new(unchecked((int)0x800704C7), "", "The Microsoft Store update was cancelled.");
                    if (status.InstallState == AppInstallState.Error) { CancelQuietly(manager, item); return new(unchecked((int)0x80004005), "", "The Microsoft Store update failed."); }
                }
                if (current.All(x => x.Status.InstallState == AppInstallState.Completed)) return new(0, "Updated through the Microsoft Store.", "");

                // The first item that is not finished tells the state; the percent is the whole queue's.
                var active = current.First(x => x.Status.InstallState != AppInstallState.Completed);
                var state = active.Status.InstallState;
                var percent = (int)Math.Clamp(Math.Floor(current.Average(x => x.Status.InstallState == AppInstallState.Completed ? 100 : x.Status.PercentComplete)), 0, 100);
                if (state != shownState || percent != shownPercent)
                {
                    shownState = state; shownPercent = percent;
                    try { progress?.Report(new(Describe(state, percent), CommandOutputKind.Notice)); } catch { /* A display failure must not stop the update. */ }
                }

                // A queue the Store has parked (a low battery, a metered connection, or an item that was never started) is restarted once; if it still does not move, that is said instead of waiting out the time limit.
                if (current.FirstOrDefault(x => IsPaused(x.Status.InstallState)) is { Item: { } stuck } paused)
                {
                    var pausedState = paused.Status.InstallState;
                    if (pausedSince is null || percent != pausedPercent) { pausedSince = clock.Elapsed; pausedPercent = percent; }
                    var stalled = clock.Elapsed - pausedSince.Value;
                    if (stalled > GiveUpAfter) return new(unchecked((int)0x80004005), "", PausedReason(request.Name, pausedState));
                    if (!restarted && stalled > RestartAfter)
                    {
                        restarted = true;
                        try { manager.Restart(stuck.ProductId); manager.MoveToFrontOfDownloadQueue(stuck.ProductId, ""); }
                        catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Best effort: the wait below still ends. */ }
                    }
                }
                else pausedSince = null;

                if (clock.Elapsed > limit)
                    return new(unchecked((int)0x800705B4), "", $"The Microsoft Store did not finish updating {request.Name} in {limit.TotalMinutes:0} minutes. It may still be working: check Downloads in the Microsoft Store.");

                await wake.WaitAsync(Poll, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            foreach (var item in items) CancelQuietly(manager, item);
            throw;
        }
        finally
        {
            foreach (var item in subscribed)
            {
                try { item.StatusChanged -= handler; item.Completed -= handler; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* The item is gone. */ }
            }
        }
    }

    /// <summary>Takes the item out of the Store's queue, so a failed or stopped update does not stay there for the next one to stumble on.</summary>
    private static void CancelQuietly(AppInstallManager manager, AppInstallItem item)
    {
        try { item.Cancel(); } catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Already gone. */ }
        try { manager.Cancel(item.ProductId); } catch (Exception ex) when (ex is COMException or InvalidOperationException) { /* Already gone. */ }
    }
}
