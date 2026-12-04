using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

public enum SecureBootState { Unavailable, Disabled, Enabled }

/// <summary>The TPM (the chip that holds keys for BitLocker and Windows Hello) as Windows reports it.</summary>
public enum TpmState { Unavailable, NotFound, Version12, Version20 }

/// <summary>Windows, the PC itself and the security features Windows 11 asks for.</summary>
public sealed record SystemSummary(
    string ProductName, string Edition, string DisplayVersion, int Build, int Revision, string Architecture, string ComputerName, TimeSpan Uptime,
    string Manufacturer, string Model, string Family, string BoardManufacturer, string BoardProduct, string Chassis,
    string BiosVendor, string BiosVersion, string BiosDate,
    string BootMode, SecureBootState SecureBoot, TpmState Tpm)
{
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

    public string UptimeText => "Up " + HealthFormat.Uptime(Uptime);

    public string SecureBootText => SecureBoot switch { SecureBootState.Enabled => "On", SecureBootState.Disabled => "Off", _ => BootMode == "Legacy BIOS" ? "Not available with Legacy BIOS" : "Not reported" };

    public string TpmText => Tpm switch { TpmState.Version20 => "TPM 2.0", TpmState.Version12 => "TPM 1.2", TpmState.NotFound => "Not detected", _ => "Not reported" };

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
        return new(
            HealthFormat.NormalizeWindowsName(Value("ProductName"), build), Value("EditionID"), version, build, Number("UBR"), ArchitectureName(), Environment.MachineName,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            smbios.SystemManufacturer, smbios.SystemProduct, smbios.SystemFamily, smbios.BoardManufacturer, smbios.BoardProduct, smbios.Chassis,
            smbios.BiosVendor, smbios.BiosVersion, smbios.BiosDate,
            boot, SecureBoot(boot), Tpm());
    }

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
