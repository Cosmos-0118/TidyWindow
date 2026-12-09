namespace TidyWindow.Next.Desktop;

/// <summary>
/// Crisp Lucide-style vector line icons on a 24-unit grid with 2-unit round strokes for the Fixes page and popup.
/// Drawn as vector paths instead of small font glyphs so strokes stay razor-sharp and pixel-snapped at any DPI.
/// </summary>
public static class FixIconPaths
{
    public static IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Warning"] = "M21.73,18 L13.73,4 A2,2 0 0 0 10.27,4 L2.27,18 A2,2 0 0 0 4,21 H20 A2,2 0 0 0 21.73,18 Z M12,9 V13 M12,17 H12.01",
        ["Restart"] = "M21,12 A9,9 0 1 1 18.36,5.64 L21,8 M21,3 V8 H16",
        ["Shield"] = "M20,13 C20,18 16.5,20.5 12.34,21.95 A1,1 0 0 1 11.67,21.94 C7.5,20.5 4,18 4,13 V6 A1,1 0 0 1 5,5 C7,5 9.5,3.8 11.24,2.28 A1.17,1.17 0 0 1 12.76,2.28 C14.51,3.81 17,5 19,5 A1,1 0 0 1 20,6 Z",
        ["Sliders"] = "M21,4 H14 M10,4 H3 M21,12 H12 M8,12 H3 M21,20 H16 M12,20 H3 M14,2 V6 M8,10 V14 M16,18 V22",
        ["Terminal"] = "M4,17 L10,11 L4,5 M12,19 H20",
        ["Info"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,16 V12 M12,8 H12.01",
        ["Output"] = "M22,12 H18 L15,21 L9,3 L6,12 H2",
        ["Cleanup"] = "M9,14 L4,9 L9,4 M20,20 V13 A4,4 0 0 0 16,9 H4",
        ["Lock"] = "M5,11 H19 A2,2 0 0 1 21,13 V20 A2,2 0 0 1 19,22 H5 A2,2 0 0 1 3,20 V13 A2,2 0 0 1 5,11 Z M7,11 V7 A5,5 0 0 1 17,7 V11",
        ["Play"] = "M6,4 L20,12 L6,20 Z",
        ["Cards"] = "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M14,14 H21 V21 H14 Z M3,14 H10 V21 H3 Z",
        ["List"] = "M8,6 H21 M8,12 H21 M8,18 H21 M3,6 H3.01 M3,12 H3.01 M3,18 H3.01",
        ["Close"] = "M18,6 L6,18 M6,6 L18,18",
        ["Copy"] = "M10,8 H20 A2,2 0 0 1 22,10 V20 A2,2 0 0 1 20,22 H10 A2,2 0 0 1 8,20 V10 A2,2 0 0 1 10,8 Z M4,16 C2.9,16 2,15.1 2,14 V4 C2,2.9 2.9,2 4,2 H14 C15.1,2 16,2.9 16,4",
        ["CircleMinus"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M8,12 H16",
        ["ChevronDown"] = "M6,9 L12,15 L18,9",
        ["ChevronUp"] = "M18,15 L12,9 L6,15",
        ["Check"] = "M20,6 L9,17 L4,12",
        ["Partly"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,2 V22 M12,2 A10,10 0 0 1 12,22 Z",
        ["Sun"] = "M16,12 A4,4 0 1 1 8,12 A4,4 0 1 1 16,12 Z M12,2 V4 M12,20 V22 M4.93,4.93 L6.34,6.34 M17.66,17.66 L19.07,19.07 M2,12 H4 M20,12 H22 M6.34,17.66 L4.93,19.07 M19.07,4.93 L17.66,6.34",
        ["Bulb"] = "M15,14 C15.2,13 15.7,12.3 16.5,11.5 C17.5,10.6 18,9.3 18,8 A6,6 0 0 0 6,8 C6,9 6.2,10.2 7.5,11.5 C8.2,12.2 8.8,13 9,14 M9,18 H15 M10,22 H14",
        ["FileMissing"] = "M15,2 H6 A2,2 0 0 0 4,4 V20 A2,2 0 0 0 6,22 H18 A2,2 0 0 0 20,20 V7 Z M14,2 V6 A2,2 0 0 0 16,8 H20 M9.5,12.5 L14.5,17.5 M14.5,12.5 L9.5,17.5",
        ["Eye"] = "M2.06,12.35 A1,1 0 0 1 2.06,11.65 A10.75,10.75 0 0 1 21.94,11.65 A1,1 0 0 1 21.94,12.35 A10.75,10.75 0 0 1 2.06,12.35 Z M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12 Z",
        ["Clock"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,6 V12 L16,14",
        ["ShieldCheck"] = "M20,13 C20,18 16.5,20.5 12.34,21.95 A1,1 0 0 1 11.67,21.94 C7.5,20.5 4,18 4,13 V6 A1,1 0 0 1 5,5 C7,5 9.5,3.8 11.24,2.28 A1.17,1.17 0 0 1 12.76,2.28 C14.51,3.81 17,5 19,5 A1,1 0 0 1 20,6 Z M9,12 L11,14 L15,10",
        ["AlertCircle"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,8 V12 M12,16 H12.01"
    };
}
