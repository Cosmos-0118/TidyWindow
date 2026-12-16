namespace TidyWindow.Next.Desktop;

/// <summary>What an empty or waiting page is about. Each one is drawn as a single line icon by <see cref="EmptyStateIcon"/>.</summary>
public enum EmptyScene
{
    Sweep, Clear, Restart, Shelf, Undo, Crate, Scout, Search, Trouble,
    Queue, Clean, Startup, Parcel, Updates, Wrench, Debloat, Sliders, Sleep, Shield, Page, Storage, Layers, Copy,
}

/// <summary>The icon's colour. The tile behind it stays neutral, so colour only shows up when it means something (all good, or needs attention).</summary>
public enum EmptyTone { Neutral, Good, Warn }

/// <summary>
/// The one-shot effect that plays after the icon appears, after SF Symbols' discrete effects. Nothing loops:
/// a bounce for a good result, one turn for a circular arrow, a short wiggle for "nothing matched" or a problem.
/// </summary>
public enum EmptyMotion { None, Bounce, Turn, Wiggle }

/// <summary>
/// Lucide line icons (24-unit grid, round strokes) for empty and waiting pages, with each scene's tone and effect.
/// Kept free of XAML so the table can be tested.
/// </summary>
public static class EmptySceneArt
{
    private const string Circle = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z";

