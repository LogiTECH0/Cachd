using System.Text.Json;
using Cachd.Browser.Services;

namespace Cachd.Tests;

public sealed class OfflineSnapshotTests
{
    [Fact]
    public void FindsPersistedSnapshotFromDiskAfterResolverIsCalledAgain()
    {
        using var store = new TemporarySnapshotStore();
        var url = "https://example.test/wiki/Page?oldid=42";
        var path = store.AddSnapshot("page.mhtml", url);

        Assert.Equal(path, OfflineSnapshotResolver.FindSnapshotPath(store.Path, url));
        Assert.Equal(path, OfflineSnapshotResolver.FindSnapshotPath(store.Path, url));
    }

    [Fact]
    public void ExactMatchIgnoresFragment()
    {
        using var store = new TemporarySnapshotStore();
        var path = store.AddSnapshot("page.mhtml", "https://example.test/wiki/Page?oldid=42");

        Assert.Equal(path, OfflineSnapshotResolver.FindSnapshotPath(
            store.Path,
            "https://example.test/wiki/Page?oldid=42#History"));
    }

    [Fact]
    public void UsesUniquePathWhenQueryDiffers()
    {
        using var store = new TemporarySnapshotStore();
        var path = store.AddSnapshot("page.mhtml", "https://example.test/wiki/Page?oldid=42");

        Assert.Equal(path, OfflineSnapshotResolver.FindSnapshotPath(
            store.Path,
            "https://example.test/wiki/Page?oldid=99"));
    }

    [Fact]
    public void DoesNotGuessWhenMultipleSnapshotsMatchSamePath()
    {
        using var store = new TemporarySnapshotStore();
        store.AddSnapshot("old.mhtml", "https://example.test/wiki/Page?oldid=42");
        store.AddSnapshot("new.mhtml", "https://example.test/wiki/Page?oldid=43");

        Assert.Null(OfflineSnapshotResolver.FindSnapshotPath(
            store.Path,
            "https://example.test/wiki/Page?oldid=99"));
    }

    [Fact]
    public void IgnoresSnapshotThatContainsChromiumOfflineErrorPage()
    {
        using var store = new TemporarySnapshotStore();
        var path = store.AddSnapshot("error.mhtml", "https://example.test/page");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: chrome-error://chromewebdata/
            MIME-Version: 1.0
            Content-Type: multipart/related;
            --boundary
            Content-Type: text/html
            Content-Location: chrome-error://chromewebdata/
            """);

        Assert.Null(OfflineSnapshotResolver.FindSnapshotPath(
            store.Path,
            "https://example.test/page"));
    }

    [Fact]
    public void RejectsChromiumErrorArchiveBeforeItCanBeSavedAsTheRequestedPage()
    {
        const string archive = """
            From: <Saved by Blink>
            Snapshot-Content-Location: chrome-error://chromewebdata/
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html
            Content-Location: chrome-error://chromewebdata/
            """;

        Assert.False(OfflineSnapshotResolver.IsValidSnapshotArchive(
            archive,
            "https://example.test/page"));
    }

    [Fact]
    public void AcceptsArchiveWhoseSnapshotLocationMatchesRequestedPage()
    {
        const string archive = """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/page#section
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html
            Content-Location: https://example.test/page#section
            """;

        Assert.True(OfflineSnapshotResolver.IsValidSnapshotArchive(
            archive,
            "https://example.test/page"));
    }

    [Fact]
    public void ExtractsUtf8QuotedPrintableHtmlCorrectly()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "utf8.mhtml");
        File.WriteAllText(path, """
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-Transfer-Encoding: quoted-printable
            Content-Location: https://example.test/page

            <html><body><p>=D0=9F=D1=80=D0=B8=D0=B2=D1=96=D1=82</p></body></html>
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);

