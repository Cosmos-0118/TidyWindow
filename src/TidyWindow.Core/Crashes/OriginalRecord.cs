using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace TidyWindow.Next.Core;

/// <summary>
/// One event's XML as Windows holds it, indented for reading. The computer name and the account are left out, since it is meant to be passed on.
/// </summary>
public sealed record OriginalRecord(DateTimeOffset Time, string Xml)
{
    public static OriginalRecord? Parse(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (XmlException) { return null; }
        var system = root.Elements().FirstOrDefault(x => x.Name.LocalName == "System");
        if (system is null) return null;
        DateTimeOffset.TryParse(system.Elements().FirstOrDefault(x => x.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value,
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time);
        system.Elements().Where(x => x.Name.LocalName is "Computer" or "Security").Remove();
        return new(time, root.ToString());
    }
}
