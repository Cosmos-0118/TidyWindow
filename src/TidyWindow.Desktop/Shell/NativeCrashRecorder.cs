using System.Runtime.InteropServices;
using System.Text;

namespace TidyWindow.Next.Desktop;

/// <summary>
/// Captures unhandled native crashes (such as access violations inside WinUI or Windows libraries) that bypass managed exception handlers,
/// writing the faulting module, offset and native stack frames into the Logs folder before Windows ends the process.
/// </summary>
internal static class NativeCrashRecorder
{
    private static readonly UnhandledExceptionFilterDelegate FilterDelegate = OnUnhandledNativeException;
    private static IntPtr previousFilter;
    private static string logFolder = "";
    private static uint uiThreadId;
    private static int recorded;

    public static void Install(string folder)
    {
        logFolder = folder;
        var prev = SetUnhandledExceptionFilter(FilterDelegate);
        // Keep the first underlying filter (e.g. CoreCLR's) when re-installing after WinUI starts.
        if (previousFilter == IntPtr.Zero && prev != IntPtr.Zero && prev != Marshal.GetFunctionPointerForDelegate(FilterDelegate))
            previousFilter = prev;
    }

    public static void MarkUiThread() => uiThreadId = GetCurrentThreadId();

    private static int OnUnhandledNativeException(IntPtr exceptionPointers)
    {
        if (Interlocked.Exchange(ref recorded, 1) == 0 && exceptionPointers != IntPtr.Zero)
        {
            try { WriteReport(exceptionPointers); }
            catch { }
        }
        return 0; // EXCEPTION_CONTINUE_SEARCH
    }

    private static void WriteReport(IntPtr exceptionPointers)
    {
        var pointers = Marshal.PtrToStructure<ExceptionPointers>(exceptionPointers);
        if (pointers.ExceptionRecord == IntPtr.Zero) return;
        var record = Marshal.PtrToStructure<ExceptionRecord>(pointers.ExceptionRecord);

        var tid = GetCurrentThreadId();
        var sb = new StringBuilder(2048);
        sb.AppendLine($"Time: {DateTimeOffset.Now:O}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
        sb.AppendLine($"ProcessId: {Environment.ProcessId}");
        sb.AppendLine($"ThreadId: {tid} (UIThread: {uiThreadId}, IsUI: {tid == uiThreadId})");
        sb.AppendLine($"ExceptionCode: 0x{record.ExceptionCode:X8}");
        sb.AppendLine($"ExceptionFlags: 0x{record.ExceptionFlags:X8}");
        sb.AppendLine($"FaultAddress: {DescribeAddress(record.ExceptionAddress)}");
        if (record.NumberParameters >= 2)
            sb.AppendLine($"Access: op={record.Param0} target=0x{record.Param1:X}");

        var frames = new IntPtr[48];
        var count = RtlCaptureStackBackTrace(0, (uint)frames.Length, frames, out _);
        sb.AppendLine($"NativeStack ({count} frames):");
        for (var i = 0; i < count; i++)
            sb.AppendLine($"  [{i:D2}] {DescribeAddress(frames[i])}");

        if (logFolder.Length > 0)
        {
            Directory.CreateDirectory(logFolder);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.WriteAllText(Path.Combine(logFolder, $"native-crash-{stamp}.txt"), sb.ToString());
            TryWriteMiniDump(Path.Combine(logFolder, $"native-crash-{stamp}.dmp"), exceptionPointers, tid);
        }
    }

    private static string DescribeAddress(IntPtr address)
    {
        if (address == IntPtr.Zero) return "0x0";
        if (GetModuleHandleEx(0x00000004 /* FROM_ADDRESS */ | 0x00000002 /* UNCHANGED_REFCOUNT */, address, out var module) && module != IntPtr.Zero)
        {
            var path = new StringBuilder(260);
            var len = GetModuleFileName(module, path, path.Capacity);
            var name = len > 0 ? Path.GetFileName(path.ToString()) : "unknown";
            var offset = (ulong)address.ToInt64() - (ulong)module.ToInt64();
            return $"{name}+0x{offset:X} (0x{address.ToInt64():X})";
        }
        return $"0x{address.ToInt64():X}";
    }

    private static void TryWriteMiniDump(string path, IntPtr exceptionPointers, uint threadId)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var info = new MiniDumpExceptionInformation { ThreadId = threadId, ExceptionPointers = exceptionPointers, ClientPointers = false };
            MiniDumpWriteDump(GetCurrentProcess(), (uint)Environment.ProcessId, fs.SafeFileHandle.DangerousGetHandle(), 0 /* MiniDumpNormal */, ref info, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
    }

    private delegate int UnhandledExceptionFilterDelegate(IntPtr exceptionPointers);

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionPointers { public IntPtr ExceptionRecord, ContextRecord; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExceptionRecord
    {
        public uint ExceptionCode, ExceptionFlags;
        public IntPtr NextRecord, ExceptionAddress;
        public uint NumberParameters;
        public ulong Param0, Param1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MiniDumpExceptionInformation
    {
        public uint ThreadId;
        public IntPtr ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)] public bool ClientPointers;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr SetUnhandledExceptionFilter(UnhandledExceptionFilterDelegate filter);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileName(IntPtr module, StringBuilder buffer, int size);
    [DllImport("kernel32.dll")]
    private static extern ushort RtlCaptureStackBackTrace(uint framesToSkip, uint framesToCapture, [Out] IntPtr[] backTrace, out uint backTraceHash);
    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(IntPtr process, uint processId, IntPtr file, uint dumpType, ref MiniDumpExceptionInformation exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
