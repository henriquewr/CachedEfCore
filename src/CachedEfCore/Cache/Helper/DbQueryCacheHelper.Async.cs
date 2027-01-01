using CachedEfCore.Cache.KeyGeneration;
using CachedEfCore.Cache.KeyGeneration.ExpressionKeyGen;
using CachedEfCore.Cache.Store;
using CachedEfCore.DependencyManager;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace CachedEfCore.Cache.Helper
{
    public partial class DbQueryCacheHelper : IDbQueryCacheHelper
    {
        [OverloadResolutionPriority(-1)]
        public async ValueTask<TReturnType> GetOrAddAsync<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<Task<TReturnType>> getDataFromDatabase,
            object?[] query)
        {
            var expressionKeyBuilder = new DbQueryCacheKey.ExpressionKey.Builder();

            var keyGeneratorVisitor = dbContext.GetService<KeyGeneratorVisitor>();
            var entityDependency = dbContext.GetService<EntityDependency>();
            var printabilityChecker = dbContext.GetService<IPrintabilityChecker>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            StringBuilder? stringBuilder = null;

            ResetAsyncLocalPrinter(dbContext);

            for (var i = 0; i < query.Length; i++)
            {
                var queryItem = query[i];

                if (queryItem is Expression expr)
                {
                    var keyGenerated = keyGeneratorVisitor.SafeExpressionToString(expr);
                    if (keyGenerated is null)
                    {
                        return await getDataFromDatabase().ConfigureAwait(false);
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
            expressionKeyBuilder.AddExpression(printerResult);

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

            var result = await dbQueryCacheStore.GetOrAddAsync(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase).ConfigureAwait(false);

            return result;
        }

        public async ValueTask<TReturnType> GetOrAddAsync<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<Task<TReturnType>> getDataFromDatabase,
            Expression query)
        {
            var keyGeneratorVisitor = dbContext.GetService<KeyGeneratorVisitor>();
            var entityDependency = dbContext.GetService<EntityDependency>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            var keyGenerated = keyGeneratorVisitor.SafeExpressionToString(query);
            if (keyGenerated is null)
            {
                return await getDataFromDatabase().ConfigureAwait(false);
            }

            var expressionKey = new DbQueryCacheKey.ExpressionKey(keyGenerated.Value.Expression);

            var cacheKey = new DbQueryCacheKey(expressionKey, keyGenerated.Value.AdditionalJson, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));
            
            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = await dbQueryCacheStore.GetOrAddAsync(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase).ConfigureAwait(false);

            return result;
        }

        public async ValueTask<TReturnType> GetOrAddAsync<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<Task<TReturnType>> getDataFromDatabase,
            Expression[] query)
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
                    return await getDataFromDatabase().ConfigureAwait(false);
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

            var result = await dbQueryCacheStore.GetOrAddAsync(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase).ConfigureAwait(false);

            return result;
        }

        public ValueTask<TReturnType> GetOrAddAsync<TReturnType>(
            Type rootEntity,
            DbContext dbContext,
            Func<Task<TReturnType>> getDataFromDatabase,
            string key)
        {
            var entityDependency = dbContext.GetService<EntityDependency>();
            var dbQueryCacheStore = dbContext.GetService<IDbQueryCacheStore>();

            var expressionKey = new DbQueryCacheKey.ExpressionKey(key);

            var cacheKey = new DbQueryCacheKey(expressionKey, null, getDataFromDatabase.Method, DependentDbContext(dbContext, entityDependency, getDataFromDatabase.Method.ReturnType));

            var dependentEntities = GetDependentEntityTypes(rootEntity, dbContext, entityDependency);
            var transactionIdAffectingQuery = GetTransactionIdAffectectingQuery(dependentEntities, dbContext);

            var result = dbQueryCacheStore.GetOrAddAsync(dependentEntities, cacheKey, transactionIdAffectingQuery, getDataFromDatabase);

            return result;
        }
    }
}
