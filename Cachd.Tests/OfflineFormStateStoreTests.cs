using Cachd.Browser.Services;

namespace Cachd.Tests;

public sealed class OfflineFormStateStoreTests
{
    [Fact]
    public void SavesAndClearsStateByPageUrlIgnoringFragment()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CachdFormStateTests", Guid.NewGuid().ToString("N"));
        var store = new OfflineFormStateStore(directory);
        const string state = "[{\"id\":\"customer\",\"value\":\"Ada\"}]";

        try
        {
            Assert.True(store.Save("https://example.test/form?mode=edit#contact", state));
            Assert.Equal(state, store.Get("https://example.test/form?mode=edit"));
            Assert.Equal("[]", store.Get("file:///tmp/form"));

            store.Clear("https://example.test/form?mode=edit#contact");
            Assert.Equal("[]", store.Get("https://example.test/form?mode=edit"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RejectsInvalidJsonAndNonArrayPayloads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CachdFormStateTests", Guid.NewGuid().ToString("N"));
        var store = new OfflineFormStateStore(directory);

        Assert.False(store.Save("https://example.test/form", "not json"));
        Assert.False(store.Save("https://example.test/form", "{}"));
        Assert.Equal("[]", store.Get("https://example.test/form"));
        Assert.False(Directory.Exists(directory));
    }
}
