using System.Net.Http;
using System.Net.NetworkInformation;

namespace Cachd.Browser.Services;

internal static class InternetConnectivityChecker
{
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(2)
    };

    public static async Task<bool> IsInternetAvailableAsync()
    {
        if (!NetworkInterface.GetIsNetworkAvailable())
            return false;

        var probes = await Task.WhenAll(
            ProbeMicrosoftAsync(),
            ProbeGoogleAsync());
        return probes.Any(available => available);
    }

    private static async Task<bool> ProbeMicrosoftAsync()
    {
        try
        {
            var url = $"http://www.msftconnecttest.com/connecttest.txt?cachd={Guid.NewGuid():N}";
            using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseContentRead);
            if (!response.IsSuccessStatusCode)
                return false;

            var content = await response.Content.ReadAsStringAsync();
            return content.Trim().Equals("Microsoft Connect Test", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ProbeGoogleAsync()
    {
        try
        {
            using var response = await Client.GetAsync(
                "https://www.google.com/generate_204",
                HttpCompletionOption.ResponseHeadersRead);
            return (int)response.StatusCode == 204;
        }
        catch
        {
            return false;
        }
    }
}
