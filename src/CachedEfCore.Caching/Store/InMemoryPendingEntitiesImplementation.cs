using CachedEfCore.Cache.Store;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace CachedEfCore.Caching.Store
{
    public class InMemoryPendingEntitiesImplementation
    {
        private readonly IMemoryCache _memoryCache;
        private readonly object _pendingEntitiesLock;

        public InMemoryPendingEntitiesImplementation(IMemoryCache memoryCache, object pendingEntitiesLock)
        {
            _memoryCache = memoryCache;
            _pendingEntitiesLock = pendingEntitiesLock;
        }

        private sealed class InMemoryPendingEntities : IPendingEntities
        {
            private bool _removed;

            private readonly object _cacheLock;
            private readonly IMemoryCache _cache;

            public InMemoryPendingEntities(IMemoryCache cache, object cacheLock)
            {
                _cache = cache;
                _cacheLock = cacheLock;
            }

            public required IReadOnlyList<IEntityType> EntityTypes { get; init; }

            private void Remove()
            {
                if (_removed)
                {
                    return;
                }

                var cache = _cache;
                lock (_cacheLock)
                {
                    foreach (var item in EntityTypes)
                    {
                        if (cache.TryGetValue<PendingEntityCounter>(item, out var entry) && entry is not null)
                        {
                            if (--entry.References <= 0)
                            {
                                cache.Remove(item);
                            }
                        }
                    }
                }

                _removed = true;
            }

            public void Dispose()
            {
                GC.SuppressFinalize(this);
                Remove();
            }

            public ValueTask DisposeAsync()
            {
                GC.SuppressFinalize(this);
                Remove();
                return ValueTask.CompletedTask;
            }

            ~InMemoryPendingEntities()
            {
                Remove();
            }
        }

        [DebuggerDisplay("References: {References}")]
        private sealed class PendingEntityCounter
        {
            public required int References { get; set; }
        }
        private static readonly MemoryCacheEntryOptions _pendingEntityCacheEntryOptions = new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromSeconds(30),
            Priority = CacheItemPriority.High,
            Size = 0,
        };

        public IPendingEntities AddPendingEntities(IEnumerable<IEntityType> entitiesToAdd)
        {
            var memoryCache = _memoryCache;

            var entityTypesList = entitiesToAdd.TryGetNonEnumeratedCount(out var count)
                ? new List<IEntityType>(count)
                : new List<IEntityType>();

            lock (_pendingEntitiesLock)
            {
                foreach (var item in entitiesToAdd)
                {
                    if (memoryCache.TryGetValue<PendingEntityCounter>(item, out var entry) && entry is not null)
                    {
                        ++entry.References;
                    }
                    else
                    {
                        memoryCache.Set<PendingEntityCounter>(item, new PendingEntityCounter { References = 1 }, _pendingEntityCacheEntryOptions);
                    }

                    entityTypesList.Add(item);
                }
            }

            var result = new InMemoryPendingEntities(memoryCache, _pendingEntitiesLock)
            {
                EntityTypes = entityTypesList
            };

            return result;
        }

        public bool IsPending(IEntityType entityType)
        {
            lock (_pendingEntitiesLock)
            {
                if (_memoryCache.TryGetValue<PendingEntityCounter>(entityType, out var entry) && entry is not null)
                {
                    return entry.References > 0;
                }
                return false;
            }
        }

        public bool AnyIsPending(IEnumerable<IEntityType> entityTypes)
        {
            lock (_pendingEntitiesLock)
            {
                foreach (var entityType in entityTypes)
                {
                    if (_memoryCache.TryGetValue<PendingEntityCounter>(entityType, out var entry) && entry is not null && entry.References > 0)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public bool AnyIsPending(IList<IEntityType> entityTypes)
        {
            var count = entityTypes.Count;

            lock (_pendingEntitiesLock)
            {
                for (int i = 0; i < count; i++)
                {
                    var item = entityTypes[i];

                    if (_memoryCache.TryGetValue<PendingEntityCounter>(item, out var entry) && entry is not null && entry.References > 0)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }
}
