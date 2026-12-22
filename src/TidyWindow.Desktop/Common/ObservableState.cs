using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Linq;

namespace TidyWindow.Next.Desktop;

public abstract class ObservableState : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    // Weak, so this list keeps no page or row alive. It exists for one event: the language changing under every sentence at once.
    private static readonly ConditionalWeakTable<ObservableState, object> Instances = new();
    private static readonly object Marker = new();

    protected ObservableState() => Instances.Add(this, Marker);

    /// <summary>Has every view model and row still in use say its sentences again. Call on the interface thread.</summary>
    public static void RelocalizeAll()
    {
        foreach (var (state, _) in Instances.ToArray()) state.Relocalize();
    }

    /// <summary>Most text is worked out when it is read, so telling the bindings is enough. Override where words are kept.</summary>
    protected virtual void Relocalize() => NotifyAllChanged();

    /// <summary>Tells every binding to read again.</summary>
    protected void NotifyAllChanged() => Changed(string.Empty);
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Changed(name); return true; }
}
