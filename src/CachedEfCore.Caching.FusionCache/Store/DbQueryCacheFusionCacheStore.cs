using CachedEfCore.Cache.Metrics;
using CachedEfCore.Cache.Store;
using CachedEfCore.Caching.Store;
using CachedEfCore.DependencyManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ZiggyCreatures.Caching.Fusion;

namespace CachedEfCore.Caching.FusionCache.Store
{
    public class DbQueryCacheFusionCacheStore : IDbQueryCacheStore
    {
        private readonly DbContext _dbContext;
        private readonly IFusionCache _fusionCache;
        private readonly IDbQueryCacheMetrics _metrics;
        private readonly InMemoryPendingEntitiesImplementation _inMemoryPendingEntitiesImplementation;

        private readonly string _dbContextCacheTag;

        private static string GetTransactionCacheTag(in Guid transactionId)
            => $"Tran:{transactionId}";
        private static string GetDbContextCacheTag(in DbContextId dbContextId)
            => $"DbCtx:{dbContextId}";

        private static string GetEntityCacheTag(IEntityType entity)
            => $"Ent:{entity.Name}";

        public DbQueryCacheFusionCacheStore(DbContext dbContext,
            IFusionCache fusionCache,
            IDbQueryCacheMetrics metrics,
            InMemoryPendingEntitiesImplementation inMemoryPendingEntitiesImplementation)
        {
            _fusionCache = fusionCache;
            _dbContext = dbContext;
            _dbContextCacheTag = GetDbContextCacheTag(dbContext.ContextId);
            _metrics = metrics;
            _inMemoryPendingEntitiesImplementation = inMemoryPendingEntitiesImplementation;
        }

