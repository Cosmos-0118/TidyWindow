using System.Net;
using System.Text;
using System.Text.Json;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

/// <summary>The Store's version rules: monthly minor releases count, a second numbering scheme only counts when the catalog proves it is the same line, and msstore packages are paired by product id.</summary>
public sealed class StoreUpdateRulesTests
{
    [Theory]
    [InlineData("11.2607.14.0", "11.2609.11.0", true)]    // Notepad: a monthly minor release
    [InlineData("4.7.10020.0", "4.7.10220.0", true)]      // Clipchamp: a later build
    [InlineData("4.7", "5.0", true)]                       // an ordinary major release
    [InlineData("4.7", "10.0", false)]                     // too far to be the same line
    [InlineData("11.2609.11.0", "11.2607.14.0", false)]    // never a downgrade
    [InlineData("11.2607.14.0", "11.2607.14.0", false)]
    [InlineData("1.2.20.0", "1.2.20.70", false)]           // the last number is the Store's own
    [InlineData("11.2607.0.0", "2021.2607.0.0", false)]    // another numbering scheme for the same app
    [InlineData("7.6", "2026.1025", false)]
    [InlineData("7.6.9.0", "2026.1025.336.0", false)]
    [InlineData("Unknown", "1.0.1.0", false)]
    [InlineData("", "1.0.1.0", false)]
    public void TheStoreVersionRulesWithoutTheCatalog(string installed, string latest, bool expected) =>
        Assert.Equal(expected, StoreUpdateCheck.IsNewer(installed, Version.Parse(latest)));

    [Fact]
    public void ASecondNumberingSchemeIsTrustedOnlyWhenTheCatalogHoldsTheInstalledBuildInIt()
    {
        Version[] withCalculatorLine = [new(11, 2607, 0, 0), new(2021, 2607, 0, 0), new(2021, 2608, 0, 0)];
        // The catalog has 2021.2607.0.0, the exact same line as the installed 11.2607.0.0, so 2021.2608.0.0 is the next release of it.
        Assert.True(StoreUpdateCheck.IsNewer("11.2607.0.0", new(2021, 2608, 0, 0), withCalculatorLine));
        // The same build in the other scheme is not newer.
        Assert.False(StoreUpdateCheck.IsNewer("11.2607.0.0", new(2021, 2607, 0, 0), withCalculatorLine));
        // Without that proof, nothing is offered.
        Assert.False(StoreUpdateCheck.IsNewer("11.2607.0.0", new(2021, 2608, 0, 0), [new(2021, 2608, 0, 0)]));
        Assert.False(StoreUpdateCheck.IsNewer("11.2607.0.0", new(2021, 2608, 0, 0), []));
        // 1.25.3131.0 and 3001.25.3132.0 are one line when the catalog lists 3001.25.3131.
        Assert.True(StoreUpdateCheck.IsNewer("1.25.3131.0", new(3001, 25, 3132, 0), [new(3001, 25, 3131, 0), new(3001, 25, 3132, 0)]));
        Assert.False(StoreUpdateCheck.IsNewer("7.6.9.0", new(2026, 1025, 336, 0), [new(2026, 1025, 336, 0)]));
    }

    [Fact]
    public void ACatalogEntryKeepsEveryPublishedVersionNotOnlyTheNewest()
    {
        var json = """
            {"Products":[{"ProductId":"9WZDNCRFHVN5","DisplaySkuAvailabilities":[{"Sku":{"Properties":{"Packages":[
            {"PackageFullName":"Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe","PackageFamilyName":"Microsoft.WindowsCalculator_8wekyb3d8bbwe"},
            {"PackageFullName":"Microsoft.WindowsCalculator_2021.2608.0.0_x64__8wekyb3d8bbwe","PackageFamilyName":"Microsoft.WindowsCalculator_8wekyb3d8bbwe"}]}}}]}]}
            """;
        using var document = JsonDocument.Parse(json);
        var (product, all) = Assert.Single(StoreUpdateCheck.ParseCatalogVersions(document.RootElement));
        Assert.Equal("9WZDNCRFHVN5", product);
        Assert.Equal(2, all["Microsoft.WindowsCalculator_8wekyb3d8bbwe"].Count);
        var (_, latest) = Assert.Single(StoreUpdateCheck.ParseCatalog(document.RootElement));
        Assert.Equal(new Version(2021, 2608, 0, 0), latest["Microsoft.WindowsCalculator_8wekyb3d8bbwe"]);
    }

