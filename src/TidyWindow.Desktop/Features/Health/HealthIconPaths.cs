namespace TidyWindow.Next.Desktop;

/// <summary>The Health page's line icons as path data on a 24-unit grid, drawn with 2-unit round strokes. Plain strings, so tests can check them
/// without a window; <see cref="HealthIcon"/> turns them into geometry.</summary>
public static class HealthIconPaths
{
    /// <summary>Path data by name. Section names match <c>HealthSectionId</c>.</summary>
    public static IReadOnlyDictionary<string, string> All { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Laptop"] = "M5,4 H19 A2,2 0 0 1 21,6 V14 A2,2 0 0 1 19,16 H5 A2,2 0 0 1 3,14 V6 A2,2 0 0 1 5,4 Z M2,20 H22",
        ["Desktop"] = "M4,3 H20 A2,2 0 0 1 22,5 V15 A2,2 0 0 1 20,17 H4 A2,2 0 0 1 2,15 V5 A2,2 0 0 1 4,3 Z M8,21 H16 M12,17 V21",
        ["System"] = "M20,13 C20,18 16.5,20.5 12.34,21.95 A1,1 0 0 1 11.67,21.94 C7.5,20.5 4,18 4,13 V6 A1,1 0 0 1 5,5 C7,5 9.5,3.8 11.24,2.28 A1.17,1.17 0 0 1 12.76,2.28 C14.51,3.81 17,5 19,5 A1,1 0 0 1 20,6 Z M9,12 L11,14 L15,10",
        ["Processor"] = "M6,4 H18 A2,2 0 0 1 20,6 V18 A2,2 0 0 1 18,20 H6 A2,2 0 0 1 4,18 V6 A2,2 0 0 1 6,4 Z M10,9 H14 A1,1 0 0 1 15,10 V14 A1,1 0 0 1 14,15 H10 A1,1 0 0 1 9,14 V10 A1,1 0 0 1 10,9 Z M9,2 V4 M15,2 V4 M9,20 V22 M15,20 V22 M2,9 H4 M2,15 H4 M20,9 H22 M20,15 H22",
        ["Memory"] = "M4,5 H20 A2,2 0 0 1 22,7 V8.1 A2,2 0 0 0 22,11.94 V17 A2,2 0 0 1 20,19 H4 A2,2 0 0 1 2,17 V11.9 A2,2 0 0 0 2,8.06 V7 A2,2 0 0 1 4,5 Z M2,15 H22 M6,19 V16 M10,19 V16 M14,19 V16 M18,19 V16 M8,11 V9 M12,11 V9 M16,11 V9",
        ["Graphics"] = "M2,21 V3 M2,5 H20 A2,2 0 0 1 22,7 V15 A2,2 0 0 1 20,17 H2 M7,17 V20 A1,1 0 0 0 8,21 H13 A1,1 0 0 0 14,20 V17 M10,11 A2,2 0 1 1 6,11 A2,2 0 1 1 10,11 Z M18,11 A2,2 0 1 1 14,11 A2,2 0 1 1 18,11 Z",
        ["Storage"] = "M22,12 H2 M5.45,5.11 L2,12 V18 A2,2 0 0 0 4,20 H20 A2,2 0 0 0 22,18 V12 L18.55,5.11 A2,2 0 0 0 16.76,4 H7.24 A2,2 0 0 0 5.45,5.11 Z M6,16 H6.01 M10,16 H10.01",
        ["Battery"] = "M4,6 H16 A2,2 0 0 1 18,8 V16 A2,2 0 0 1 16,18 H4 A2,2 0 0 1 2,16 V8 A2,2 0 0 1 4,6 Z M22,11 V13 M6,10 V14 M10,10 V14",
        ["Network"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,2 A14.5,14.5 0 0 0 12,22 A14.5,14.5 0 0 0 12,2 M2,12 H22",
        ["Refresh"] = "M21,12 A9,9 0 1 1 12,3 C14.52,3 16.93,4 18.74,5.74 L21,8 M21,3 V8 H16",
        ["Copy"] = "M10,8 H20 A2,2 0 0 1 22,10 V20 A2,2 0 0 1 20,22 H10 A2,2 0 0 1 8,20 V10 A2,2 0 0 1 10,8 Z M4,16 C2.9,16 2,15.1 2,14 V4 C2,2.9 2.9,2 4,2 H14 C15.1,2 16,2.9 16,4",
        ["Check"] = "M20,6 L9,17 L4,12",
        ["ChevronRight"] = "M9,18 L15,12 L9,6",
        ["ArrowLeft"] = "M19,12 H5 M12,19 L5,12 L12,5",
        ["CircleCheck"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M9,12 L11,14 L15,10",
        ["Info"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,16 V12 M12,8 H12.01",
        ["Warning"] = "M21.73,18 L13.73,4 A2,2 0 0 0 10.27,4 L2.27,18 A2,2 0 0 0 4,21 H20 A2,2 0 0 0 21.73,18 Z M12,9 V13 M12,17 H12.01",
        ["Clock"] = "M22,12 A10,10 0 1 1 2,12 A10,10 0 1 1 22,12 Z M12,6 V12 L16,14",
        ["Pulse"] = "M22,12 H18 L15,21 L9,3 L6,12 H2"
    };
}
