using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A grid that shows the hand cursor over its whole area. Used for the clickable header of an <see cref="ExpandableRow"/> only, so the text
/// in the drawer below keeps its normal arrow and text-selection cursors.
/// </summary>
public sealed class PointerHandGrid : Grid
{
    private InputCursor? hand;
    private bool handCursor = true;

    public PointerHandGrid() => Apply();

    /// <summary>False keeps the ordinary arrow, for a header that cannot be opened. True by default.</summary>
    public bool HandCursor
    {
        get => handCursor;
        set { if (handCursor == value) return; handCursor = value; Apply(); }
    }

    private void Apply()
    {
        // A look, never worth a crash: if the cursor cannot be made the row simply keeps the arrow.
        try { ProtectedCursor = handCursor ? hand ??= InputSystemCursor.Create(InputSystemCursorShape.Hand) : null; }
        catch (Exception) { }
    }
}
