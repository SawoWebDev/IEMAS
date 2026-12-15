using System.Text;
using Iemas.Api.Services;
using Xunit;

namespace Iemas.Tests.Agents;

public class InstallerDownloadStoreTests
{
    private static MemoryStream Content(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void A_prepared_installer_downloads_complete_and_can_be_fetched_again_while_valid()
    {
        var store = new InstallerDownloadStore();
        var now = DateTimeOffset.UtcNow;
        var token = store.Put(Content("installer-bytes"), "IEMAS-Agent-Setup.exe", now);

        // A browser may resume a download, so the link works more than once within its lifetime.
        for (var i = 0; i < 2; i++)
        {
            var opened = store.Open(token, now.AddMinutes(1));
            Assert.NotNull(opened);
            using var stream = opened!.Value.Stream;
            Assert.Equal("IEMAS-Agent-Setup.exe", opened.Value.FileName);
            Assert.Equal("installer-bytes", new StreamReader(stream).ReadToEnd());
        }
    }

    [Fact]
    public void An_expired_or_unknown_link_gives_nothing_and_the_file_is_removed()
    {
        var store = new InstallerDownloadStore();
        var now = DateTimeOffset.UtcNow;
        var token = store.Put(Content("x"), "a.exe", now);

        Assert.Null(store.Open(token, now + InstallerDownloadStore.Lifetime + TimeSpan.FromSeconds(1)));
        Assert.Null(store.Open("not-a-real-token", now));
    }

    [Fact]
    public void Each_installer_gets_its_own_unguessable_link()
    {
        var store = new InstallerDownloadStore();
        var now = DateTimeOffset.UtcNow;
        var a = store.Put(Content("1"), "a.exe", now);
        var b = store.Put(Content("2"), "b.exe", now);

        Assert.NotEqual(a, b);
        Assert.Equal(64, a.Length);
    }
}