        private sealed record class FusionCacheKeyWithTransaction(IDbQueryCacheKey Key, Guid TransactionId)
        {
            public override string ToString()
            {
                var keyString = Key.Stringify();

                var keyStringLength = keyString.Length;
                var lengthDigits = keyStringLength == 0 ? 1 : (int)Math.Log10(keyStringLength) + 1;

                var createdKey = string.Create(
                    36 + 1 + lengthDigits + 1 + keyString.Length,
                    (TransactionId, KeyString: keyString),
                    static (span, state) =>
                    {
                        var written = 0;
                        state.TransactionId.TryFormat(span, out written);
                        span[written++] = '|';
                        state.KeyString.Length.TryFormat(span.Slice(written), out var keyStringLengthWritten, provider: CultureInfo.InvariantCulture);
                        written += keyStringLengthWritten;
                        span[written++] = '|';
                        state.KeyString.AsSpan().CopyTo(span.Slice(written));
                    });

                Debug.Assert(createdKey == $"{TransactionId}|{keyString.Length}|{keyString}");

                return createdKey;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string GetKey(IDbQueryCacheKey existingKey, Guid? transactionId)
        {
            return transactionId.HasValue
                ? new FusionCacheKeyWithTransaction(existingKey, transactionId.Value).ToString()
                : existingKey.Stringify();
        }

        // we skip distributed cache and notifications, as no value dependending on the DbContext reaches L2
        private static readonly FusionCacheEntryOptions _resetOptions = new FusionCacheEntryOptions().SetSkipDistributedCache(true, true);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Reset()
            => _fusionCache.RemoveByTag(_dbContextCacheTag, _resetOptions);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ValueTask ResetAsync(CancellationToken cancellationToken = default)
            => _fusionCache.RemoveByTagAsync(_dbContextCacheTag, _resetOptions, token: cancellationToken);

        public void Dispose()
        {
            Reset();

            GC.SuppressFinalize(this);
        }

        public async ValueTask DisposeAsync()
        {
            await ResetAsync().ConfigureAwait(false);

            GC.SuppressFinalize(this);
        }

        ~DbQueryCacheFusionCacheStore()
        {
            try
            {
                Reset();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void ResetState() => Reset();

        public async Task ResetStateAsync(CancellationToken cancellationToken = default)
        {
            await ResetAsync(cancellationToken).ConfigureAwait(false);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAllByTransactionId(Guid transactionId)
        {
            _fusionCache.RemoveByTag(GetTransactionCacheTag(transactionId));
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask RemoveAllByTransactionIdAsync(Guid transactionId)
        {
            return _fusionCache.RemoveByTagAsync(GetTransactionCacheTag(transactionId));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveAllDbContextDependent(DbContextId dbContextId)
        {
            _fusionCache.RemoveByTag(GetDbContextCacheTag(dbContextId));
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask RemoveAllDbContextDependentAsync(DbContextId dbContextId)
        {
            return _fusionCache.RemoveByTagAsync(GetDbContextCacheTag(dbContextId));
        }

        public void RemoveAll()
        {
            _fusionCache.Clear();
        }
        public ValueTask RemoveAllAsync()
        {
            return _fusionCache.ClearAsync();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveRootEntities(HashSet<IEntityType> entitiesToRemove)
        {
            var typesToRemove = new HashSet<IEntityType>(32);

            var dependencyManager = _dbContext.GetService<EntityDependency>();

            foreach (var typeToRemove in entitiesToRemove)
            {
                typesToRemove.UnionWith(dependencyManager.GetUpperRelatedEntities(typeToRemove));
            }

            RemoveDependentEntities(typesToRemove);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask RemoveRootEntitiesAsync(HashSet<IEntityType> entitiesToRemove)
        {
            var typesToRemove = new HashSet<IEntityType>(32);

            var dependencyManager = _dbContext.GetService<EntityDependency>();

            foreach (var typeToRemove in entitiesToRemove)
            {
                typesToRemove.UnionWith(dependencyManager.GetUpperRelatedEntities(typeToRemove));
            }

            return RemoveDependentEntitiesAsync(typesToRemove);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RemoveDependentEntities(IEnumerable<IEntityType> entitiesToRemove)
        {
            var tags = entitiesToRemove.Select(GetEntityCacheTag);

            _fusionCache.RemoveByTag(tags);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask RemoveDependentEntitiesAsync(IEnumerable<IEntityType> entitiesToRemove)
        {
            var tags = entitiesToRemove.Select(GetEntityCacheTag);

            return _fusionCache.RemoveByTagAsync(tags);
        }

        public IPendingEntities AddPendingEntities(IEnumerable<IEntityType> entitiesToAdd)
        {
            var pendingEntities = _inMemoryPendingEntitiesImplementation.AddPendingEntities(entitiesToAdd);
            return pendingEntities;
        }

        public ValueTask<IPendingEntities> AddPendingEntitiesAsync(IEnumerable<IEntityType> entitiesToAdd)
        {
            return new(AddPendingEntities(entitiesToAdd));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private (bool SkipDistributedAndNotifications, string[] Tags) GetMetadata(IList<IEntityType> entityTypes, Guid? transactionId, DbContextId? dependentDbContext)
        {
            string[] tags;

            if (ShoudSkipDistributed(transactionId, dependentDbContext))
            {
                // we don't bother to check if dataToCache is null to prevent calling l2 cache on every dispose/reset

                if (transactionId.HasValue)
                {
                    tags = new string[entityTypes.Count + 2];
                    tags[0] = _dbContextCacheTag;
                    tags[1] = GetTransactionCacheTag(transactionId.Value);
                    SetEntityTypes(tags.AsSpan(2), entityTypes);
                }
                else
                {
                    tags = new string[entityTypes.Count + 1];
                    tags[0] = _dbContextCacheTag;
                    SetEntityTypes(tags.AsSpan(1), entityTypes);
                }

                return (true, tags);
            }
            else
            {
                tags = new string[entityTypes.Count];
                SetEntityTypes(tags, entityTypes);

                return (false, tags);
            }

            void SetEntityTypes(Span<string> array, IList<IEntityType> entityTypes)
            {
                var count = entityTypes.Count;

                if (array.Length < count)
                {
                    // prove to the jit that this code is unreachable, so it can optimize the code better
                    throw new UnreachableException();
                }

                for (int i = 0; i < count; i++)
                {
                    array[i] = GetEntityCacheTag(entityTypes[i]);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ShoudSkipDistributed(Guid? transactionId, DbContextId? dependentDbContext)
            => transactionId.HasValue || dependentDbContext.HasValue;

        private static IList<IEntityType> GetIList(IEnumerable<IEntityType> entityTypes)
            => entityTypes is IList<IEntityType> iList
                ? iList
                : entityTypes.ToArray();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddToCache<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, T? dataToCache)
        {
            var stringKey = GetKey(key, transactionId);
            var entityTypesList = GetIList(entityTypes);

            var metadata = GetMetadata(entityTypesList, transactionId, key.DependentDbContext);

            if (metadata.SkipDistributedAndNotifications)
            {
                _fusionCache.Set<T?>(stringKey, dataToCache, options =>
                {
                    options.SetSkipDistributedCache(true, true);
                }, tags: metadata.Tags);
            }
            else
            {
                _fusionCache.Set<T?>(stringKey, dataToCache, tags: metadata.Tags);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T? GetCached<T>(IDbQueryCacheKey key)
        {
            var transactionId = _dbContext.Database.CurrentTransaction?.TransactionId;

            var stringKey = GetKey(key, transactionId);

            var maybeFromCache = ShoudSkipDistributed(transactionId, key.DependentDbContext)
                ? _fusionCache.TryGet<T>(stringKey, options => options.SetSkipDistributedCache(true, true))
                : _fusionCache.TryGet<T>(stringKey);

            if (maybeFromCache.HasValue)
            {
                _metrics.ReportCacheHit();
                return maybeFromCache.Value;
            }

            _metrics.ReportCacheMiss();
            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T GetOrAdd<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<T> create)
        {
            var entityTypesList = GetIList(entityTypes);

            if (_inMemoryPendingEntitiesImplementation.AnyIsPending(entityTypesList))
            {
                _metrics.ReportCachePending();
                var value = create();
                return value;
            }

            var stringKey = GetKey(key, transactionId);

            var isCacheHit = true;

            var metadata = GetMetadata(entityTypesList, transactionId, key.DependentDbContext);

            var result = metadata.SkipDistributedAndNotifications
                ? _fusionCache.GetOrSet<T>(stringKey, CreateFunc, options => options.SetSkipDistributedCache(true, true), tags: metadata.Tags)
                : _fusionCache.GetOrSet<T>(stringKey, CreateFunc, tags: metadata.Tags);

            if (isCacheHit)
            {
                _metrics.ReportCacheHit();
            }

            return result;

            T CreateFunc(CancellationToken ct)
            {
                var createdValue = create();
                _metrics.ReportCacheMiss();

                isCacheHit = false;

                return createdValue;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public async ValueTask<T> GetOrAddAsync<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<Task<T>> create)
        {
            var entityTypesList = GetIList(entityTypes);

            if (_inMemoryPendingEntitiesImplementation.AnyIsPending(entityTypesList))
            {
                var valueTask = create().ConfigureAwait(false);
                _metrics.ReportCachePending();

                var value = await valueTask;

                return value;
            }
            var stringKey = GetKey(key, transactionId);

            var isCacheHit = true;

            var metadata = GetMetadata(entityTypesList, transactionId, key.DependentDbContext);

            var result = metadata.SkipDistributedAndNotifications
                ? await _fusionCache.GetOrSetAsync<T>(stringKey, CreateFunc, options => options.SetSkipDistributedCache(true, true), tags: metadata.Tags).ConfigureAwait(false)
                : await _fusionCache.GetOrSetAsync<T>(stringKey, CreateFunc, tags: metadata.Tags).ConfigureAwait(false);

            if (isCacheHit)
            {
                _metrics.ReportCacheHit();
            }

            return result;

            async Task<T> CreateFunc(CancellationToken ct)
            {
                var createdValue = await create().ConfigureAwait(false);
                _metrics.ReportCacheMiss();

                isCacheHit = false;

                return createdValue;
            }
        }
    }
}
