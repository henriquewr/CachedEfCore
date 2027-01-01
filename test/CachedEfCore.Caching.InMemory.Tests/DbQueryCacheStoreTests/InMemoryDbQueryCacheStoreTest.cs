using CachedEfCore.Cache.Store;
using CachedEfCore.Caching.InMemory.Configuration;
using CachedEfCore.Caching.InMemory.Store;
using CachedEfCore.Caching.Specification.Tests.Common;
using CachedEfCore.Caching.Specification.Tests.DbQueryCacheStoreTests;
using CachedEfCore.DependencyInjection;
using CachedEfCore.EntityMapping;
using CachedEfCore.SqlServer.Configuration;
using CachedEfCore.Tests.Common.Fixtures;
using CachedEfCore.Tests.Common.TestContainers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace CachedEfCore.Caching.InMemory.Tests.DbQueryCacheStoreTests
{
    public class InMemoryDbQueryCacheStoreTest : DbQueryCacheStoreSpecificationTest, IClassFixture<ServiceProviderFixture>, IClassFixture<SqlServerTestContainer>
    {
        private readonly ServiceProviderFixture _serviceProviderFixture;
        private readonly SqlServerTestContainer _sqlServerTestContainer;

        public InMemoryDbQueryCacheStoreTest(ServiceProviderFixture serviceProviderFixture, SqlServerTestContainer sqlServerTestContainer)
        {
            _serviceProviderFixture = serviceProviderFixture;
            _sqlServerTestContainer = sqlServerTestContainer;
        }

        protected override IServiceProvider CreateProvider(bool withLazyLoading)
           => _serviceProviderFixture.CreateProvider(services =>
               {
                   services.AddCachedEfCore();

                   services.AddDbContext<TestDbContext>((serviceProvider, options) =>
                   {
                       options.UseLazyLoadingProxies(withLazyLoading);

                       options.UseSqlServer(_sqlServerTestContainer.ConnectionString);

                       options.UseCachedEfCore(cachedEfCoreOptions =>
                       {
                           cachedEfCoreOptions.UseInMemoryCacheStore();

                           cachedEfCoreOptions.UseSqlServer();
                       });
                   });
               });

        public static TheoryData<object?, bool> GetAddToCacheData()
        {
            return new()
            {
                { "someData", false },
                { new LazyLoadEntity(), true },
                { (LazyLoadEntity?)null, false },
                { new NonLazyLoadEntity(), false },
                { (NonLazyLoadEntity?)null, false },
            };
        }

        [Theory]
        [MemberData(nameof(GetAddToCacheData))]
        public override void AddToCache_Adds_To_Cache(object? valueToCache, bool isDbContextDependent)
        {
            var serviceProvider = CreateProvider(true);

            var dbContext = serviceProvider.GetRequiredService<TestDbContext>();
            var typeEntityMapping = TypeEntityMapping.GetOrAdd(dbContext.Model);
            var dbQueryCacheStore = (DbQueryCacheInMemoryStore)dbContext.GetService<IDbQueryCacheStore>();

            dbQueryCacheStore.RemoveAll();

            var cacheKey = new TestCacheKey
            {
                Key = "cacheKeyAddToCache",
                DependentDbContext = isDbContextDependent ? dbContext.ContextId : null,
            };
            var entityTypes = typeEntityMapping.Mapping.Select(static x => x.Value).First(); // any type

            dbQueryCacheStore.AddToCache(entityTypes, cacheKey, null, valueToCache);

            if (isDbContextDependent)
            {
                Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);
            }
            else
            {
                Assert.Empty(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);
            }

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._entityTypeKeys);

            var cached = dbQueryCacheStore.GetCached<object>(cacheKey);
            Assert.Same(valueToCache, cached);
        }

        [Fact]
        public override async Task DbContextDependent_Entry_Should_Not_Be_Returned_To_Other_DbContext()
        {
            var serviceProvider = CreateProvider(true);

            using var scope = serviceProvider.CreateScope();

            var dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var typeEntityMapping = TypeEntityMapping.GetOrAdd(dbContext.Model);
            var dbQueryCacheStore = (DbQueryCacheInMemoryStore)dbContext.GetService<IDbQueryCacheStore>();

            dbQueryCacheStore.RemoveAll();

            var key = "cacheKeyAddToCache";

            var dependentCacheKey = new TestCacheKey
            {
                Key = key,
                DependentDbContext = dbContext.ContextId,
            };
            var entityTypes = typeEntityMapping.Mapping.Select(static x => x.Value).First(); // any type

            object dbContextDependentValue = "someValue";

            dbQueryCacheStore.AddToCache(entityTypes, dependentCacheKey, null, dbContextDependentValue);

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._entityTypeKeys);

            var cached = dbQueryCacheStore.GetCached<object>(dependentCacheKey);
            Assert.Same(dbContextDependentValue, cached);

            var otherDbContextCacheKey = new TestCacheKey
            {
                Key = key,
                DependentDbContext = new DbContextId(Guid.NewGuid(), 0),
            };

            var cachedToOtherDb = dbQueryCacheStore.GetCached<object>(otherDbContextCacheKey);
            Assert.Null(cachedToOtherDb);
        }

        [Fact]
        public override void AddToCache_Is_Thread_Safe()
        {
            var serviceProvider = CreateProvider(true);

            using var scope = serviceProvider.CreateScope();

            var dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var dbQueryCacheStore = (DbQueryCacheInMemoryStore)dbContext.GetService<IDbQueryCacheStore>();
            var typeEntityMapping = TypeEntityMapping.GetOrAdd(dbContext.Model);

            var dataToCache = new LazyLoadEntity();

            var entityTypes = typeEntityMapping.Mapping.Select(static x => x.Value).First(); // any type

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount * 16
            };

            var keys = Enumerable.Range(0, 100000).Select(x => new TestCacheKey 
            { 
                Key = "cacheKeyAddToCache" + x, DependentDbContext = dbContext.ContextId
            }).ToArray();

            Parallel.ForEach(keys, parallelOptions, key =>
            {
                dbQueryCacheStore.AddToCache(entityTypes, key, null, dataToCache);
            });

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._entityTypeKeys);

            AssertContainsAllKeys<TestCacheKey, LazyLoadEntity>(keys, dbQueryCacheStore);
        }

        [Fact]
        public override void RemoveAll_Removes_All_Entries()
        {
            var serviceProvider = CreateProvider(true);

            using var scope = serviceProvider.CreateScope();

            var dbContext = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var dbQueryCacheStore = (DbQueryCacheInMemoryStore)dbContext.GetService<IDbQueryCacheStore>();
            var typeEntityMapping = TypeEntityMapping.GetOrAdd(dbContext.Model);

            var dataToCache = new LazyLoadEntity();

            var keys = Enumerable.Range(0, 1000).Select(i => new TestCacheKey 
            {
                Key = "removeAllKey" + i,
                DependentDbContext = dbContext.ContextId
            }).ToArray();

            var entityTypes = typeEntityMapping.Mapping.Select(static x => x.Value).First(); // any type

            foreach (var key in keys)
            {
                dbQueryCacheStore.AddToCache(entityTypes, key, null, dataToCache);
            }

            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);
            Assert.Single(dbQueryCacheStore._dbQueryCacheInternalStore._entityTypeKeys);

            AssertContainsAllKeys<TestCacheKey, LazyLoadEntity>(keys, dbQueryCacheStore);

            dbQueryCacheStore.RemoveAll();

            Assert.Empty(dbQueryCacheStore._dbQueryCacheInternalStore._dbContextDependentKeys);
            Assert.Empty(dbQueryCacheStore._dbQueryCacheInternalStore._entityTypeKeys);

            AssertDoesNotContainAnyKeys<TestCacheKey, LazyLoadEntity>(keys, dbQueryCacheStore);
        }

        [Theory]
        [MemberData(nameof(GetReportsCacheMetricsData))]
        public override async Task Reports_Cache_Metrics(Func<DbContext, IDbQueryCacheStore, IDbQueryCacheKey, IEnumerable<IEntityType>, ValueTask> getFromCache)
        {
            await base.Reports_Cache_Metrics(getFromCache);
        }
    }
}