    private static readonly Dictionary<EmptyScene, (string Path, EmptyTone Tone, EmptyMotion Motion)> All = new()
    {
        // scan-search
        [EmptyScene.Sweep] = ("M3,7 V5 A2,2 0 0 1 5,3 H7 M17,3 H19 A2,2 0 0 1 21,5 V7 M21,17 V19 A2,2 0 0 1 19,21 H17 M7,21 H5 A2,2 0 0 1 3,19 V17 M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12 Z M16,16 L14.1,14.1", EmptyTone.Neutral, EmptyMotion.None),
        // circle-check
        [EmptyScene.Clear] = (Circle + " M9,12 L11,14 L15,10", EmptyTone.Good, EmptyMotion.Bounce),
        // rotate-cw
        [EmptyScene.Restart] = ("M21,12 A9,9 0 1 1 18.36,5.64 L21,8 M21,3 V8 H16", EmptyTone.Warn, EmptyMotion.Turn),
        // layout-grid
        [EmptyScene.Shelf] = ("M4,3 H9 A1,1 0 0 1 10,4 V9 A1,1 0 0 1 9,10 H4 A1,1 0 0 1 3,9 V4 A1,1 0 0 1 4,3 Z M15,3 H20 A1,1 0 0 1 21,4 V9 A1,1 0 0 1 20,10 H15 A1,1 0 0 1 14,9 V4 A1,1 0 0 1 15,3 Z M15,14 H20 A1,1 0 0 1 21,15 V20 A1,1 0 0 1 20,21 H15 A1,1 0 0 1 14,20 V15 A1,1 0 0 1 15,14 Z M4,14 H9 A1,1 0 0 1 10,15 V20 A1,1 0 0 1 9,21 H4 A1,1 0 0 1 3,20 V15 A1,1 0 0 1 4,14 Z", EmptyTone.Neutral, EmptyMotion.None),
        // undo-2
        [EmptyScene.Undo] = ("M9,14 L4,9 L9,4 M4,9 H14.5 A5.5,5.5 0 0 1 14.5,20 H11", EmptyTone.Neutral, EmptyMotion.None),
        // archive
        [EmptyScene.Crate] = ("M3,3 H21 A1,1 0 0 1 22,4 V7 A1,1 0 0 1 21,8 H3 A1,1 0 0 1 2,7 V4 A1,1 0 0 1 3,3 Z M4,8 V19 A2,2 0 0 0 6,21 H18 A2,2 0 0 0 20,19 V8 M10,12 H14", EmptyTone.Neutral, EmptyMotion.None),
        // compass
        [EmptyScene.Scout] = (Circle + " M16.24,7.76 L14.12,14.12 L7.76,16.24 L9.88,9.88 Z", EmptyTone.Neutral, EmptyMotion.None),
        // search
        [EmptyScene.Search] = ("M19,11 A8,8 0 1 1 3,11 A8,8 0 1 1 19,11 Z M21,21 L16.7,16.7", EmptyTone.Neutral, EmptyMotion.Wiggle),
        // triangle-alert
        [EmptyScene.Trouble] = ("M21.73,18 L13.73,4 A2,2 0 0 0 10.27,4 L2.27,18 A2,2 0 0 0 4,21 H20 A2,2 0 0 0 21.73,18 Z M12,9 V13 M12,17 H12.01", EmptyTone.Warn, EmptyMotion.Wiggle),
        // inbox
        [EmptyScene.Queue] = ("M22,12 H16 L14,15 H10 L8,12 H2 M5.45,5.11 L2,12 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V12 L18.55,5.11 A2,2 0 0 0 16.76,4 H7.24 A2,2 0 0 0 5.45,5.11 Z", EmptyTone.Neutral, EmptyMotion.None),
        // sparkle, with a small plus
        [EmptyScene.Clean] = ("M11,4 Q11.8,11.2 19,12 Q11.8,12.8 11,20 Q10.2,12.8 3,12 Q10.2,11.2 11,4 Z M19,2 V6 M17,4 H21", EmptyTone.Good, EmptyMotion.Bounce),
        // power
        [EmptyScene.Startup] = ("M12,2 V12 M18.4,6.6 A9,9 0 1 1 5.6,6.6", EmptyTone.Neutral, EmptyMotion.None),
        // package
        [EmptyScene.Parcel] = ("M11,21.73 A2,2 0 0 0 13,21.73 L20,17.73 A2,2 0 0 0 21,16 V8 A2,2 0 0 0 20,6.27 L13,2.27 A2,2 0 0 0 11,2.27 L4,6.27 A2,2 0 0 0 3,8 V16 A2,2 0 0 0 4,17.73 Z M12,22 V12 M3.29,7 L12,12 L20.71,7 M7.5,4.27 L16.5,9.42", EmptyTone.Neutral, EmptyMotion.None),
        // refresh-cw
        [EmptyScene.Updates] = ("M3,12 A9,9 0 0 1 18,5.3 L21,8 M21,3 V8 H16 M21,12 A9,9 0 0 1 6,18.7 L3,16 M8,16 H3 V21", EmptyTone.Neutral, EmptyMotion.Turn),
        // wrench
        [EmptyScene.Wrench] = ("M14.7,6.3 A1,1 0 0 0 14.7,7.7 L16.3,9.3 A1,1 0 0 0 17.7,9.3 L21.47,5.53 A6,6 0 0 1 13.53,13.47 L6.62,20.38 A2.12,2.12 0 0 1 3.62,17.38 L10.53,10.47 A6,6 0 0 1 18.47,2.53 Z", EmptyTone.Neutral, EmptyMotion.None),
        // trash-2
        [EmptyScene.Debloat] = ("M3,6 H21 M19,6 V20 A2,2 0 0 1 17,22 H7 A2,2 0 0 1 5,20 V6 M8,6 V4 A2,2 0 0 1 10,2 H14 A2,2 0 0 1 16,4 V6 M10,11 V17 M14,11 V17", EmptyTone.Neutral, EmptyMotion.None),
        // sliders-horizontal
        [EmptyScene.Sliders] = ("M21,4 H14 M10,4 H3 M21,12 H12 M8,12 H3 M21,20 H16 M12,20 H3 M14,2 V6 M8,10 V14 M16,18 V22", EmptyTone.Neutral, EmptyMotion.None),
        // moon
        [EmptyScene.Sleep] = ("M12,3 A6,6 0 0 0 21,12 A9,9 0 1 1 12,3 Z", EmptyTone.Neutral, EmptyMotion.None),
        // shield-check
        [EmptyScene.Shield] = ("M20,13 C20,18 16.5,20.5 12.34,21.95 A1,1 0 0 1 11.67,21.94 C7.5,20.5 4,18 4,13 V6 A1,1 0 0 1 5,5 C7,5 9.5,3.8 11.24,2.28 A1.17,1.17 0 0 1 12.76,2.28 C14.51,3.81 17,5 19,5 A1,1 0 0 1 20,6 Z M9,12 L11,14 L15,10", EmptyTone.Good, EmptyMotion.None),
        // file-text
        [EmptyScene.Page] = ("M15,2 H6 A2,2 0 0 0 4,4 V20 A2,2 0 0 0 6,22 H18 A2,2 0 0 0 20,20 V7 Z M14,2 V6 A2,2 0 0 0 16,8 H20 M16,13 H8 M16,17 H8 M10,9 H8", EmptyTone.Neutral, EmptyMotion.None),
        // hard-drive
        [EmptyScene.Storage] = ("M22,12 H2 M5.45,5.11 L2,12 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V12 L18.55,5.11 A2,2 0 0 0 16.76,4 H7.24 A2,2 0 0 0 5.45,5.11 Z M6,16 H6.01 M10,16 H10.01", EmptyTone.Neutral, EmptyMotion.None),
        // layers
        [EmptyScene.Layers] = ("M12,2 L22,7 L12,12 L2,7 Z M2,12 L12,17 L22,12 M2,17 L12,22 L22,17", EmptyTone.Neutral, EmptyMotion.None),
        // copy
        [EmptyScene.Copy] = ("M10,8 H20 A2,2 0 0 1 22,10 V20 A2,2 0 0 1 20,22 H10 A2,2 0 0 1 8,20 V10 A2,2 0 0 1 10,8 Z M4,16 C2.9,16 2,15.1 2,14 V4 C2,2.9 2.9,2 4,2 H14 C15.1,2 16,2.9 16,4", EmptyTone.Neutral, EmptyMotion.None),
    };

    public static string PathOf(EmptyScene scene) => All[scene].Path;
    public static EmptyTone ToneOf(EmptyScene scene) => All[scene].Tone;
    public static EmptyMotion MotionOf(EmptyScene scene) => All[scene].Motion;
}
