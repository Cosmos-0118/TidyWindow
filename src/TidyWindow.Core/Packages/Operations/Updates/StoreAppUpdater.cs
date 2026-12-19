namespace TidyWindow.Next.Core;

/// <summary>A Microsoft Store (MSIX) app to update through Windows' own Store install service.</summary>
/// <param name="Name">What the person knows the app as, used in messages.</param>
/// <param name="ProductId">The Store's 12-character product id (<c>9N4WGH0Z6VHQ</c>), or null when only the package family is known.</param>
/// <param name="PackageFamilyName">The package family (<c>Microsoft.HEVCVideoExtension_8wekyb3d8bbwe</c>), which stays the same across versions and tells apart the Store products that share one package.</param>
/// <param name="AllowForcedRestart">Lets Windows close the running app to apply the update. Off by default: a running app blocks the update instead (0x80073D02) and the caller decides.</param>
public sealed record StoreAppUpdateRequest(string Name, string? ProductId, string? PackageFamilyName, bool AllowForcedRestart = false);

/// <summary>
/// Updates a Store app through Windows' own Store install service (<c>AppInstallManager</c>), the way the Microsoft Store does, without WinGet. WinGet's <c>msstore</c> source cannot see
/// unlisted, hidden, device-manufacturer or system-component products (0x8A150014) that the Store itself still offers. The desktop app implements it with the Windows runtime;
/// <c>TidyWindow.Core</c> only knows the shape, so it stays free of Windows-runtime references and tests can supply an answer.
/// </summary>
public interface IStoreAppUpdater
{
    /// <summary>
    /// Updates the app and waits for the Store to finish. Returns null ONLY when the Store install service could not be used and started nothing (not available, a class that is missing,
    /// access denied, the service switched off): the caller then uses WinGet. Any other result is the service's own answer: 0 updated, 0x8A15002B the Store offers no update to this PC,
    /// 0x80073D02 the app is in use, 0x8A150051 or 0x8A150052 blocked by policy, a WinINet or WinHTTP code a network problem.
    /// </summary>
    Task<CommandResult?> UpdateAsync(StoreAppUpdateRequest request, IProgress<CommandOutput>? progress = null, CancellationToken token = default);
}