    [Fact]
    public void AnMsstoreAppWingetListsByProductIdIsPairedWithItsStoreAppThroughTheCatalog()
    {
        var stores = new StoreInstalled[] { new("Microsoft.WindowsNotepad", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "11.2607.14.0"), new("Other.App", "Other.App_x", "1.0.0.0") };
        var app = new ManagedPackage(ManagerKind.Winget, "9MSMLRH6LZF3", "Notepad", "Unknown", Source: "msstore");
        var families = new Dictionary<string, IReadOnlyCollection<string>> { ["9MSMLRH6LZF3"] = ["Microsoft.WindowsNotepad_8wekyb3d8bbwe"] };
        var match = Assert.Single(StoreUpdateCheck.Match([app], stores, families));
        Assert.Equal("Microsoft.WindowsNotepad_8wekyb3d8bbwe", match.Store.FamilyName);
        // Without the catalog's answer, a product id alone says nothing about which installed app it is.
        Assert.Empty(StoreUpdateCheck.Match([app], stores));
        // A product shipping two installed apps is not guessed at.
        families["9MSMLRH6LZF3"] = ["Microsoft.WindowsNotepad_8wekyb3d8bbwe", "Other.App_x"];
        Assert.Empty(StoreUpdateCheck.Match([app], stores, families));
    }

    [Fact]
    public async Task TheStoreAppsAreReadInProcessAndMsstoreUpdatesAreFoundWithoutPowerShell()
    {
        var launched = 0;
        var runner = new Scripted(_ => { launched++; return new(1, "", "powershell must not be started"); });
        var appx = new FakeAppx([
            new("Microsoft.WindowsNotepad", "Notepad", "Microsoft", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "Microsoft.WindowsNotepad_11.2607.14.0_x64__8wekyb3d8bbwe", "11.2607.14.0", true, false),
            new("Microsoft.Windows.Shell", "Shell", "Microsoft", "Microsoft.Windows.Shell_x", "Microsoft.Windows.Shell_1.0.0.0_x64__x", "1.0.0.0", false, true)]);
        var network = new Network(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/products?bigIds=9MSMLRH6LZF3")) return Json(Catalog("9MSMLRH6LZF3", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "11.2609.11.0", "11.2607.14.0"));
            if (url.Contains("/products/lookup")) return Json("""{"Products":[{"ProductId":"9MSMLRH6LZF3"}]}""");
            return new(HttpStatusCode.NotFound);
        });
        using var check = new StoreUpdateCheck(runner, network, appx);
        var listed = new ManagedPackage(ManagerKind.Winget, "9MSMLRH6LZF3", "Notepad", "Unknown", Source: "msstore");
        var byMsix = new ManagedPackage(ManagerKind.Winget, @"MSIX\Microsoft.WindowsNotepad_11.2607.14.0_x64__8wekyb3d8bbwe", "Notepad", "11.2607.14.0");

        var found = await check.NewerAsync([listed, byMsix]);

        Assert.Equal(0, launched);
        Assert.Equal("11.2609.11.0", found[listed.Key].Version);
        // The product id WinGet's msstore source gave is the one the update is applied by.
        Assert.Equal("9MSMLRH6LZF3", found[listed.Key].ProductId);
        Assert.Equal("11.2609.11.0", found[byMsix.Key].Version);
    }

    private static string Catalog(string product, string family, params string[] versions)
    {
        var name = family.Split('_')[0]; var publisher = family.Split('_')[1];
        var packages = string.Join(",", versions.Select(v => $$"""{"PackageFullName":"{{name}}_{{v}}_x64__{{publisher}}","PackageFamilyName":"{{family}}"}"""));
        return "{\"Products\":[{\"ProductId\":\"" + product + "\",\"DisplaySkuAvailabilities\":[{\"Sku\":{\"Properties\":{\"Packages\":[" + packages + "]}}}]}]}";
    }
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeAppx(IReadOnlyList<AppxPackageInfo> packages) : IAppxInventory { public IReadOnlyList<AppxPackageInfo> Read() => packages; }
    private sealed class Network(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }
    private sealed class Scripted(Func<CommandSpec, CommandResult> answer) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandSpec command, CancellationToken cancellationToken = default) => Task.FromResult(answer(command));
    }
}
