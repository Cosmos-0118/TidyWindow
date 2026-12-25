using Xunit;
using TidyWindow.Next.Core;

namespace TidyWindow.Next.Tests;

public sealed class OriginalRecordTests
{
    [Fact]
    public void ARecordKeepsItsValuesButNotTheComputerOrAccount()
    {
        var record = OriginalRecord.Parse("<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/><EventID>1000</EventID><Level>2</Level>"
            + "<TimeCreated SystemTime='2026-12-25T09:55:45.2229753Z'/><EventRecordID>42</EventRecordID><Channel>Application</Channel><Computer>MY-PC</Computer><Security UserID='S-1-5-21-1'/></System>"
            + "<EventData><Data Name='ExceptionCode'>c0000005</Data><Data>plain</Data></EventData><RenderingInfo><Message>It failed.</Message><Level>Error</Level></RenderingInfo></Event>");

        Assert.NotNull(record);
        Assert.Contains("c0000005", record.Xml);
        Assert.Contains("It failed.", record.Xml);
        Assert.DoesNotContain("MY-PC", record.Xml);
        Assert.DoesNotContain("S-1-5-21-1", record.Xml);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void WindowsHandsBackARealRecordWhole()
    {
        var source = new WindowsEventSource();
        var newest = source.Read("System", "*", 1, CancellationToken.None).Single();
        var record = OriginalRecord.Parse(source.ReadXml("System", newest.RecordId)!);

        Assert.NotNull(record);
        Assert.Equal(newest.Time.UtcTicks, record.Time.UtcTicks);
    }
}
