namespace TidyWindow.Next.Core;

/// <summary>
/// A sentence a Core service wants shown, kept as a key so the app can say it in the language on screen. It travels beside the English string, never instead of it:
/// logs, helper pipes and support details keep the English. It is plain data, so it survives the trip over a helper pipe.
/// </summary>
public sealed record LocalizableText(string Key, IReadOnlyDictionary<string, string>? Args = null, long? Count = null)
{
    private const string DataKey = "TidyWindow.LocalizableText";

    public static LocalizableText Get(string key) => new(key);

    public static LocalizableText Format(string key, params (string Key, string Value)[] args) => new(key, args.ToDictionary(x => x.Key, x => x.Value));

    public static LocalizableText Plural(string baseKey, long count, params (string Key, string Value)[] args) =>
        new(baseKey, args.Length == 0 ? null : args.ToDictionary(x => x.Key, x => x.Value), count);

    public string Render()
    {
        var args = Args?.Select(x => (x.Key, (object?)x.Value)).ToArray() ?? [];
        if (Count is { } count) return L.Plural(Key, count, args);
        return args.Length > 0 ? L.Format(Key, args) : L.Get(Key);
    }

    /// <summary>Marks an exception's message as having a translation.</summary>
    public static T Attach<T>(T exception, LocalizableText text) where T : Exception
    {
        exception.Data[DataKey] = text;
        return exception;
    }

    public static LocalizableText? From(Exception exception) => exception.Data[DataKey] as LocalizableText;

    /// <summary>What to show a person for an exception. Never for a log.</summary>
    public static string Describe(Exception exception) => From(exception)?.Render() ?? exception.Message;
}

/// <summary>The keys of the few lock reasons that are fixed sentences. Other reasons are shown in English.</summary>
internal static class LockReplies
{
    public static LocalizableText? For(string? reason) => reason switch
    {
        BackgroundScan.UcpdLock => LocalizableText.Get("reply.lock.user_choice_driver"),
        DebloatScan.OneDriveFoldersLock => LocalizableText.Get("reply.lock.onedrive_folders"),
        DebloatScan.OnlyBrowserLock => LocalizableText.Get("reply.lock.only_browser"),
        _ => null
    };
}
