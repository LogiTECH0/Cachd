using System.IO;
using System.Text.Json;
using Cachd.Core;
using Cachd.Preloading;

namespace Cachd.Browser.Services;

public sealed class OfflineCacheBridge
{
    private readonly CacheManager _cacheManager;
    private readonly string _storageDirectory;
    private readonly OfflineFormStateStore _formStateStore;

    public OfflineCacheBridge(CacheManager cacheManager)
    {
        _cacheManager = cacheManager;
        _storageDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cachd",
            "OfflinePages"
        );
        _formStateStore = new OfflineFormStateStore(Path.Combine(_storageDirectory, "FormState"));
    }

    public string GetCachedPagesJson()
    {
        var savedVisitCounts = LoadSavedVisitCounts();
        var visitData = _cacheManager.Pages.ToDictionary(
            p => p.Url,
            p => p,
            StringComparer.Ordinal);

        var pages = new List<(DateTimeOffset SortDate, object Page)>();
        if (Directory.Exists(_storageDirectory))
        {
            foreach (var mhtmlPath in Directory.EnumerateFiles(_storageDirectory, "*.mhtml"))
            {
                var metadata = OfflineSnapshotResolver.ReadMetadata(mhtmlPath);
                if (metadata is null)
                    continue;

                var page = _cacheManager.GetPage(metadata.Url);
                var interactiveHtml = OfflineSnapshotService.EnsureInteractiveHtml(
                    mhtmlPath,
                    _formStateStore.Get(metadata.Url));
                if (interactiveHtml is null && MhtmlParser.IsChromiumErrorArchive(mhtmlPath))
                    continue;

                var openUrl = CreateOfflineUrl(interactiveHtml ?? mhtmlPath);
                var lastVisitedAt = metadata.LastVisitedAt ?? metadata.SavedAt;
                if (page?.LastVisitedAt is { } cacheVisit && cacheVisit > lastVisitedAt)
                    lastVisitedAt = cacheVisit;
                pages.Add((lastVisitedAt, new
                    {
                        url = metadata.Url,
                        mhtmlUrl = openUrl,
                        title = GetTitleFromUrl(metadata.Url),
                        lastVisited = lastVisitedAt.ToUnixTimeSeconds(),
                        visitCount = page is { VisitCount: > 0 }
                            ? page.VisitCount
                            : savedVisitCounts.GetValueOrDefault(metadata.Url)
                    }));
            }
        }

        return JsonSerializer.Serialize(pages
            .OrderByDescending(page => page.SortDate)
            .Select(page => page.Page));
    }

    private static Dictionary<string, int> LoadSavedVisitCounts()
    {
        try
        {
            var historyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Cachd",
                "navigation-history.json");
            if (!File.Exists(historyPath))
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            return (JsonSerializer.Deserialize<List<NavigationEvent>>(File.ReadAllText(historyPath)) ?? [])
                .GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not load saved visit counts: {ex.Message}");
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public string? GetSnapshotFileUrl(string url)
    {
        var snapshotPath = OfflineSnapshotResolver.FindSnapshotPath(_storageDirectory, url);
        if (snapshotPath is null)
            return null;

        var metadata = OfflineSnapshotResolver.ReadMetadata(snapshotPath);
        var htmlPath = OfflineSnapshotService.EnsureInteractiveHtml(
            snapshotPath,
            metadata is null ? "[]" : _formStateStore.Get(metadata.Url));
        if (htmlPath is null && MhtmlParser.IsChromiumErrorArchive(snapshotPath))
            return null;

        return CreateOfflineUrl(htmlPath ?? snapshotPath);
    }

    public bool SaveOfflineFormState(string url, string json)
        => _formStateStore.Save(url, json);

    public string GetOfflineFormStateJson(string url)
        => _formStateStore.Get(url);

    public void ClearOfflineFormState(string url)
        => _formStateStore.Clear(url);

    public string? GetOriginalUrlForSnapshot(string offlineUrl)
    {
        if (!Uri.TryCreate(offlineUrl, UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals("cachd-mhtml", StringComparison.OrdinalIgnoreCase))
            return null;

        var fileName = Uri.UnescapeDataString(uri.Host);
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        fileName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var path = Path.Combine(_storageDirectory, fileName);
        if (Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase))
            path = Path.ChangeExtension(path, ".mhtml");
        return OfflineSnapshotResolver.ReadMetadata(path)?.Url;
    }

    private static string CreateOfflineUrl(string path)
        => $"cachd-mhtml://{Uri.EscapeDataString(Path.GetFileName(path))}";

    private static string GetTitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host[4..]
            : uri.Host;

        return host switch
        {
            "github.com" => "GitHub",
            "youtube.com" => "YouTube",
            "spotify.com" => "Spotify",
            "google.com" => "Google",
            "vercel.com" => "Vercel",
            "wikipedia.org" => "Wikipedia",
            "chatgpt.com" => "ChatGPT",
            "reddit.com" => "Reddit",
            _ => host
        };
    }
}
