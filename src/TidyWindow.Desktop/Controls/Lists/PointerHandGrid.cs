using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// A grid that shows the hand cursor over its whole area. Used for the clickable header of an <see cref="ExpandableRow"/> only, so the text
/// in the drawer below keeps its normal arrow and text-selection cursors.
/// </summary>
public sealed class PointerHandGrid : Grid
{
    public PointerHandGrid()
    {
        // A look, never worth a crash: if the cursor cannot be made the row simply keeps the arrow.
        try { ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand); }
        catch (Exception) { }
    }
}
