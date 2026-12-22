using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

public enum SecureBootState { Unavailable, Disabled, Enabled }

/// <summary>The TPM (the chip that holds keys for BitLocker and Windows Hello) as Windows reports it.</summary>
public enum TpmState { Unavailable, NotFound, Version12, Version20 }

/// <summary>Whether Windows says its licence is in order. Unavailable when it could not be asked.</summary>
public enum ActivationState { Unavailable, Activated, NotActivated, Tampered, Offline }

/// <summary>Windows, the PC itself and the security features Windows 11 asks for.</summary>
public sealed record SystemSummary(
    string ProductName, string Edition, string DisplayVersion, int Build, int Revision, string Architecture, string ComputerName, TimeSpan Uptime,
    string Manufacturer, string Model, string Family, string BoardManufacturer, string BoardProduct, string Chassis,
    string BiosVendor, string BiosVersion, string BiosDate,
    string BootMode, SecureBootState SecureBoot, TpmState Tpm)
{
    /// <summary>The PC's serial number or service tag from the firmware. "" when the maker left it blank.</summary>
    public string SerialNumber { get; init; } = "";

    public ActivationState Activation { get; init; } = ActivationState.Unavailable;

    /// <summary>When Windows was installed, as "4 Mar 2025". "" when not reported.</summary>
    public string InstalledOn { get; init; } = "";

    /// <summary>Windows says it needs a restart to finish an update.</summary>
    public bool RestartPending { get; init; }

    /// <summary>Whether Fast Startup is on. Null when Windows does not say.</summary>
    public bool? FastStartup { get; init; }

    /// <summary>The active power plan's name: "Balanced". "" when not reported.</summary>
    public string PowerPlan { get; init; } = "";

    /// <summary>Whether Memory integrity (core isolation) is on. Null when Windows does not say.</summary>
    public bool? MemoryIntegrity { get; init; }

    /// <summary>Windows is running in test-signing mode, which lets unsigned drivers load.</summary>
    public bool TestSigning { get; init; }

    /// <summary>"Activated", "Not activated", "Tampered" or "Offline (could not verify)". "" when Windows could not be asked.</summary>
    public string ActivationText => Activation switch
    {
        ActivationState.Activated => L.Get("health.activation.activated"),
        ActivationState.NotActivated => L.Get("health.activation.not_activated"),
        ActivationState.Tampered => L.Get("health.activation.tampered"),
        ActivationState.Offline => L.Get("health.activation.offline"),
        _ => ""
    };

    /// <summary>The name of this PC's make and model, falling back to the motherboard, then to its computer name.</summary>
    public string DeviceName
    {
        get
        {
            var model = ModelName(Manufacturer, Model);
            if (model.Length > 0) return model;
            var board = ModelName(BoardManufacturer, BoardProduct);
            return board.Length > 0 ? board : ComputerName;
        }
    }

    /// <summary>"Windows 11 Pro · 24H2 (Build 26100.1234) · 64-bit"</summary>
    public string OsLine => HealthFormat.Join(ProductName, DisplayVersion, Build > 0 ? $"Build {Build}" + (Revision > 0 ? $".{Revision}" : "") : "", Architecture);

    public string UptimeText => L.Format("health.up", ("uptime", HealthFormat.Uptime(Uptime)));

    public string SecureBootText => SecureBoot switch { SecureBootState.Enabled => L.Get("health.secure_boot.on"), SecureBootState.Disabled => L.Get("health.secure_boot.off"), _ => BootMode == "Legacy BIOS" ? L.Get("health.secure_boot.legacy_bios") : L.Get("health.not_reported") };

    public string TpmText => Tpm switch { TpmState.Version20 => "TPM 2.0", TpmState.Version12 => "TPM 1.2", TpmState.NotFound => L.Get("health.tpm.not_detected"), _ => L.Get("health.not_reported") };

    /// <summary>Everything Windows 11 asks for is on: UEFI, Secure Boot and a 2.0 TPM.</summary>
    public bool IsSecure => BootMode == "UEFI" && SecureBoot == SecureBootState.Enabled && Tpm == TpmState.Version20;

    /// <summary>Something is known to be off. A feature that is merely not reported is not a problem.</summary>
    public bool NeedsAttention => BootMode == "Legacy BIOS" || SecureBoot == SecureBootState.Disabled || Tpm == TpmState.NotFound;

    /// <summary>"Dell Inc." and "Dell XPS 15" make "Dell XPS 15", not "Dell Inc. Dell XPS 15"; a model that already starts with the maker is left as it is.</summary>
    internal static string ModelName(string maker, string model)
    {
        if (model.Length == 0) return "";
        if (maker.Length == 0) return model;
        var brand = maker.Split(' ', ',')[0];
        return model.StartsWith(brand, StringComparison.OrdinalIgnoreCase) ? model : $"{TrimCompany(maker)} {model}";
    }

    private static string TrimCompany(string maker)
    {
        foreach (var suffix in new[] { " Inc.", " Inc", " Corporation", " Corp.", " Corp", " Co., Ltd.", " Co.,Ltd.", " Ltd.", " Ltd", " Computer", " Technology" })
            if (maker.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && maker.Length > suffix.Length) return maker[..^suffix.Length];
        return maker;
    }
}

