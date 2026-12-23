using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// Cache wrapper over <see cref="IMemoryCache"/> that requires the caller's <see cref="ICallerScope"/>
/// on every operation, embedding <see cref="ICallerScope.ReadScopeFingerprint"/> in the cache key.
/// Two callers with different read visibility rules can never share an entry.
/// </summary>
public sealed class ScopedMemoryCache(IMemoryCache cache)
{
    public async Task<T> GetOrCreateAsync<T>(
        ICallerScope scope,
        string key,
        TimeSpan absoluteExpirationRelativeToNow,
        Func<Task<T>> factory)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(factory);

        var scopedKey = BuildKey(scope, key);
        if (cache.TryGetValue(scopedKey, out T? existing) && existing is not null)
            return existing;

        var value = await factory();
        if (value is not null)
            cache.Set(scopedKey, value, absoluteExpirationRelativeToNow);
        return value;
    }

    public bool TryGetValue<T>(ICallerScope scope, string key, out T? value)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(key);
        return cache.TryGetValue(BuildKey(scope, key), out value);
    }

    public void Set<T>(ICallerScope scope, string key, T value, TimeSpan absoluteExpirationRelativeToNow)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(key);
        cache.Set(BuildKey(scope, key), value, absoluteExpirationRelativeToNow);
    }

    public void Remove(ICallerScope scope, string key)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrEmpty(key);
        cache.Remove(BuildKey(scope, key));
    }

    private static ScopedCacheKey BuildKey(ICallerScope scope, string key)
        => new(scope.ReadScopeFingerprint, key);

    private readonly record struct ScopedCacheKey(string ReadScopeFingerprint, string Key);
}
