using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>The shell's COM interfaces and Win32 calls that the icon search needs: the Apps folder, shortcuts, package paths and the shell's own pictures of files.</summary>
[SupportedOSPlatform("windows")]
internal static class ShellInterop
{
    internal static readonly Guid AppsFolder = new("1e87508d-89c2-42f0-8a7e-645a0f50ca58");
    internal static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    internal static readonly Guid IidShellItem2 = new("7e9fb0d3-919f-4307-ab2e-9b1860310c93");
    internal static readonly Guid EnumItemsHandler = new("94f60519-2850-4924-aa5a-d15e84868039");
    internal static readonly Guid EnumItemsId = new("70629033-e363-4a28-a567-0db78006e6d7");
    private static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    internal static readonly PropertyKey AppUserModelId = new(AppUserModel, 5);
    internal static readonly PropertyKey PackageFamilyName = new(AppUserModel, 17);
    internal static readonly PropertyKey LinkTargetParsingPath = new(new("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25"), 2);
    internal const uint NormalDisplay = 0, ParentRelativeParsing = 0x80028001;
    internal const uint SiigbfResizeToFit = 0, SiigbfIconOnly = 4;
    internal const uint SlgpRawPath = 4;
    internal const ushort VtLpwstr = 31;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PropertyKey
    {
        public Guid Format;
        public uint Id;
        public PropertyKey(Guid format, uint id) { Format = format; Id = id; }
    }

    /// <summary>A PROPVARIANT: 16 bytes of header and value on a 32-bit process and 24 on a 64-bit one, which two pointers after the four shorts give.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant { public ushort Type; public ushort Reserved1, Reserved2, Reserved3; public IntPtr Value; public IntPtr Extra; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeSize { public int Width; public int Height; }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
        void GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    // A COM interface in .NET does not carry its base interface's methods, so IShellItem's five are repeated here, and every member before GetString is here to keep the vtable in order.
    [ComImport, Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem2
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid interfaceId, out IntPtr result);
        void GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem parent);
        void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
        void GetPropertyStore(int flags, ref Guid interfaceId, out IntPtr store);
        void GetPropertyStoreWithCreateObject(int flags, IntPtr creator, ref Guid interfaceId, out IntPtr store);
        void GetPropertyStoreForKeys(IntPtr keys, uint count, int flags, ref Guid interfaceId, out IntPtr store);
        void GetPropertyDescriptionList(ref PropertyKey key, ref Guid interfaceId, out IntPtr list);
        void Update(IntPtr context);
        void GetProperty(ref PropertyKey key, IntPtr value);
        void GetCLSID(ref PropertyKey key, out Guid id);
        void GetFileTime(ref PropertyKey key, out long time);
        void GetInt32(ref PropertyKey key, out int value);
        [PreserveSig] int GetString(ref PropertyKey key, out IntPtr value);
    }

    [ComImport, Guid("70629033-e363-4a28-a567-0db78006e6d7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEnumShellItems
    {
        // The enumerator hands back plain IShellItem pointers; declaring them as anything wider would call past the end of that interface.
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out IShellItem item, out uint fetched);
        void Skip(uint count);
        void Reset();
        void Clone([MarshalAs(UnmanagedType.Interface)] out IEnumShellItems copy);
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(NativeSize size, uint flags, out IntPtr bitmap);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLink { }

    // Only GetPath, GetArguments and GetIconLocation are called; the methods between them are listed so those land in the right place of the interface.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellLinkW
    {
        [PreserveSig] int GetPath(IntPtr file, int size, IntPtr data, uint flags);
        [PreserveSig] int GetIDList(out IntPtr list);
        [PreserveSig] int SetIDList(IntPtr list);
        [PreserveSig] int GetDescription(IntPtr text, int size);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int GetWorkingDirectory(IntPtr folder, int size);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        [PreserveSig] int GetArguments(IntPtr arguments, int size);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        [PreserveSig] int GetHotkey(out short hotkey);
        [PreserveSig] int SetHotkey(short hotkey);
        [PreserveSig] int GetShowCmd(out int command);
        [PreserveSig] int SetShowCmd(int command);
        [PreserveSig] int GetIconLocation(IntPtr path, int size, out int index);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPersistFile
    {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    internal static extern int SHGetKnownFolderItem(ref Guid folder, uint flags, IntPtr token, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem2 item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int SHLoadIndirectString(string source, [Out] char[] buffer, int size, IntPtr reserved);

    [DllImport("ole32.dll")]
    internal static extern int PropVariantClear(ref PropVariant value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int GetPackagesByPackageFamily(string familyName, ref uint count, IntPtr[]? fullNames, ref uint bufferLength, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int GetPackagePathByFullName(string fullName, ref uint length, StringBuilder? path);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern uint MsiGetShortcutTargetW(string shortcut, StringBuilder product, StringBuilder feature, StringBuilder component);

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int MsiGetComponentPathW(string product, string component, StringBuilder path, ref uint length);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr input, uint inputSize, byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
}
