using Caching.Framework.Abstractions;
using Microsoft.Extensions.Caching.Memory;

namespace Caching.Framework.Memory;

/// <summary>Thread-safe in-process cache client backed by <see cref="IMemoryCache" />.</summary>
public sealed class MemoryCacheClient(IMemoryCache memoryCache) : ICacheClient
{
    // Shared stripes synchronize clients backed by the same memory cache.
    private static readonly object[] Gates = Enumerable.Range(0, 256).Select(_ => new object()).ToArray();
    private static object Gate(string key) => Gates[(int)((uint)key.GetHashCode() % (uint)Gates.Length)];
    private static object LeaseKey(string key) => (typeof(MemoryCacheClient), key);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    public Task SetAsync<T>(string key, T value, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();

        options ??= CacheEntryOptions.NeverExpire;
        var expiresAt = options.TimeToLive is { } ttl ? DateTimeOffset.UtcNow.Add(ttl) : (DateTimeOffset?)null;
        var entry = new CacheItem<T>(key, value, expiresAt, options.Region);
        var memoryOptions = new MemoryCacheEntryOptions();
        if (options.TimeToLive is { } timeToLive)
        {
            memoryOptions.AbsoluteExpirationRelativeToNow = timeToLive;
        }

        var cacheKey = BuildKey(key, options.Region);
        lock (Gate(cacheKey))
        {
            memoryCache.Remove(LeaseKey(cacheKey));
            memoryCache.Set(cacheKey, entry, memoryOptions);
        }
        return Task.CompletedTask;
    }

    public Task<CacheItem<T>?> GetAsync<T>(string key, string? region = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(memoryCache.TryGetValue<CacheItem<T>>(BuildKey(key, region), out var item) ? item : null);
    }

    public async Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, CacheEntryOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);
        cancellationToken.ThrowIfCancellationRequested();
        var cacheKey = BuildKey(key, options?.Region);
        var lease = Guid.NewGuid();
        lock (Gate(cacheKey))
        {
            if (memoryCache.TryGetValue<CacheItem<T>>(cacheKey, out var cached) && cached is not null)
                return cached.Value;

            // A newer miss supersedes an older fill. No lock is held during I/O.
            memoryCache.Set(LeaseKey(cacheKey), lease, LeaseDuration);
        }

        try
        {
            var value = await factory(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (Gate(cacheKey))
            {
                if (memoryCache.TryGetValue<Guid>(LeaseKey(cacheKey), out var active) && active == lease)
                    SetAsync(key, value, options, cancellationToken).GetAwaiter().GetResult();
            }
            return value;
        }
        finally
        {
            lock (Gate(cacheKey))
            {
                if (memoryCache.TryGetValue<Guid>(LeaseKey(cacheKey), out var active) && active == lease)
                    memoryCache.Remove(LeaseKey(cacheKey));
            }
        }
    }

    public Task<bool> RemoveAsync(string key, string? region = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        cancellationToken.ThrowIfCancellationRequested();
        var cacheKey = BuildKey(key, region);
        lock (Gate(cacheKey))
        {
            memoryCache.Remove(LeaseKey(cacheKey));
            memoryCache.Remove(cacheKey);
        }
        return Task.FromResult(true);
    }

    private static string BuildKey(string key, string? region) => string.IsNullOrWhiteSpace(region) ? key : $"{region}:{key}";
}
