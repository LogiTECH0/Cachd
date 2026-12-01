using System.Text.Json;
using Cachd.Browser.Settings;

namespace Cachd.Browser.Services;

public sealed class CachdSystemBridge
{
    private readonly Func<Task<string>> _clearHistory;
    private readonly Func<Task<string>> _clearCache;
    private readonly Func<string> _getCachedPages;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public CachdSystemBridge(
        Func<Task<string>> clearHistory,
        Func<Task<string>> clearCache,
        Func<string> getCachedPages)
    {
        _clearHistory = clearHistory;
        _clearCache = clearCache;
        _getCachedPages = getCachedPages;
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
}
