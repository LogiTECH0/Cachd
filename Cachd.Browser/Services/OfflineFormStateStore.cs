using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cachd.Browser.Services;

internal sealed class OfflineFormStateStore
{
    private const int MaxJsonLength = 900_000;
    private readonly string _directory;

    public OfflineFormStateStore(string directory)
    {
        _directory = directory;
    }

    public bool Save(string url, string json)
    {
        if (!TryGetKey(url, out var key)
            || string.IsNullOrWhiteSpace(json)
            || json.Length > MaxJsonLength)
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return false;

            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, key + ".json");
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, json, Encoding.UTF8);
            File.Move(temporaryPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not save form state: {ex.Message}");
            return false;
        }
    }

    public string Get(string url)
    {
        if (!TryGetKey(url, out var key))
            return "[]";

        var path = Path.Combine(_directory, key + ".json");
        if (!File.Exists(path))
            return "[]";

        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                && json.Length <= MaxJsonLength
                    ? json
                    : "[]";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not read form state: {ex.Message}");
            return "[]";
        }
    }

    public void Clear(string url)
    {
        if (!TryGetKey(url, out var key))
            return;

        var path = Path.Combine(_directory, key + ".json");
        if (File.Exists(path))
            File.Delete(path);
    }

    public void ClearAll()
    {
        if (!Directory.Exists(_directory))
            return;

        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Cachd Offline] Could not clear saved form state: {ex.Message}");
            }
        }
    }

    private static bool TryGetKey(string url, out string key)
    {
        key = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            return false;

        var normalizedUrl = uri.GetLeftPart(UriPartial.Path) + uri.Query;
        key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)));
        return true;
    }
}
