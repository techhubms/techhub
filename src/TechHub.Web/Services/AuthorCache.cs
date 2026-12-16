using TechHub.Core.Models;

namespace TechHub.Web.Services;

/// <summary>Shares the author list between requests without caching failures.</summary>
internal sealed class AuthorCache : IDisposable
{
    private static readonly TimeSpan _cacheDuration = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly Lock _sync = new();
    private readonly TimeProvider _timeProvider;
    private CacheEntry? _entry;
    private long _generation;

    public AuthorCache(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<AuthorSummary>> GetAsync(
        ITechHubApiClient apiClient, CancellationToken cancellationToken = default)
    {
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            long generation;
            lock (_sync)
            {
                if (_entry is { } entry && _timeProvider.GetUtcNow() < entry.ExpiresAt)
                {
                    return entry.Authors;
                }

                generation = _generation;
            }

            var authors = await apiClient.GetAuthorsAsync(cancellationToken)
                ?? throw new InvalidOperationException("The authors API returned no response.");

            lock (_sync)
            {
                if (generation == _generation)
                {
                    _entry = new CacheEntry(authors, _timeProvider.GetUtcNow().Add(_cacheDuration));
                }
            }

            return authors;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _generation++;
            _entry = null;
        }
    }

    public void Dispose()
    {
        _loadLock.Dispose();
    }

    private sealed record CacheEntry(IReadOnlyList<AuthorSummary> Authors, DateTimeOffset ExpiresAt);
}