/// <summary>Reads <see cref="SystemSummary"/> from the registry, the firmware tables and the TPM service. Nothing here writes, and none of it needs administrator permission.</summary>
[SupportedOSPlatform("windows")]
public static class SystemSummaryReader
{
    private const int TbsSuccess = 0;
    private const uint TbsTpmNotFound = 0x8028400F;

    [StructLayout(LayoutKind.Sequential)]
    private struct TpmDeviceInfo { public uint StructVersion, TpmVersion, TpmInterfaceType, TpmImpRevision; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out int type);

    [DllImport("tbs.dll")]
    private static extern uint Tbsi_GetDeviceInfo(uint size, out TpmDeviceInfo info);

    [DllImport("slwga.dll")]
    private static extern int SLIsGenuineLocal(ref Guid appId, ref int state, IntPtr options);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr rootKey, out IntPtr schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr rootKey, IntPtr schemeGuid, IntPtr subGroup, IntPtr setting, byte[]? buffer, ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct CodeIntegrityInformation { public uint Length, Options; }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, ref CodeIntegrityInformation info, int length, out int returned);

    private const int SystemCodeIntegrityInformation = 0x67;
    private const uint CodeIntegrityTestSign = 0x2, CodeIntegrityHvciKmci = 0x400;
    private static readonly Guid WindowsAppId = new("55c92734-d682-4d71-983e-d6ec3f16059f");

    public static SystemSummary Read(SmbiosData smbios)
    {
        string Value(string name) => (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", name, null) as string) ?? "";
        int Number(string name) => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", name, null) switch
        {
            int i => i,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0
        };

        _ = int.TryParse(Value("CurrentBuildNumber"), out var build);
        var version = HealthFormat.First(Value("DisplayVersion"), Value("ReleaseId"));
        var boot = BootMode();
        var (memoryIntegrity, testSigning) = CodeIntegrity();
        return new(
            HealthFormat.NormalizeWindowsName(Value("ProductName"), build), Value("EditionID"), version, build, Number("UBR"), ArchitectureName(), Environment.MachineName,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            smbios.SystemManufacturer, smbios.SystemProduct, smbios.SystemFamily, smbios.BoardManufacturer, smbios.BoardProduct, smbios.Chassis,
            smbios.BiosVendor, smbios.BiosVersion, smbios.BiosDate,
            boot, SecureBoot(boot), Tpm())
        {
            SerialNumber = smbios.SystemSerial,
            Activation = Activation(),
            InstalledOn = InstallDate(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "InstallDate", null)),
            RestartPending = RestartPending(),
            FastStartup = FastStartup(),
            PowerPlan = PowerPlan(),
            MemoryIntegrity = memoryIntegrity,
            TestSigning = testSigning
        };
    }

    /// <summary>The registry keeps the install date as seconds since 1970. Anything before 2000 or in the future is not a date worth showing.</summary>
    internal static string InstallDate(object? value)
    {
        long seconds = value switch { int i => unchecked((uint)i), long l => l, string s when long.TryParse(s, out var parsed) => parsed, _ => 0 };
        if (seconds <= 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return "";
        try
        {
            var date = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return date.Year >= 2000 && date <= DateTimeOffset.UtcNow.AddDays(1) ? date.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";
        }
        catch (ArgumentOutOfRangeException) { return ""; }
    }

    internal static ActivationState ActivationFor(int genuineState) => genuineState switch
    {
        0 => ActivationState.Activated,
        1 => ActivationState.NotActivated,
        2 => ActivationState.Tampered,
        3 => ActivationState.Offline,
        _ => ActivationState.Unavailable
    };

    private static ActivationState Activation()
    {
        try
        {
            var appId = WindowsAppId;
            var state = -1;
            return SLIsGenuineLocal(ref appId, ref state, IntPtr.Zero) >= 0 ? ActivationFor(state) : ActivationState.Unavailable;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException) { return ActivationState.Unavailable; }
    }

    private static bool RestartPending() =>
        KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")
        || KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");

    private static bool KeyExists(string path)
    {
        try { using var key = Registry.LocalMachine.OpenSubKey(path); return key is not null; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    private static bool? FastStartup()
    {
        try { return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", null) is int flag ? flag != 0 : null; }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static string PowerPlan()
    {
        IntPtr scheme = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out scheme) != 0 || scheme == IntPtr.Zero) return "";
            uint size = 0;
            PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size < 2 || size > 1024) return "";
            var buffer = new byte[size];
            if (PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0) return "";
            return HealthFormat.Clean(System.Text.Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(size, (uint)buffer.Length)).TrimEnd('\0'));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return ""; }
        finally { if (scheme != IntPtr.Zero) LocalFree(scheme); }
    }

    /// <summary>Memory integrity and test signing from the kernel's code-integrity options. Null for the first when the question is refused.</summary>
    private static (bool? MemoryIntegrity, bool TestSigning) CodeIntegrity()
    {
        try
        {
            var info = new CodeIntegrityInformation { Length = (uint)Marshal.SizeOf<CodeIntegrityInformation>() };
            return NtQuerySystemInformation(SystemCodeIntegrityInformation, ref info, (int)info.Length, out _) >= 0 ? CodeIntegrityFlags(info.Options) : (null, false);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return (null, false); }
    }

    internal static (bool? MemoryIntegrity, bool TestSigning) CodeIntegrityFlags(uint options) =>
        ((options & CodeIntegrityHvciKmci) != 0, (options & CodeIntegrityTestSign) != 0);

    private static string ArchitectureName() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "64-bit",
        Architecture.Arm64 => "64-bit (ARM)",
        Architecture.X86 => "32-bit",
        var other => other.ToString()
    };

    private static string BootMode()
    {
        try { return GetFirmwareType(out var type) ? type switch { 1 => "Legacy BIOS", 2 => "UEFI", _ => "Not reported" } : "Not reported"; }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return "Not reported"; }
    }

    private static SecureBootState SecureBoot(string bootMode)
    {
        if (bootMode == "Legacy BIOS") return SecureBootState.Unavailable;
        var value = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", null);
        return value is int flag ? (flag == 1 ? SecureBootState.Enabled : SecureBootState.Disabled) : SecureBootState.Unavailable;
    }

    private static TpmState Tpm()
    {
        try
        {
            var result = Tbsi_GetDeviceInfo((uint)Marshal.SizeOf<TpmDeviceInfo>(), out var info);
            if (result == TbsTpmNotFound) return TpmState.NotFound;
            if (result != TbsSuccess) return TpmState.Unavailable;
            return info.TpmVersion switch { 2 => TpmState.Version20, 1 => TpmState.Version12, _ => TpmState.Unavailable };
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return TpmState.Unavailable; }
    }
}
