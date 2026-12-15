using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>Keeps <see cref="DriftState"/> in state.json inside the given folder. A missing or damaged file reads as "nothing seen yet", and a save is never half written.</summary>
public sealed class FileDriftStateStore(string folder) : IDriftStateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly object gate = new();

    public string FilePath => Path.Combine(folder, "state.json");

    public static string DefaultFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TidyWindow.Next", "Drift");

    public DriftState? Load()
    {
        lock (gate)
        {
            try { return JsonSerializer.Deserialize<DriftState>(File.ReadAllText(FilePath), Json); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { return null; }
        }
    }

    public void Save(DriftState state)
    {
        lock (gate)
        {
            Directory.CreateDirectory(folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
            File.Move(temp, FilePath, overwrite: true);
        }
    }
}
