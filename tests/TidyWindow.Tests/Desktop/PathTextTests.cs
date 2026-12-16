using TidyWindow.Next.Desktop;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class PathTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_to_show_is_empty(string? path) => Assert.Equal("", PathText.Compact(path));

    [Theory]
    [InlineData(@"C:\Users\user\Downloads")]
    [InlineData(@"C:\")]
    [InlineData(@"\\server\share\folder")]
    public void A_path_that_fits_is_returned_unchanged(string path) => Assert.Equal(path, PathText.Compact(path));

    [Fact]
    public void A_path_exactly_as_long_as_the_limit_is_unchanged()
    {
        var path = @"C:\Users\user\Documents\Some\Folder";
        Assert.Equal(path, PathText.Compact(path, path.Length));
    }

    [Fact]
    public void A_deep_path_keeps_the_drive_first_folder_and_last_folders()
    {
        var path = @"C:\Users\user\Documents\NetPower\NetPower.Windows.Wallpapers\CacheData\Data\Dynamic";
        var shown = PathText.Compact(path);
        Assert.Equal(@"C:\Users\…\CacheData\Data\Dynamic", shown);
        Assert.True(shown.Length <= 48);
    }

    [Fact]
    public void A_tighter_limit_drops_the_first_folder_before_the_last_two_folders()
    {
        var path = @"C:\Programs\Company\Product\Versions\1.2.3.4567\Plugins";
        Assert.Equal(@"C:\Programs\…\1.2.3.4567\Plugins", PathText.Compact(path, 32));
        Assert.Equal(@"C:\…\1.2.3.4567\Plugins", PathText.Compact(path, 28));
    }

    [Fact]
    public void Two_folders_are_kept_over_a_longer_tail_that_does_not_fit()
    {
        var shown = PathText.Compact(@"C:\A\BBBBBBBBBB\CCCCCCCCCC\DDDDDDDDDD", 28);
        Assert.Equal(@"C:\A\…\CCCCCCCCCC\DDDDDDDDDD", shown);
    }

    [Fact]
    public void A_unc_path_keeps_the_server_and_share()
    {
        var shown = PathText.Compact(@"\\fileserver\projects\clients\acme\2026\invoices\drafts\march", 44);
        Assert.StartsWith(@"\\fileserver\projects\", shown);
        Assert.EndsWith(@"\…\drafts\march", shown);
        Assert.True(shown.Length <= 44);
    }

    [Fact]
    public void A_single_long_folder_is_cut_with_an_ellipsis()
    {
        var shown = PathText.Compact(new string('x', 80), 20);
        Assert.Equal(20, shown.Length);
        Assert.EndsWith("…", shown);
    }

    [Fact]
    public void A_single_long_folder_under_a_drive_is_cut_with_an_ellipsis()
    {
        var shown = PathText.Compact(@"C:\" + new string('y', 80), 24);
        Assert.True(shown.Length <= 24);
        Assert.EndsWith("…", shown);
        Assert.StartsWith("C:", shown);
    }

    [Fact]
    public void A_last_folder_longer_than_the_limit_is_cut_after_the_root()
    {
        var shown = PathText.Compact(@"C:\Users\" + new string('z', 90), 30);
        Assert.True(shown.Length <= 30);
        Assert.EndsWith("…", shown);
        Assert.StartsWith("C:", shown);
    }

    [Fact]
    public void Two_folders_under_a_drive_keep_the_last_one()
    {
        var shown = PathText.Compact(@"C:\" + new string('a', 30) + @"\Cache", 20);
        Assert.Equal(@"C:\…\Cache", shown);
    }

    [Fact]
    public void A_relative_path_gets_an_ellipsis_in_the_middle()
    {
        var shown = PathText.Compact(@"Projects\Client\Product\Source\Modules\Feature\File", 30);
        Assert.Equal(@"Projects\…\Feature\File", shown);
    }

    [Fact]
    public void Forward_slashes_stay_forward_slashes()
    {
        var shown = PathText.Compact("C:/Users/user/Documents/NetPower/CacheData/Data/Dynamic", 33);
        Assert.Equal("C:/Users/…/CacheData/Data/Dynamic", shown);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void A_tiny_limit_never_throws(int limit)
    {
        var shown = PathText.Compact(@"C:\Users\user\Documents\NetPower\CacheData\Data\Dynamic", limit);
        Assert.False(string.IsNullOrEmpty(shown));
    }

    private static HeldBatchRow Held(params string[] paths) =>
        new(new TidyWindow.Next.Core.HeldBatch("b", DateTimeOffset.Now, paths.Length, 10, "storage") { Items = paths.Select(x => new TidyWindow.Next.Core.HeldFile(x, 5)).ToList() });

    [Fact]
    public void A_held_move_of_one_file_shows_its_folder()
    {
        var row = Held(@"C:\Users\user\Documents\NetPower\NetPower.Windows.Wallpapers\CacheData\Data\Dynamic\a.bin");
        Assert.StartsWith(@"C:\Users\", row.CompactLocation);
        Assert.EndsWith(@"\Dynamic", row.CompactLocation);
        Assert.Equal(@"C:\Users\user\Documents\NetPower\NetPower.Windows.Wallpapers\CacheData\Data\Dynamic", row.FullLocationTip);
    }

    [Fact]
    public void A_held_move_of_files_from_one_folder_says_so()
    {
        var row = Held(@"C:\Data\a.bin", @"C:\Data\b.bin");
        Assert.Equal(@"2 files in C:\Data", row.CompactLocation);
        Assert.Equal(@"C:\Data", row.FullLocationTip);
    }

    [Fact]
    public void A_held_move_of_files_from_several_folders_counts_the_folders()
    {
        var row = Held(@"C:\One\a.bin", @"C:\Two\b.bin", @"c:\two\c.bin");
        Assert.Equal("3 files from 2 folders", row.CompactLocation);
        Assert.Equal("3 files from 2 folders", row.FullLocationTip);
    }

    [Fact]
    public void A_trailing_separator_is_ignored_when_shortening()
    {
        var shown = PathText.Compact(@"C:\Users\user\Documents\NetPower\NetPower.Windows.Wallpapers\CacheData\", 40);
        Assert.True(shown.Length <= 40);
        Assert.EndsWith(@"CacheData", shown);
    }
}
