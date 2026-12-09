using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TidyWindow.Next.Core;

/// <summary>
/// Asks Windows Update whether a Store product has anything to install on this PC. The Store's public catalog lists every package a product ever shipped, with no device
/// or driver filtering (a hardware companion app such as Realtek Audio Control lists a 2.x line that only some PCs are offered), so a newer catalog version is not proof the
/// Store would deliver it. The Store's own update service (<c>Windows Store (Prod)</c>) is searched by the product's Windows Update category id, for the current user, which needs no administrator rights.
/// </summary>
public static class WuaStoreApplicability
{
    private const string StoreServiceId = "855e8a7c-ecb4-4ca3-b045-1dfa50104289";
    private const int OthersServer = 3, CurrentUser = 2, Succeeded = 2;

    /// <summary>True when Windows Update has an update to install for the category, false when it is sure there is none, null when it could not say (offline, disabled, not Windows, too slow).</summary>
    public static Task<bool?> CheckAsync(string wuCategoryId, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParse(wuCategoryId, out var category)) return Task.FromResult<bool?>(null);
        var source = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A search cannot be cancelled once it has begun: the thread is left to end on its own and the caller stops waiting.
        new Thread(() => { try { source.SetResult(OperatingSystem.IsWindows() ? Search(category) : null); } catch (Exception) { source.SetResult(null); } }) { IsBackground = true, Name = "Windows Update Store search" }.Start();
        return source.Task.WaitAsync(token);
    }

    [SupportedOSPlatform("windows")]
    private static bool? Search(Guid category)
    {
        object? session = null, searcher = null, found = null;
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (type is null) return null;
            session = Activator.CreateInstance(type);
            dynamic made = session!;
            searcher = made.CreateUpdateSearcher();
            dynamic search = searcher!;
            search.ServerSelection = OthersServer;
            search.ServiceID = StoreServiceId;
            search.Online = true;
            // Store apps are installed per user: the default scope (the machine) finds none of them.
            search.SearchScope = CurrentUser;
            // One category per search: Windows Update rejects OR (0x80240032).
            found = search.Search($"IsInstalled=0 AND AppCategoryIDs contains '{category:D}'");
            dynamic result = found!;
            if ((int)result.ResultCode != Succeeded) return null;
            return (int)result.Updates.Count > 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
        finally { Release(found); Release(searcher); Release(session); }
    }

    [SupportedOSPlatform("windows")]
    private static void Release(object? com) { if (com is not null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com); }
}
