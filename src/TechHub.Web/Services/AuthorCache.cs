using TechHub.Core.Models;

namespace TechHub.Web.Services;

/// <summary>Shares the author list between requests without caching failures.</summary>
internal sealed class AuthorCache
{
    private static readonly TimeSpan _cacheDuration = TimeSpan.FromMinutes(5);
    private readonly Lock _sync = new();
    private readonly TimeProvider _timeProvider;
    private CacheEntry? _entry;
    private Task<IReadOnlyList<AuthorSummary>>? _loadTask;
    private long _generation;

    public AuthorCache(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<AuthorSummary>> GetAsync(
        ITechHubApiClient apiClient, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource? start = null;
        Task<IReadOnlyList<AuthorSummary>> load;
        lock (_sync)
        {
            if (_entry is { } entry && _timeProvider.GetUtcNow() < entry.ExpiresAt)
            {
                return entry.Authors;
            }

            if (_loadTask == null)
            {
                // Publish the task before the fetch can complete and clear it.
                start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _loadTask = LoadAsync(apiClient, _generation, start.Task);
            }

            load = _loadTask;
        }

        start?.SetResult();
        return await load.WaitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<AuthorSummary>> LoadAsync(
        ITechHubApiClient apiClient, long generation, Task start)
    {
        await start.ConfigureAwait(false);
        try
        {
            var authors = await apiClient.GetAuthorsAsync(CancellationToken.None).ConfigureAwait(false)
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
            lock (_sync)
            {
                if (generation == _generation)
                {
                    _loadTask = null;
                }
            }
        }
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _generation++;
            _entry = null;
            _loadTask = null;
        }
    }

    private sealed record CacheEntry(IReadOnlyList<AuthorSummary> Authors, DateTimeOffset ExpiresAt);
}
