using CachedEfCore.Cache.KeyGeneration;
using CachedEfCore.Cache.KeyGeneration.ExpressionKeyGen;
using CachedEfCore.Cache.Store;
using CachedEfCore.DependencyManager;
using CachedEfCore.EntityMapping;
using CachedEfCore.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.ObjectPool;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace CachedEfCore.Cache.Helper
{
    public partial class DbQueryCacheHelper : IDbQueryCacheHelper
    {
        private static readonly AsyncLocal<ValuePrinter> _printerAsyncLocal = new();
        private static readonly ObjectPool<StringBuilder> _stringBuilderPool = new DefaultObjectPoolProvider().CreateStringBuilderPool();

        private static Guid? GetTransactionIdAffectectingQuery(IEnumerable<IEntityType> dependentEntities, DbContext dbContext)
        {
            var dbStateInterceptor = dbContext.GetService<DbStateInterceptor>();
            if (dbStateInterceptor.TryGetTransactionState(dbContext, out var transactionState))
            {
                var queryCanBeAffectedBecauseTransaction = dependentEntities.Any(transactionState.StateChangingEntities.Contains);

                return queryCanBeAffectedBecauseTransaction
                    ? transactionState.TransactionId
                    : null;
            }

            return null;
        }

        private static ISet<IEntityType> GetDependentEntityTypes(Type rootEntity, DbContext dbContext, EntityDependency entityDependency)
        {
            var typeEntityMapping = TypeEntityMapping.GetOrAdd(dbContext.Model);

            if (typeEntityMapping.Mapping.TryGetValue(rootEntity, out var entities))
            {
                if (entities.Length == 1)
                {
                    return entityDependency.GetUnderRelatedEntities(entities[0], true);
                }

                var hashSet = new HashSet<IEntityType>(32);
                foreach (var item in entities)
                {
                    var underRelatedEntities = entityDependency.GetUnderRelatedEntities(item, true);
                    hashSet.UnionWith(underRelatedEntities);
                }
                return hashSet;
            }

            return ImmutableHashSet<IEntityType>.Empty;
        }

        private static DbContextId? DependentDbContext(DbContext dbContext, EntityDependency entityDependency, Type returnType)
        {
            var isDependent = entityDependency.HasLazyLoad(returnType);

            return isDependent ? dbContext.ContextId : null;
        }

        private static void ResetAsyncLocalPrinter(DbContext dbContext)
        {
            if (_printerAsyncLocal.Value is null || _printerAsyncLocal.Value.IsDisposed)
            {
                var jsonSerializerOptions = dbContext.GetService<KeyGeneratorVisitorJsonSerializerOptions>().Options;

                _printerAsyncLocal.Value = new(jsonSerializerOptions);
            }
            else
            {
                _printerAsyncLocal.Value.ResetState();
            }
        }

        [OverloadResolutionPriority(-1)]
        public TReturnType GetOrAdd<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<TReturnType> getDataFromDatabase,
            ReadOnlySpan<object?> query)
        {
            var expressionKeyBuilder = new DbQueryCacheKey.ExpressionKey.Builder();

            StringBuilder? stringBuilder = null;

            ResetAsyncLocalPrinter(dbContext);

            var keyGeneratorVisitor = dbContext.GetService<KeyGeneratorVisitor>();
            var entityDependency = dbContext.GetService<EntityDependency>();
            var printabilityChecker = dbContext.GetService<IPrintabilityChecker>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            for (var i = 0; i < query.Length; i++)
            {
                var queryItem = query[i];

                if (queryItem is Expression expr)
                {
                    var keyGenerated = keyGeneratorVisitor.SafeExpressionToString(expr);
                    if (keyGenerated is null)
                    {
                        return getDataFromDatabase();
                    }

                    expressionKeyBuilder.AddExpression(keyGenerated.Value.Expression);
                    if (keyGenerated.Value.AdditionalJson != null)
                    {
                        stringBuilder ??= _stringBuilderPool.Get();

                        stringBuilder.Append(keyGenerated.Value.AdditionalJson);
                    }
                }
                else if (printabilityChecker.IsPrintable(queryItem))
                {
                    expressionKeyBuilder.AddExpression(queryItem?.ToString());
                }
                else
                {
                    _printerAsyncLocal.Value!.Print(queryItem);
                }
            }

            var printerResult = _printerAsyncLocal.Value!.GetResult();
            if (!string.IsNullOrEmpty(printerResult))
            {
                expressionKeyBuilder.AddExpression(printerResult);
            }

            var expressionKey = expressionKeyBuilder.GetKey();

            string? additionalKey = null;
            if (stringBuilder is not null)
            {
                additionalKey = stringBuilder.ToString();
                _stringBuilderPool.Return(stringBuilder);
            }

            var cacheKey = new DbQueryCacheKey(expressionKey, additionalKey, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));

            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = dbQueryCacheStore.GetOrAdd(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase);

            return result;
        }

        public TReturnType GetOrAdd<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<TReturnType> getDataFromDatabase,
            Expression query)
        {
            var keyGeneratorVisitor = dbContext.GetService<KeyGeneratorVisitor>();
            var entityDependency = dbContext.GetService<EntityDependency>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            var keyGenerated = keyGeneratorVisitor.SafeExpressionToString(query);
            if (keyGenerated is null)
            {
                return getDataFromDatabase();
            }

            var expressionKey = new DbQueryCacheKey.ExpressionKey(keyGenerated.Value.Expression);

            var cacheKey = new DbQueryCacheKey(expressionKey, keyGenerated.Value.AdditionalJson, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));
            
            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = dbQueryCacheStore.GetOrAdd(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase);

            return result;
        }

        public TReturnType GetOrAdd<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<TReturnType> getDataFromDatabase,
            ReadOnlySpan<Expression> query)
        {
            var keyGeneratorVisitor = dbContext.GetService<KeyGeneratorVisitor>();
            var entityDependency = dbContext.GetService<EntityDependency>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            var expressionKeyBuilder = new DbQueryCacheKey.ExpressionKey.Builder();

            StringBuilder? stringBuilder = null;

            for (var i = 0; i < query.Length; i++)
            {
                var queryItem = query[i];

                var keyGenerated = keyGeneratorVisitor.SafeExpressionToString(queryItem);
                if (keyGenerated is null)
                {
                    return getDataFromDatabase();
                }

                expressionKeyBuilder.AddExpression(keyGenerated.Value.Expression);
                if (keyGenerated.Value.AdditionalJson != null)
                {
                    stringBuilder ??= _stringBuilderPool.Get();

                    stringBuilder.Append(keyGenerated.Value.AdditionalJson);
                }
            }

            var expressionKey = expressionKeyBuilder.GetKey();

            string? additionalKey = null;
            if (stringBuilder is not null)
            {
                additionalKey = stringBuilder.ToString();
                _stringBuilderPool.Return(stringBuilder);
            }

            var cacheKey = new DbQueryCacheKey(expressionKey, additionalKey, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));

            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = dbQueryCacheStore.GetOrAdd(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase);

            return result;
        }

        public TReturnType GetOrAdd<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<TReturnType> getDataFromDatabase,
            string key)
        {
            var entityDependency = dbContext.GetService<EntityDependency>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            var expressionKey = new DbQueryCacheKey.ExpressionKey(key);
            var cacheKey = new DbQueryCacheKey(expressionKey, null, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));
            
            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = dbQueryCacheStore.GetOrAdd(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase);

            return result;
        }

    }
}