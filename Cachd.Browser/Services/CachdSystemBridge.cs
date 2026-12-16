using System.Text.Json;
using Cachd.Browser.Settings;

namespace Cachd.Browser.Services;

public sealed class CachdSystemBridge
{
    private readonly Func<Task<string>> _clearHistory;
    private readonly Func<Task<string>> _clearCache;
    private readonly Func<string> _getCachedPages;
    private readonly Func<string> _getMostVisitedSites;
    private readonly Func<string, string, bool> _saveOfflineFormState;
    private readonly Func<string, string> _getOfflineFormState;
    private readonly Action<string> _clearOfflineFormState;
    private readonly Action<string> _returnToOnline;
    private readonly Action<string> _networkLost;
    private readonly Func<int> _clearOfflineSnapshots;
    private readonly Action<string> _openInNewTab;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public CachdSystemBridge(
        Func<Task<string>> clearHistory,
        Func<Task<string>> clearCache,
        Func<string> getCachedPages,
        Func<string> getMostVisitedSites,
        Func<string, string, bool> saveOfflineFormState,
        Func<string, string> getOfflineFormState,
        Action<string> clearOfflineFormState,
        Action<string> returnToOnline,
        Action<string> networkLost,
        Func<int> clearOfflineSnapshots,
        Action<string> openInNewTab)
    {
        _clearHistory = clearHistory;
        _clearCache = clearCache;
        _getCachedPages = getCachedPages;
        _getMostVisitedSites = getMostVisitedSites;
        _saveOfflineFormState = saveOfflineFormState;
        _getOfflineFormState = getOfflineFormState;
        _clearOfflineFormState = clearOfflineFormState;
        _returnToOnline = returnToOnline;
        _networkLost = networkLost;
        _clearOfflineSnapshots = clearOfflineSnapshots;
        _openInNewTab = openInNewTab;
    }

    public string GetRecommendedMode()
        => SystemMemoryInfo.GetRecommendedMode();

    public double GetTotalRamGb()
        => Math.Round(
            SystemMemoryInfo.GetTotalRamBytes() / 1024d / 1024d / 1024d,
            1
        );

    public string GetSettingsJson()
    {
        return JsonSerializer.Serialize(
            App.CurrentSettings,
            JsonOptions
        );
    }

    public string SaveSettingsJson(string json)
    {
        var settings = JsonSerializer.Deserialize<CachdSettings>(
            json,
            JsonOptions
        );

        if (settings is null)
            throw new InvalidOperationException("Invalid settings.");

        App.SaveSettings(settings);

        return GetSettingsJson();
    }

    public Task<string> ClearBrowsingHistory()
        => _clearHistory();

    public Task<string> ClearBrowserCache()
        => _clearCache();

    public string GetCachedPagesJson()
        => _getCachedPages();

    public string GetMostVisitedSitesJson()
        => _getMostVisitedSites();

    public bool SaveOfflineFormState(string url, string json)
        => _saveOfflineFormState(url, json);

    public string GetOfflineFormStateJson(string url)
        => _getOfflineFormState(url);

    public void ClearOfflineFormState(string url)
        => _clearOfflineFormState(url);

    public void ReturnToOnline(string url)
        => _returnToOnline(url);

    public void NetworkLost(string url)
        => _networkLost(url);

    public int ClearOfflineSnapshots()
        => _clearOfflineSnapshots();

    public void OpenInNewTab(string url)
        => _openInNewTab(url);
}
