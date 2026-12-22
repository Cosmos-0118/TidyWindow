using System.Globalization;
using System.Text.RegularExpressions;

namespace TidyWindow.Next.Core;

/// <summary>The words and numbers the Health page shows: sizes, speeds, times, and the clean-up of text that firmware fills in badly.</summary>
public static partial class HealthFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // What makers leave in firmware when they never filled the field in. None of it says anything about the PC.
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "To Be Filled By O.E.M.", "To Be Filled By OEM", "Default string", "System manufacturer", "System Product Name", "System Version",
        "System Serial Number", "None", "Unknown", "N/A", "NA", "Not Specified", "Not Applicable", "Not Available", "O.E.M.", "OEM", "Default",
        "Type1ProductConfigId", "Undefined", "Invalid"
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>Text from firmware or a driver with stray spaces removed, or "" when it is empty or one of the placeholders makers leave behind.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var value = Whitespace().Replace(text.Replace('\0', ' '), " ").Trim();
        if (value.Length == 0 || Placeholders.Contains(value)) return "";
        // "00000000", "0" and "FFFFFFFF" are a serial or an id that was never set.
        if (value.All(c => c is '0' or '-' or '.' or ' ')) return "";
        if (value.Length >= 4 && value.All(c => c is 'F' or 'f')) return "";
        return value;
    }

    /// <summary>The first of the values that says something.</summary>
    public static string First(params string?[] values) => values.Select(Clean).FirstOrDefault(x => x.Length > 0) ?? "";

    /// <summary>Several words joined with a dot between, leaving out the empty ones.</summary>
    public static string Join(params string?[] parts) => string.Join(" · ", parts.Where(x => !string.IsNullOrWhiteSpace(x)));

    // ---- Sizes ----

    /// <summary>A size the way Windows says it: 1,024 to the step, so 16 GiB of memory is "16 GB" and a "1 TB" drive's volume is "931 GB".</summary>
    public static string Bytes(ulong bytes) => Scaled(bytes, 1024);

    /// <summary>A drive's size the way its maker says it: 1,000 to the step, so a drive sold as 1 TB is "1 TB".</summary>
    public static string DriveSize(ulong bytes) => Scaled(bytes, 1000);

    private static string Scaled(double bytes, double step)
    {
        var tb = step * step * step * step;
        var gb = step * step * step;
        var mb = step * step;
        if (bytes >= tb) return Number(bytes / tb) + " TB";
        if (bytes >= gb) return Number(bytes / gb) + " GB";
        if (bytes >= mb) return Number(bytes / mb) + " MB";
        if (bytes >= step) return Number(bytes / step) + " KB";
        return bytes.ToString("0", Inv) + " bytes";
    }

    private static string Number(double value) => value >= 100
        ? Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", Inv)
        : Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.#", Inv);

    /// <summary>A share as a whole number, rounded the way people expect (0.5 goes up).</summary>
    public static int Whole(double percent) => (int)Math.Round(percent, MidpointRounding.AwayFromZero);

    /// <summary>A clock speed: "3.6 GHz" or "800 MHz". "" when it is not reported (0).</summary>
    public static string Clock(double megahertz)
    {
        if (megahertz <= 0) return "";
        return megahertz >= 1000 ? (megahertz / 1000).ToString("0.##", Inv) + " GHz" : Math.Round(megahertz).ToString("0", Inv) + " MHz";
    }

    /// <summary>A link speed: "1 Gbps", "866 Mbps". "" when it is not reported.</summary>
    public static string LinkSpeed(double bitsPerSecond)
    {
        // Some adapters report "no limit" as a huge number, which is no speed at all.
        if (bitsPerSecond <= 0 || bitsPerSecond >= 1e13) return "";
        if (bitsPerSecond >= 1e9) return Math.Round(bitsPerSecond / 1e9, 1, MidpointRounding.AwayFromZero).ToString("0.#", Inv) + " Gbps";
        if (bitsPerSecond >= 1e6) return Math.Round(bitsPerSecond / 1e6, MidpointRounding.AwayFromZero).ToString("0", Inv) + " Mbps";
        return Math.Round(bitsPerSecond / 1e3, MidpointRounding.AwayFromZero).ToString("0", Inv) + " Kbps";
    }

    /// <summary>How fast data is moving now: "14.2 Mbps", "480 Kbps", "1.25 Gbps", or "Idle" below 1 Kbps. Link speeds say "866 Mbps"; this keeps a decimal, because it moves.</summary>
    public static string Throughput(double bitsPerSecond)
    {
        if (double.IsNaN(bitsPerSecond) || bitsPerSecond < 1000) return L.Get("health.idle");
        if (bitsPerSecond >= 1e9) return Math.Round(bitsPerSecond / 1e9, 2, MidpointRounding.AwayFromZero).ToString("0.##", Inv) + " Gbps";
        if (bitsPerSecond >= 999_500) return Math.Round(bitsPerSecond / 1e6, 1, MidpointRounding.AwayFromZero).ToString("0.0", Inv) + " Mbps";
        return Math.Round(bitsPerSecond / 1e3, MidpointRounding.AwayFromZero).ToString("0", Inv) + " Kbps";
    }

    /// <summary>A refresh rate in whole hertz: 59.94 reads as 60 Hz, as in Windows' own display settings.</summary>
    public static string RefreshRate(double hertz) => hertz <= 0 ? "" : Math.Round(hertz, MidpointRounding.AwayFromZero).ToString("0", Inv) + " Hz";

    public static string Resolution(int width, int height) => width > 0 && height > 0 ? $"{width} × {height}" : "";

    public static string Plural(long count, string singular, string? plural = null) => $"{count.ToString("N0", Inv)} {(count == 1 ? singular : plural ?? singular + "s")}";

    /// <summary>How long a PC has been on, in the two largest units: "2 days, 4 hours".</summary>
    public static string Uptime(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return L.Get("health.less_than_a_minute");
        if (span.TotalDays >= 1) return Pair((int)span.TotalDays, "health.unit_day", span.Hours, "health.unit_hour");
        if (span.TotalHours >= 1) return Pair(span.Hours, "health.unit_hour", span.Minutes, "health.unit_minute");
        return L.Plural("health.unit_minute", span.Minutes);
    }

    private static string Pair(int big, string bigKey, int small, string smallKey) =>
        small > 0 ? L.Format("health.two_units", ("first", L.Plural(bigKey, big)), ("second", L.Plural(smallKey, small))) : L.Plural(bigKey, big);

    /// <summary>A hardware address as AA:BB:CC:DD:EE:FF.</summary>
    public static string Mac(byte[]? address) => address is { Length: > 0 } ? string.Join(":", address.Select(x => x.ToString("X2", Inv))) : "";

    /// <summary>Windows 11 still says "Windows 10" in its ProductName, so a build from 22000 on is called by its real name.</summary>
    public static string NormalizeWindowsName(string productName, int build)
    {
        var name = Clean(productName);
        return build >= 22000 && name.Contains("Windows 10", StringComparison.OrdinalIgnoreCase)
            ? name.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase)
            : name;
    }

    /// <summary>A processor's name without the trademark marks, the word "CPU" and the "@ 2.40GHz" tail: "13th Gen Intel Core i7-13700H".</summary>
    public static string ShortCpuName(string name)
    {
        var value = Clean(name).Replace("(R)", "").Replace("(TM)", "").Replace("(tm)", "").Replace("(r)", "");
        value = Regex.Replace(value, @"\s*@\s*[\d.]+\s*GHz", "", RegexOptions.IgnoreCase);
        value = Regex.Replace(value, @"\b(CPU|Processor)\b", "", RegexOptions.IgnoreCase);
        value = Whitespace().Replace(value, " ").Trim();
        return value.Length > 0 ? value : Clean(name);
    }
}
