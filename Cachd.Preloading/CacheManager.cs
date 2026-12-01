
namespace Cachd.Preloading;

public sealed class CacheManager
{
    private readonly object _lock = new();

    private int _maxCachedPages;
    private TimeSpan _cacheExpiration;

    private readonly Dictionary<string, CachedPage> _pages =
        new(StringComparer.Ordinal);

    public CacheManager(int maxCachedPages = 30)
    {
        if (maxCachedPages < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCachedPages));

        _maxCachedPages = maxCachedPages;
        _cacheExpiration = TimeSpan.FromHours(24);
    }

    public CacheManager(ResourceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        _maxCachedPages = profile.MaxCachedPages;
        _cacheExpiration = profile.CacheExpiration;
    }

    public int MaxCachedPages
    {
        get
        {
            lock (_lock)
                return _maxCachedPages;
        }
    }

    public IReadOnlyCollection<CachedPage> Pages
    {
        get
        {
            lock (_lock)
            {
                ExpireOldPagesInternal(DateTimeOffset.UtcNow);

                return _pages.Values
                    .Select(ClonePage)
                    .ToArray();
            }
        }
    }

    public void SetProfile(ResourceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_lock)
        {
            _maxCachedPages = profile.MaxCachedPages;
            _cacheExpiration = profile.CacheExpiration;

            ExpireOldPagesInternal(DateTimeOffset.UtcNow);
            TrimToCapacity();
        }
    }

    public void AddCandidate(string url, double predictionScore)
    {
        if (!TryNormalizeUrl(url, out var normalizedUrl))
            return;

        lock (_lock)
        {
            ExpireOldPagesInternal(DateTimeOffset.UtcNow);

            if (_pages.TryGetValue(normalizedUrl, out var existing))
            {
                existing.PredictionScore = predictionScore;

                if (existing.Status == CacheStatus.Expired)
                {
                    existing.Status = CacheStatus.Candidate;
                    existing.FirstPreloadedAt = null;
                    existing.LastPreloadedAt = null;
                    existing.LastVisitedAt = null;
                    existing.VisitCount = 0;
                }

                return;
            }

            EnsureCapacity();

            _pages[normalizedUrl] = new CachedPage
            {
                Url = normalizedUrl,
                PredictionScore = predictionScore,
                Status = CacheStatus.Candidate
            };
        }
    }

    public void MarkPreloaded(
        string url,
        DateTimeOffset? currentTime = null)
    {
        if (!TryNormalizeUrl(url, out var normalizedUrl))
            return;

        lock (_lock)
        {
            if (!_pages.TryGetValue(normalizedUrl, out var page))
                return;

            var now = currentTime ?? DateTimeOffset.UtcNow;

            page.FirstPreloadedAt ??= now;
            page.LastPreloadedAt = now;
            page.Status = CacheStatus.Active;

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Cache] Activated: {page.Url}");
        }
    }

    public void MarkVisited(
        string url,
        DateTimeOffset? currentTime = null)
    {
        if (!TryNormalizeUrl(url, out var normalizedUrl))
            return;

        lock (_lock)
        {
            ExpireOldPagesInternal(DateTimeOffset.UtcNow);

            if (!_pages.TryGetValue(normalizedUrl, out var page))
            {
                EnsureCapacity();

                page = new CachedPage
                {
                    Url = normalizedUrl,
                    Status = CacheStatus.Active,
                    FirstPreloadedAt = currentTime ?? DateTimeOffset.UtcNow,
                    LastPreloadedAt = currentTime ?? DateTimeOffset.UtcNow
                };

                _pages[normalizedUrl] = page;

                System.Diagnostics.Debug.WriteLine(
                    $"[Cachd Cache] Added visited page: {page.Url}");
            }

            page.LastVisitedAt = currentTime ?? DateTimeOffset.UtcNow;
            page.VisitCount++;
            page.Status = CacheStatus.Active;

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Cache] Visited: {page.Url} | Count: {page.VisitCount}");
        }
    }

    public void ClearVisitHistory()
    {
        lock (_lock)
        {
            foreach (var page in _pages.Values)
            {
                page.LastVisitedAt = null;
                page.VisitCount = 0;
            }
        }
    }

    public CachedPage? GetPage(string url)
    {
        if (!TryNormalizeUrl(url, out var normalizedUrl))
            return null;

        lock (_lock)
        {
            ExpireOldPagesInternal(DateTimeOffset.UtcNow);

            return _pages.TryGetValue(normalizedUrl, out var page)
                ? ClonePage(page)
                : null;
        }
    }

    public void MarkExpired(string url)
    {
        if (!TryNormalizeUrl(url, out var normalizedUrl))
            return;

        lock (_lock)
        {
            if (_pages.TryGetValue(normalizedUrl, out var page))
                page.Status = CacheStatus.Expired;
        }
    }

    public int MarkInactivePagesExpired(
        TimeSpan inactivityLimit,
        DateTimeOffset? currentTime = null)
    {
        if (inactivityLimit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inactivityLimit));

        var now = currentTime ?? DateTimeOffset.UtcNow;
        var expiredCount = 0;

        lock (_lock)
        {
            foreach (var page in _pages.Values)
            {
                if (page.Status != CacheStatus.Active)
                    continue;

                var lastActivity = GetLastActivity(page);

                if (lastActivity == DateTimeOffset.MinValue)
                    continue;

                if (now - lastActivity < inactivityLimit)
                    continue;

                page.Status = CacheStatus.Expired;
                expiredCount++;
            }
        }

        System.Diagnostics.Debug.WriteLine(
            $"[Cachd Cache] Marked as expired: {expiredCount}");

        return expiredCount;
    }

    public void RemoveExpired()
    {
        lock (_lock)
        {
            RemoveExpiredInternal();
        }
    }

    private void EnsureCapacity()
    {
        RemoveExpiredInternal();

        while (_pages.Count >= _maxCachedPages)
        {
            var victim = _pages.Values
                .Where(p => p.Status == CacheStatus.Candidate)
                .OrderBy(p => p.PredictionScore)
                .ThenBy(GetLastActivity)
                .FirstOrDefault();

            victim ??= _pages.Values
                .OrderBy(GetLastActivity)
                .FirstOrDefault();

            if (victim is null)
                break;

            _pages.Remove(victim.Url);

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Cache] Evicted: {victim.Url}");
        }
    }

    private void TrimToCapacity()
    {
        RemoveExpiredInternal();

        while (_pages.Count > _maxCachedPages)
        {
            var victim = _pages.Values
                .Where(p => p.Status == CacheStatus.Candidate)
                .OrderBy(p => p.PredictionScore)
                .ThenBy(GetLastActivity)
                .FirstOrDefault();

            victim ??= _pages.Values
                .OrderBy(GetLastActivity)
                .First();

            _pages.Remove(victim.Url);

            System.Diagnostics.Debug.WriteLine(
                $"[Cachd Cache] Evicted after profile change: {victim.Url}");
        }
    }

    private void ExpireOldPagesInternal(DateTimeOffset now)
    {
        foreach (var page in _pages.Values)
        {
            if (page.Status != CacheStatus.Active)
                continue;

            var lastActivity = GetLastActivity(page);

            if (lastActivity == DateTimeOffset.MinValue)
                continue;

            if (now - lastActivity >= _cacheExpiration)
                page.Status = CacheStatus.Expired;
        }
    }

    private void RemoveExpiredInternal()
    {
        var expiredUrls = _pages
            .Where(pair => pair.Value.Status == CacheStatus.Expired)
            .Select(pair => pair.Key)
            .ToList();

        foreach (var url in expiredUrls)
            _pages.Remove(url);
    }

    private static DateTimeOffset GetLastActivity(CachedPage page)
    {
        return page.LastVisitedAt
            ?? page.LastPreloadedAt
            ?? page.FirstPreloadedAt
            ?? DateTimeOffset.MinValue;
    }

    private static CachedPage ClonePage(CachedPage page)
    {
        return new CachedPage
        {
            Url = page.Url,
            FirstPreloadedAt = page.FirstPreloadedAt,
            LastPreloadedAt = page.LastPreloadedAt,
            LastVisitedAt = page.LastVisitedAt,
            VisitCount = page.VisitCount,
            PredictionScore = page.PredictionScore,
            Status = page.Status
        };
    }

    private static bool TryNormalizeUrl(
        string url,
        out string normalizedUrl)
    {
        normalizedUrl = string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme is not ("http" or "https"))
            return false;

        normalizedUrl = uri.AbsoluteUri;
        return true;
    }
}
