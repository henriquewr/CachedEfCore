using CachedEfCore.Cache.Metrics;
using CachedEfCore.Cache.Store;
using CachedEfCore.Caching.Store;
using CachedEfCore.DependencyManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CachedEfCore.Caching.InMemory.Store
{
    public class DbQueryCacheInMemoryInternalStore
    {
        internal readonly Dictionary<DbContextId, CancellationTokenSource> _dbContextDependentKeys = new(0);
        internal readonly Dictionary<IEntityType, CancellationTokenSource> _entityTypeKeys = new();
        private readonly ConcurrentDictionary<IEntityType, StrongBox<uint>> _entityTypeVersions = new();

        private readonly object _transactions = new();
        private readonly InMemoryPendingEntitiesImplementation _inMemoryPendingEntitiesImplementation;
        private readonly IMemoryCache _cache;
        private readonly MemoryCacheEntryOptions _memoryCacheEntryOptions;

        public DbQueryCacheInMemoryInternalStore(IMemoryCache cache, 
            InMemoryPendingEntitiesImplementation inMemoryPendingEntitiesImplementation, 
            MemoryCacheEntryOptions memoryCacheEntryOptions)
        {
            _cache = cache;
            _inMemoryPendingEntitiesImplementation = inMemoryPendingEntitiesImplementation;
            _memoryCacheEntryOptions = memoryCacheEntryOptions;
        }

        private record class TransactionKey(Guid TransactionId);

        private readonly static MemoryCacheEntryOptions _transactionCacheEntryOptions = new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(5),
            Priority = CacheItemPriority.High,
            Size = 0,
        };

        private sealed record class InMemoryKeyWithTransaction(IDbQueryCacheKey Key, Guid TransactionId);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static object GetKey(IDbQueryCacheKey existingKey, Guid? transactionId)
        {
            return transactionId.HasValue
                ? new InMemoryKeyWithTransaction(existingKey, transactionId.Value)
                : existingKey;
        }

        public void RemoveAllByTransactionId(Guid transactionId)
        {
            var key = new TransactionKey(transactionId);

            lock (_transactions)
            {
                if (_cache.TryGetValue<CancellationTokenSource>(key, out var cts) && cts is not null)
                {
                    cts.Cancel();
                    cts.Dispose();

                    _cache.Remove(key);
                }
            }
        }

        public void RemoveAllDbContextDependent(DbContextId dbContextId)
        {
            lock (_dbContextDependentKeys)
            {
                if (_dbContextDependentKeys.Remove(dbContextId, out var cts))
                {
                    cts.Cancel();
                    cts.Dispose();
                }
            }
        }

        public void RemoveAll()
        {
            lock (_entityTypeKeys)
            {
                foreach (var item in _entityTypeKeys)
                {
                    item.Value.Cancel();
                    item.Value.Dispose();
                }
                _entityTypeKeys.Clear();

                _entityTypeVersions.Clear();
            }

            lock (_dbContextDependentKeys)
            {
                foreach (var item in _dbContextDependentKeys)
                {
                    item.Value.Cancel();
                    item.Value.Dispose();
                }
                _dbContextDependentKeys.Clear();
            }
        }

        public void RemoveRootEntities(HashSet<IEntityType> entitiesToRemove, DbContext dbContext)
        {
            var typesToRemove = new HashSet<IEntityType>(32);

            var dependencyManager = dbContext.GetService<EntityDependency>();

            foreach (var typeToRemove in entitiesToRemove)
            {
                typesToRemove.UnionWith(dependencyManager.GetUpperRelatedEntities(typeToRemove));
            }

            RemoveDependentEntities(typesToRemove);
        }

        public void RemoveDependentEntities(IEnumerable<IEntityType> entitiesToRemove)
        {
            var l_typeKeys = _entityTypeKeys;
            var l_typeVersions = _entityTypeVersions;

            lock (_entityTypeKeys)
            {
                foreach (var item in entitiesToRemove)
                {
                    if (l_typeKeys.Remove(item, out var cts))
                    {
                        cts.Cancel();
                        cts.Dispose();
                    }

                    if (l_typeVersions.TryGetValue(item, out var strongBox))
                    {
                        unchecked
                        {
                            ++strongBox.Value;
                        }
                    }
                    else
                    {
                        l_typeVersions.TryAdd(item, new StrongBox<uint> { Value = 0 });
                    }
                }
            }

        }

        public IPendingEntities AddPendingEntities(IEnumerable<IEntityType> entitiesToAdd)
        {
            var pendingEntities = _inMemoryPendingEntitiesImplementation.AddPendingEntities(entitiesToAdd);
            return pendingEntities;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T? GetCached<T>(DbContext dbContext, IDbQueryCacheKey key, IDbQueryCacheMetrics metrics)
        {
            var transactionId = dbContext.Database.CurrentTransaction?.TransactionId;
            var inMemoryKey = GetKey(key, transactionId);

            if (_cache.TryGetValue<T>(inMemoryKey, out var cachedValue))
            {
                metrics.ReportCacheHit();
                return cachedValue!;
            }

            metrics.ReportCacheMiss();

            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddToCache(DbContext dbContext, IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, object? dataToCache)
        {
            var inMemoryKey = GetKey(key, transactionId);

            var entityTypesList = GetIList(entityTypes);

            var versionsRentedArray = ArrayPool<VersionsRef>.Shared.Rent(entityTypesList.Count);

            try
            {
                FillVersions(entityTypesList, versionsRentedArray);

                InternalAddToCache(dbContext, entityTypesList, versionsRentedArray, inMemoryKey, key.DependentDbContext, transactionId, dataToCache);
            }
            finally
            {
                ArrayPool<VersionsRef>.Shared.Return(versionsRentedArray);
            }
        }
        
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InternalAddToCache(DbContext dbContext,
            IList<IEntityType> entityTypes,
            VersionsRef[] entityVersions, 
            object cacheKey,
            DbContextId? dependentDbContext, 
            Guid? transactionId, 
            object? dataToCache)
        {
            var cacheEntry = _cache.CreateEntry(cacheKey).SetOptions(_memoryCacheEntryOptions);
            cacheEntry.Value = dataToCache;

            lock (_entityTypeKeys)
            {
                bool canDispose = true;

                var cancellationTokenSource = new CancellationTokenSource();
                var cancellationChangeToken = new CancellationChangeToken(cancellationTokenSource.Token);

                var count = entityTypes.Count;
                for (int i = 0; i < count; i++)
                {
                    var item = entityTypes[i];

                    ref var cts = ref CollectionsMarshal.GetValueRefOrAddDefault(_entityTypeKeys, item, out var exists);
                    if (!exists || cts!.IsCancellationRequested)
                    {
                        canDispose = false;
                        cts = cancellationTokenSource;
                        cacheEntry.AddExpirationToken(cancellationChangeToken);
                    }
                    else
                    {
                        cacheEntry.AddExpirationToken(new CancellationChangeToken(cts!.Token));
                    }
                }

                if (canDispose)
                {
                    cancellationTokenSource.Dispose();
                }
            }

            if (dataToCache is not null && dependentDbContext.HasValue)
            {
                // if dataToCache is null the object is not really dependent to the DbContext instance

                var dbContextId = dependentDbContext.Value;
                lock (_dbContextDependentKeys)
                {
                    ref var cts = ref CollectionsMarshal.GetValueRefOrAddDefault(_dbContextDependentKeys, dbContextId, out var exists);
                    if (!exists)
                    {
                        cts = new CancellationTokenSource();
                    }
                    cacheEntry.AddExpirationToken(new CancellationChangeToken(cts!.Token));
                }
            }

            if (transactionId.HasValue)
            {
                var transactionIdVal = transactionId.Value;
                var transactionKey = new TransactionKey(transactionIdVal);

                lock (_transactions)
                {
                    var cts = _cache.GetOrCreate(transactionKey, static entry => new CancellationTokenSource(), _transactionCacheEntryOptions)!;

                    cacheEntry.AddExpirationToken(new CancellationChangeToken(cts.Token));
                }
            }

            if (IsSameVersion(entityTypes, entityVersions))
            {
                cacheEntry.Dispose();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetOrAdd<T>(DbContext dbContext, IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<T> create, IDbQueryCacheMetrics metrics)
        {
            var entityTypesList = GetIList(entityTypes);

            if (_inMemoryPendingEntitiesImplementation.AnyIsPending(entityTypesList))
            {
                metrics.ReportCachePending();
                var value = create();
                return value;
            }

            var inMemoryKey = GetKey(key, transactionId);

            if (_cache.TryGetValue<T>(inMemoryKey, out var cachedValue))
            {
                metrics.ReportCacheHit();
                return cachedValue!;
            }

            var versionsRentedArray = ArrayPool<VersionsRef>.Shared.Rent(entityTypesList.Count);

            try
            {
                FillVersions(entityTypesList, versionsRentedArray);
                var createdValue = create();
                metrics.ReportCacheMiss();

                InternalAddToCache(dbContext, entityTypesList, versionsRentedArray, inMemoryKey, key.DependentDbContext, transactionId, createdValue);

                return createdValue;
            }
            finally
            {
                ArrayPool<VersionsRef>.Shared.Return(versionsRentedArray);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public async ValueTask<T> GetOrAddAsync<T>(DbContext dbContext, IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<Task<T>> create, IDbQueryCacheMetrics metrics)
        {
            var entityTypesList = GetIList(entityTypes);

            if (_inMemoryPendingEntitiesImplementation.AnyIsPending(entityTypesList))
            {
                var valueTask = create().ConfigureAwait(false);
                metrics.ReportCachePending();

                var value = await valueTask;
                return value;
            }

            var inMemoryKey = GetKey(key, transactionId);

            if (_cache.TryGetValue<T>(inMemoryKey, out var cachedValue))
            {
                metrics.ReportCacheHit();
                return cachedValue!;
            }

            var versionsRentedArray = ArrayPool<VersionsRef>.Shared.Rent(entityTypesList.Count);

            try
            {
                FillVersions(entityTypesList, versionsRentedArray);
                var createdValue = await create().ConfigureAwait(false);
                metrics.ReportCacheMiss();

                InternalAddToCache(dbContext, entityTypesList, versionsRentedArray, inMemoryKey, key.DependentDbContext, transactionId, createdValue);

                return createdValue;
            }
            finally
            {
                ArrayPool<VersionsRef>.Shared.Return(versionsRentedArray);
            }
        }

        private static IList<IEntityType> GetIList(IEnumerable<IEntityType> entityTypes)
            => entityTypes is IList<IEntityType> iList
                ? iList
                : entityTypes.ToArray();

        private readonly struct VersionsRef
        {
            public readonly required uint? Version { get; init; }
            public readonly required StrongBox<uint>? RefVersion { get; init; }
        }

        private void FillVersions(IList<IEntityType> entityTypesList, VersionsRef[] versions)
        {
            var count = entityTypesList.Count;
            var typeVersions = _entityTypeVersions;

            if (versions.Length < count)
            {
                // prove to the jit that this code is unreachable, so it can optimize the code better
                throw new UnreachableException();
            }

            for (var i = 0; i < count; i++)
            {
                var item = entityTypesList[i];

                var typeVersion = typeVersions.GetValueOrDefault(item);

                versions[i] = new VersionsRef
                {
                    Version = typeVersion?.Value,
                    RefVersion = typeVersion,
                };
            }
        }

        private bool IsSameVersion(IList<IEntityType> entityTypes, VersionsRef[] entityVersions)
        {
            var count = entityTypes.Count;

            if (entityVersions.Length < count)
            {
                // prove to the jit that this code is unreachable, so it can optimize the code better
                throw new UnreachableException();
            }

            for (int i = 0; i < count; i++)
            {
                var entity = entityTypes[i];
                var versions = entityVersions[i];

                if (!IsSameVersion(_entityTypeVersions, entity, versions.Version, versions.RefVersion))
                {
                    return false;
                }
            }

            return true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static bool IsSameVersion(ConcurrentDictionary<IEntityType, StrongBox<uint>> typeVersions, IEntityType key, uint? currentVersion, StrongBox<uint>? typeVersionValueRef)
            {
                return currentVersion.HasValue && typeVersionValueRef is not null
                    ? currentVersion.Value == typeVersionValueRef.Value
                    : !typeVersions.ContainsKey(key);
            }
        }
    }
}