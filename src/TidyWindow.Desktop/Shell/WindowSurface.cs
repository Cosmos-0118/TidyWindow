using System.Runtime.InteropServices;
using Windows.Graphics;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Window-frame details that WinUI does not expose: hiding a window from the screen while it is still being drawn, the dark title frame,
/// and how far the invisible resize borders reach past what the person sees.
/// </summary>
internal static class WindowSurface
{
    private const int Cloak = 13, UseImmersiveDarkMode = 20, ExtendedFrameBounds = 9;

    /// <summary>Hides the window from the screen without hiding it from Windows, so it keeps drawing while nobody can see it. Returns false if Windows refused.</summary>
    public static bool SetCloaked(IntPtr window, bool cloaked)
    {
        var value = cloaked ? 1 : 0;
        return window != IntPtr.Zero && DwmSetWindowAttribute(window, Cloak, ref value, sizeof(int)) == 0;
    }

    /// <summary>Tells Windows whether the frame (the part WinUI does not draw) should be dark, so a dark theme never flashes a white edge.</summary>
    public static void SetDarkFrame(IntPtr window, bool dark)
    {
        if (window == IntPtr.Zero) return;
        var value = dark ? 1 : 0;
        DwmSetWindowAttribute(window, UseImmersiveDarkMode, ref value, sizeof(int));
    }

    /// <summary>
    /// The window's outer rectangle that fits a visible rectangle exactly: the window carries invisible borders on three sides (left, right, bottom),
    /// and this grows <paramref name="visible"/> by them. Returns the rectangle unchanged when Windows does not report any.
    /// </summary>
    public static RectInt32 OuterFor(IntPtr window, RectInt32 visible)
    {
        if (window == IntPtr.Zero || !GetWindowRect(window, out var outer)) return visible;
        if (DwmGetWindowAttribute(window, ExtendedFrameBounds, out var seen, Marshal.SizeOf<NativeRect>()) != 0) return visible;
        int left = seen.Left - outer.Left, top = seen.Top - outer.Top, right = outer.Right - seen.Right, bottom = outer.Bottom - seen.Bottom;
        if (left < 0 || top < 0 || right < 0 || bottom < 0 || (left | top | right | bottom) == 0) return visible;
        return new RectInt32(visible.X - left, visible.Y - top, visible.Width + left + right, visible.Height + top + bottom);
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out NativeRect value, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
}