        Assert.Contains("Привіт", html);
    }

    [Fact]
    public void ExtractsMainMhtmlDocumentInsteadOfLastIframe()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "multi-frame.mhtml");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/page
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"; start="<main@example>"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-ID: <main@example>
            Content-Location: https://example.test/page

            <html><body><h1>Main page content</h1></body></html>
            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-ID: <frame@example>
            Content-Location: https://player.example.test/embed

            <html><body>Empty iframe</body></html>
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);

        Assert.Contains("Main page content", html);
        Assert.DoesNotContain("Empty iframe", html);
    }

    [Fact]
    public void AcceptsHtmlPageThatMentionsMultipartRelatedInItsContent()
    {
        const string html = "<!DOCTYPE html><html><body>multipart/related is an HTTP media type.</body></html>";

        Assert.True(MhtmlParser.IsHtmlDocument(html));
    }

    [Fact]
    public void RejectsUnparsedMhtmlEvenWhenItContainsAnHtmlPart()
    {
        const string mhtml = """
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html

            <html><body>Archived page</body></html>
            """;

        Assert.False(MhtmlParser.IsHtmlDocument(mhtml));
    }

    [Fact]
    public void DetectsChromiumOfflineDinosaurDocument()
    {
        const string html = "<!DOCTYPE html><html class=\"offline\"><body>Press space to play<p>No internet</p></body></html>";

        Assert.True(MhtmlParser.IsChromiumErrorDocument(html));
    }

    [Fact]
    public void DoesNotTreatOrdinaryOfflineWebsiteAsChromiumError()
    {
        const string html = "<!DOCTYPE html><html><body><h1>Available offline</h1><p>Saved page content.</p></body></html>";

        Assert.False(MhtmlParser.IsChromiumErrorDocument(html));
    }

    [Fact]
    public void InlinesCssAndItsRelativeImageResources()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "css-resources.mhtml");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/page
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-Location: https://example.test/page
            Content-Transfer-Encoding: quoted-printable

            <html><head><link rel="stylesheet" href="cid:style@example"></head><body><div class="hero">Page</div></body></html>
            --snapshot
            Content-Type: text/css; charset="utf-8"
            Content-ID: <style@example>
            Content-Location: https://example.test/assets/site.css
            Content-Transfer-Encoding: quoted-printable

            .hero { background-image: url("../img/pattern.png"); }
            --snapshot
            Content-Type: image/png
            Content-ID: <image@example>
            Content-Location: https://example.test/img/pattern.png
            Content-Transfer-Encoding: base64

            iVBORw0KGgo=
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);
        var stylesheetMatch = System.Text.RegularExpressions.Regex.Match(
            html,
            @"href=""data:text/css;charset=utf-8;base64,(?<css>[^""]+)""");

        Assert.True(stylesheetMatch.Success);
        var stylesheet = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(stylesheetMatch.Groups["css"].Value));
        Assert.Contains("data:image/png;base64,iVBORw0KGgo=", stylesheet);
        Assert.DoesNotContain("../img/pattern.png", stylesheet);
    }

    [Fact]
    public void DoesNotTreatSnapshotLocationAsAResourceAndInlinesDocumentImageUrls()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "root-location.mhtml");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-Location: https://example.test/

            <html><body><img src="/images/logo.png"><a href="https://example.test/sign-in">Sign in</a></body></html>
            --snapshot
            Content-Type: image/png
            Content-Location: https://example.test/images/logo.png
            Content-Transfer-Encoding: base64

            iVBORw0KGgo=
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);

        Assert.Contains("src=\"data:image/png;base64,iVBORw0KGgo=\"", html);
        Assert.Contains("href=\"https://example.test/sign-in\"", html);
        Assert.DoesNotContain("data:multipart/related", html);
    }

    [Fact]
    public void InlinesArchivedImageCandidatesFromSrcSet()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "srcset.mhtml");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-Location: https://example.test/

            <html><body><img srcset="/images/small.png 1x, /images/large.png 2x" alt="responsive"></body></html>
            --snapshot
            Content-Type: image/png
            Content-Location: https://example.test/images/small.png
            Content-Transfer-Encoding: base64

            c21hbGw=
            --snapshot
            Content-Type: image/png
            Content-Location: https://example.test/images/large.png
            Content-Transfer-Encoding: base64

            bGFyZ2U=
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);

        Assert.Contains("srcset=\"data:image/png;base64,c21hbGw= 1x, data:image/png;base64,bGFyZ2U= 2x\"", html);
    }

    [Fact]
    public void PreservesAndInlinesArchivedJavaScript()
    {
        using var store = new TemporarySnapshotStore();
        var path = System.IO.Path.Combine(store.Path, "javascript.mhtml");
        File.WriteAllText(path, """
            From: <Saved by Blink>
            Snapshot-Content-Location: https://example.test/page
            MIME-Version: 1.0
            Content-Type: multipart/related; boundary="snapshot"

            --snapshot
            Content-Type: text/html; charset="utf-8"
            Content-Location: https://example.test/page

            <html><head><script src="https://example.test/app.js"></script></head><body><p>Archived page</p></body></html>
            --snapshot
            Content-Type: application/javascript; charset="utf-8"
            Content-Location: https://example.test/app.js

            window.archivedScriptRan = true;
            --snapshot--
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        var html = MhtmlParser.ExtractHtmlWithResources(path);

        var scriptMatch = System.Text.RegularExpressions.Regex.Match(
            html,
            @"src=""data:application/javascript;base64,(?<script>[^""]+)""");
        Assert.True(scriptMatch.Success);
        var script = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(scriptMatch.Groups["script"].Value));
        Assert.Contains("window.archivedScriptRan = true;", script);
    }

    private sealed class TemporarySnapshotStore : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "CachdOfflineTests", Guid.NewGuid().ToString("N"));

        public TemporarySnapshotStore() => Directory.CreateDirectory(Path);

        public string AddSnapshot(string fileName, string url)
        {
            var path = System.IO.Path.Combine(Path, fileName);
            File.WriteAllText(path, $"MIME-Version: 1.0\r\nContent-Location: {url}\r\n");
            File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
            {
                Url = url,
                SavedAt = DateTimeOffset.UtcNow
            }));
            return path;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
