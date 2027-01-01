using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace CachedEfCore.Cache.Store
{
    public interface IDbQueryCacheStore : IResettableService, IDisposable, IAsyncDisposable
    {
        void RemoveAllByTransactionId(Guid transactionId);
        ValueTask RemoveAllByTransactionIdAsync(Guid transactionId);

        void RemoveAllDbContextDependent(DbContextId dbContextId);
        ValueTask RemoveAllDbContextDependentAsync(DbContextId dbContextId);

        void RemoveRootEntities(HashSet<IEntityType> entitiesToRemove);
        ValueTask RemoveRootEntitiesAsync(HashSet<IEntityType> entitiesToRemove);

        void RemoveDependentEntities(IEnumerable<IEntityType> entitiesToRemove);
        ValueTask RemoveDependentEntitiesAsync(IEnumerable<IEntityType> entitiesToRemove);

        IPendingEntities AddPendingEntities(IEnumerable<IEntityType> entitiesToAdd);
        ValueTask<IPendingEntities> AddPendingEntitiesAsync(IEnumerable<IEntityType> entitiesToAdd);

        void RemoveAll();
        ValueTask RemoveAllAsync();

        void AddToCache<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, T? dataToCache);
        T? GetCached<T>(IDbQueryCacheKey key);

        T GetOrAdd<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<T> create);
        ValueTask<T> GetOrAddAsync<T>(IEnumerable<IEntityType> entityTypes, IDbQueryCacheKey key, Guid? transactionId, Func<Task<T>> create);
    }
}