// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Core.Services.Cache;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using Azure.DataApiBuilder.Service.Services;
using Azure.DataApiBuilder.Service.Tests.Authorization;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json.Linq;
using ZiggyCreatures.Caching.Fusion;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass, TestCategory(TestCategory.COSMOSDBNOSQL)]
    public class CosmosQueryEngineExecutionHelperTests
    {
        private const string READER_ROLE = "book-reader";

        [TestMethod]
        public async Task ExecuteListAsync_ReturnsAllItemsFromCosmosPages()
        {
            JObject first = JObject.Parse(@"{ ""id"": ""1"" }");
            JObject second = JObject.Parse(@"{ ""id"": ""2"" }");
            JObject third = JObject.Parse(@"{ ""id"": ""3"" }");
            Mock<FeedResponse<JObject>> firstPage = new();
            firstPage.Setup(x => x.GetEnumerator()).Returns(() => new[] { first, second }.AsEnumerable().GetEnumerator());
            Mock<FeedResponse<JObject>> secondPage = new();
            secondPage.Setup(x => x.GetEnumerator()).Returns(() => new[] { third }.AsEnumerable().GetEnumerator());
            Mock<FeedIterator<JObject>> iterator = new();
            iterator.SetupSequence(x => x.HasMoreResults).Returns(true).Returns(true).Returns(false);
            iterator.SetupSequence(x => x.ReadNextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(firstPage.Object)
                .ReturnsAsync(secondPage.Object);
            Mock<Container> container = CreateQueryContainer(iterator.Object);
            CosmosQueryEngine engine = CreateQueryEngine(container, out _);

            List<string?> returnedIds = new();
            ISchemaBuilder schemaBuilder = SchemaBuilder.New()
                .AddDocumentFromString("type Query { books: [Book!]! } type Book { id: String }")
                .AddResolver("Book", "id", _ => "id")
                .AddResolver("Query", "books", async context =>
                {
                    Tuple<IEnumerable<System.Text.Json.JsonDocument>, IMetadata> result =
                        await engine.ExecuteListAsync(
                            (IMiddlewareContext)context,
                            new Dictionary<string, object> { ["id"] = "1" },
                            "cosmos");
                    returnedIds = result.Item1.Select(document =>
                        document.RootElement.GetProperty("id").GetString()).ToList();
                    return returnedIds.Select(id => new
                    {
                        id
                    });
                });

            IOperationRequest request = OperationRequestBuilder.New()
                .SetDocument("{ books { id } }")
                .SetGlobalState(nameof(HttpContext), CreateHttpContext())
                .Build();
            IExecutionResult executionResult = await schemaBuilder.Create().MakeExecutable().ExecuteAsync(request);

            OperationResult operationResult = executionResult.ExpectOperationResult();
            Assert.AreEqual(0, operationResult.Errors.Count, string.Join(" | ", operationResult.Errors.Select(error => error.ToString())));
            CollectionAssert.AreEqual(new[] { "1", "2", "3" }, returnedIds);
            iterator.Verify(x => x.ReadNextAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
            container.Verify(x => x.GetItemQueryIterator<JObject>(
                It.IsAny<QueryDefinition>(),
                It.IsAny<string>(),
                It.IsAny<QueryRequestOptions>()), Times.Once);
        }

        [DataTestMethod]
        [DataRow(false, null)]
        [DataRow(true, null)]
        [DataRow(true, "bookId", DisplayName = "Aliased ID is returned only for policy-allowed books")]
        public async Task ExecuteAsync_ConfiguredTenantPolicyFiltersItemWithinRequestedPartition(bool cacheEnabled, string? alias)
        {
            JObject[] books =
            {
                new() { ["id"] = "1", ["shelf"] = "A", ["tenant"] = "north" },
                new() { ["id"] = "1", ["shelf"] = "B", ["tenant"] = "south" }
            };
            Mock<Container> container = CreateQueryContainer((query, options) =>
            {
                (string idParameter, object id) = query.GetQueryParameters().Single(p => Equals(p.Value, "1"));
                (string tenantParameter, object tenant) = query.GetQueryParameters().Single(p => p.Value is "north" or "south");
                StringAssert.StartsWith(query.QueryText, "SELECT c.id FROM c WHERE ");
                StringAssert.Contains(query.QueryText, $"c.id = {idParameter}");
                StringAssert.Contains(query.QueryText, $"AND (c.tenant = {tenantParameter})");

                return books.Where(book => new PartitionKey((string)book["shelf"]!).Equals(options.PartitionKey)
                    && Equals((string)book["id"]!, id) && Equals((string)book["tenant"]!, tenant)).ToArray();
            });
            using FusionCache cache = new(new FusionCacheOptions());
            IRequestExecutor executor = CreateReadExecutor(container, "@item.tenant eq @claims.tenant",
                cacheEnabled ? new DabCacheService(cache, null, new HttpContextAccessor()) : null);

            Assert.AreEqual("1", await ReadBookIdAsync(executor, "A", "north", alias));
            Assert.IsNull(await ReadBookIdAsync(executor, "B", "north", alias));
            Assert.AreEqual("1", await ReadBookIdAsync(executor, "B", "south", alias));
            Assert.IsNull(await ReadBookIdAsync(executor, "A", "south", alias));
            books[0]["tenant"] = "south";
            Assert.IsNull(await ReadBookIdAsync(executor, "A", "north", alias), "A previously allowed document must be reauthorized.");
            container.Verify(x => x.ReadItemAsync<JObject>(It.IsAny<string>(), It.IsAny<PartitionKey>(),
                It.IsAny<ItemRequestOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [DataTestMethod]
        [DataRow(false, DisplayName = "By-key read without a policy uses a point read")]
        [DataRow(true, DisplayName = "Key-only filter without a policy uses a point read")]
        public async Task ExecuteAsync_ExactKeysWithoutPolicyUsePointRead(bool keysFromFilter)
        {
            Mock<Container> container = new(MockBehavior.Strict);
            Mock<ItemResponse<JObject>> response = new();
            response.SetupGet(x => x.Resource).Returns(new JObject { ["id"] = "1" });
            container.Setup(x => x.ReadItemAsync<JObject>("1", new PartitionKey("A"), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);

            IRequestExecutor executor = CreateReadExecutor(container);
            string? id = keysFromFilter
                ? (await ReadFilteredBookIdsAsync(executor, """{id: {eq: "1"}, shelf: {eq: "A"}}""")).Single()
                : await ReadBookIdAsync(executor, "A");
            Assert.AreEqual("1", id);
            container.Verify(x => x.ReadItemAsync<JObject>("1", new PartitionKey("A"), null, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task ExecuteAsync_MissingItemForNestedExactKeysReturnsEmptyConnection()
        {
            // Cosmos can return an empty intermediate page even when the item does not exist.
            int pagesRead = 0;
            Mock<FeedResponse<JObject>> page = new();
            page.SetupGet(x => x.Count).Returns(0);
            page.Setup(x => x.GetEnumerator()).Returns(() => Enumerable.Empty<JObject>().GetEnumerator());
            page.SetupGet(x => x.ContinuationToken).Returns(() => pagesRead == 1 ? "next" : null);
            Mock<FeedIterator<JObject>> iterator = new();
            iterator.SetupGet(x => x.HasMoreResults).Returns(() => pagesRead < 2);
            iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).Callback(() => pagesRead++).ReturnsAsync(page.Object);
            Mock<Container> container = CreateQueryContainer(iterator.Object);
            container.Setup(x => x.ReadItemAsync<JObject>("missing", new PartitionKey("A"), null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CosmosException("missing", HttpStatusCode.NotFound, 0, string.Empty, 0));

            JsonElement data = await ExecuteReadAsync(CreateReadExecutor(container), """
                { books(filter: {and: [{shelf: {eq: "A"}}, {id: {eq: "missing"}}]}) {
                    items { id } hasNextPage endCursor
                } }
                """);

            JsonElement connection = data.GetProperty("books");
            Assert.AreEqual(0, connection.GetProperty("items").GetArrayLength());
            Assert.IsFalse(connection.GetProperty("hasNextPage").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, connection.GetProperty("endCursor").ValueKind);
            container.Verify(x => x.ReadItemAsync<JObject>("missing", new PartitionKey("A"), null, It.IsAny<CancellationToken>()), Times.Once);
            container.Verify(x => x.GetItemQueryIterator<JObject>(
                It.Is<QueryDefinition>(q => q.QueryText.Contains("c.id = @") && q.QueryText.Contains("c.shelf = @")),
                null, It.Is<QueryRequestOptions>(o => new PartitionKey("A").Equals(o.PartitionKey))), Times.Once);
        }

        [DataTestMethod]
        [DataRow(HttpStatusCode.NotFound, 0, true)]
        [DataRow(HttpStatusCode.NotFound, 1002, false, DisplayName = "Session-not-available is not an item miss")]
        [DataRow(HttpStatusCode.TooManyRequests, 0, false)]
        public async Task ExecuteQueryAsync_PaginatedPointReadDoesNotHideBackendErrors(HttpStatusCode status, int subStatus, bool expectQuery)
        {
            CosmosException pointError = new("point read failed", status, subStatus, string.Empty, 0);
            CosmosException queryError = new("container not found", HttpStatusCode.NotFound, 0, string.Empty, 0);
            Mock<FeedIterator<JObject>> iterator = new();
            iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(queryError);
            Mock<Container> container = CreateQueryContainer(iterator.Object);
            container.Setup(x => x.ReadItemAsync<JObject>("1", new PartitionKey("A"), null, It.IsAny<CancellationToken>()))
                .ThrowsAsync(pointError);

            CosmosException error = await Assert.ThrowsExceptionAsync<CosmosException>(() => InvokeExecuteQueryAsync(
                CreateStructure(isPaginated: true), new QueryRequestOptions { PartitionKey = new PartitionKey("A") }, container.Object, "1", "A"));

            Assert.AreSame(expectQuery ? queryError : pointError, error);
            container.Verify(x => x.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()),
                expectQuery ? Times.Once() : Times.Never());
        }

        [DataTestMethod]
        [DataRow("and")]
        [DataRow("or")]
        public async Task ExecuteAsync_SingletonFilterObjectPreservesAllFields(string logicalOperator)
        {
            JObject book = new() { ["id"] = "1", ["shelf"] = "A", ["tenant"] = "north" };
            List<string> queries = new();
            Mock<Container> container = CreateQueryContainer((query, options) =>
            {
                Assert.AreEqual(new PartitionKey("A"), options.PartitionKey);
                IReadOnlyList<(string Name, object Value)> parameters = query.GetQueryParameters();
                (string tenantParam, object tenant) = parameters.Single(p => Equals(p.Value, "south"));
                StringAssert.Contains(query.QueryText, $"c.id = {parameters.Single(p => Equals(p.Value, "1")).Name}");
                StringAssert.Contains(query.QueryText, $"c.tenant = {tenantParam}");
                Assert.IsFalse(query.QueryText.Contains(" OR "), "The fields of one filter object must be conjoined.");
                queries.Add(query.QueryText);
                return Equals((string)book["tenant"]!, tenant) ? [book] : [];
            });
            container.Setup(x => x.ReadItemAsync<JObject>("1", new PartitionKey("A"), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Mock.Of<ItemResponse<JObject>>(r => r.Resource == book));
            IRequestExecutor executor = CreateReadExecutor(container);
            const string filterObject = """{id: {eq: "1"}, tenant: {eq: "south"}}""";
            foreach (string operand in new[] { $"[{filterObject}]", filterObject })
            {
                string filter = $$"""{shelf: {eq: "A"}, {{logicalOperator}}: {{operand}} }""";
                Assert.AreEqual(0, (await ReadFilteredBookIdsAsync(executor, filter)).Length);
            }

            Assert.AreEqual(2, queries.Count);
            Assert.AreEqual(queries[0], queries[1], "All fields of the singleton object must remain in the same list element.");
            container.Verify(x => x.ReadItemAsync<JObject>(It.IsAny<string>(), It.IsAny<PartitionKey>(), null, It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task ExecuteAsync_KeyEqualitiesWithAdditionalFilterUseTheFullQuery()
        {
            const string match = """{id: {eq: "1"}, shelf: {eq: "A"}, tenant: {eq: "north"}}""";
            const string miss = """{id: {eq: "1"}, shelf: {eq: "A"}, tenant: {eq: "south"}}""";
            JObject book = new() { ["id"] = "1", ["shelf"] = "A", ["tenant"] = "north" };
            DatabaseQueryMetadata? legacyKey = null;
            Mock<Container> container = CreateQueryContainer((query, options) =>
            {
                Assert.AreEqual(new PartitionKey("A"), options.PartitionKey);
                IReadOnlyList<(string Name, object Value)> parameters = query.GetQueryParameters();
                (string tenantParameter, object tenant) = parameters.Single(p => p.Value is "north" or "south");
                StringAssert.Contains(query.QueryText, $"c.id = {parameters.Single(p => Equals(p.Value, "1")).Name}");
                StringAssert.Contains(query.QueryText, $"c.shelf = {parameters.Single(p => Equals(p.Value, "A")).Name}");
                StringAssert.Contains(query.QueryText, $"c.tenant = {tenantParameter}");
                legacyKey ??= new(query.QueryText, "cosmos:", parameters.ToDictionary(p => p.Name, p => new DbConnectionParam(p.Value)));
                return Equals((string)book["tenant"]!, tenant) ? [book] : [];
            });

            Assert.AreEqual(0, (await ReadFilteredBookIdsAsync(CreateReadExecutor(container), miss)).Length);
            using FusionCache cache = new(new FusionCacheOptions());
            DabCacheService cacheService = new(cache, null, new HttpContextAccessor());
            // An older engine could have cached the point-read result under the SQL for the nonmatching filter.
            cacheService.Set(legacyKey!, 60, new JObject { ["items"] = new JArray(book) }, EntityCacheLevel.L1);
            IRequestExecutor executor = CreateReadExecutor(container, cache: cacheService);
            CollectionAssert.AreEqual(new[] { "1" }, await ReadFilteredBookIdsAsync(executor, match));
            Assert.AreEqual(0, (await ReadFilteredBookIdsAsync(executor, miss)).Length);
            CollectionAssert.AreEqual(new[] { "1" }, await ReadFilteredBookIdsAsync(executor, match));
            container.Verify(x => x.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()),
                Times.Exactly(3), "The repeated matching query should hit the new cache entry.");
        }

        [TestMethod]
        public async Task ExecuteAsync_PartitionEqualitiesInsideOrDoNotRestrictQueryToOnePartition()
        {
            Mock<Container> container = CreateQueryContainer((query, options) =>
            {
                Assert.IsNull(options.PartitionKey);
                StringAssert.Contains(query.QueryText, " OR ");
                StringAssert.Contains(query.QueryText, $"c.id != {query.GetQueryParameters().Single(p => Equals(p.Value, "0")).Name}");
                return [new JObject { ["id"] = "1" }, new JObject { ["id"] = "2" }];
            });

            string[] ids = await ReadFilteredBookIdsAsync(CreateReadExecutor(container),
                """{id: {neq: "0"}, or: [{shelf: {eq: "A"}}, {shelf: {eq: "B"}}]}""");

            CollectionAssert.AreEqual(new[] { "1", "2" }, ids);
        }

        [TestMethod]
        public async Task ExecuteAsync_FilteredConnectionCanRequestOnlyPageInformation()
        {
            Mock<Container> container = CreateQueryContainer((query, options) =>
            {
                Assert.AreEqual(new PartitionKey("A"), options.PartitionKey);
                StringAssert.StartsWith(query.QueryText, "SELECT VALUE {} FROM c WHERE ");
                return [];
            });
            JsonElement data = await ExecuteReadAsync(CreateReadExecutor(container),
                """{ books(filter: {id: {eq: "1"}, shelf: {eq: "A"}, tenant: {eq: "south"}}) { hasNextPage } }""");

            Assert.IsFalse(data.GetProperty("books").GetProperty("hasNextPage").GetBoolean());
        }

        [TestMethod]
        public async Task ExecuteQueryAsync_NoCrossPartitionResultsReturnsNull()
        {
            Mock<FeedResponse<JObject>> page = new();
            page.SetupGet(x => x.Count).Returns(0);
            Mock<FeedIterator<JObject>> iterator = new();
            iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(page.Object);
            iterator.SetupGet(x => x.HasMoreResults).Returns(false);
            Mock<Container> container = CreateQueryContainer(iterator.Object);

            JObject? result = await InvokeExecuteQueryAsync(
                CreateStructure(), new QueryRequestOptions(), container.Object, string.Empty, string.Empty);

            Assert.IsNull(result);
        }

        [TestMethod]
        public async Task ExecuteQueryAsync_PaginatedCrossPartitionResultIncludesContinuation()
        {
            JObject first = JObject.Parse(@"{ ""id"": ""1"" }");
            JObject second = JObject.Parse(@"{ ""id"": ""2"" }");
            Mock<FeedResponse<JObject>> page = new();
            page.Setup(x => x.GetEnumerator()).Returns(() => new[] { first, second }.AsEnumerable().GetEnumerator());
            page.SetupGet(x => x.ContinuationToken).Returns("next-token");
            Mock<FeedIterator<JObject>> iterator = new();
            iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(page.Object);
            Mock<Container> container = CreateQueryContainer(iterator.Object);
            CosmosQueryStructure structure = CreateStructure(isPaginated: true);
            structure.MaxItemCount = 2;
            structure.Continuation = "cHJldmlvdXMtdG9rZW4=";
            QueryRequestOptions options = new();

            JObject result = (await InvokeExecuteQueryAsync(
                structure, options, container.Object, string.Empty, string.Empty))!;

            Assert.AreEqual(2, options.MaxItemCount);
            Assert.AreEqual("bmV4dC10b2tlbg==", result[QueryBuilder.PAGINATION_TOKEN_FIELD_NAME]!.Value<string>());
            Assert.IsTrue(result[QueryBuilder.HAS_NEXT_PAGE_FIELD_NAME]!.Value<bool>());
            Assert.AreEqual(2, ((JArray)result[QueryBuilder.PAGINATION_FIELD_NAME]!).Count);
            container.Verify(x => x.GetItemQueryIterator<JObject>(
                It.IsAny<QueryDefinition>(),
                "previous-token",
                options), Times.Once);
        }

        [DataTestMethod]
        [DataRow(false, DisplayName = "Point query returns the item directly")]
        [DataRow(true, DisplayName = "Paginated query wraps the item and hasNextPage state")]
        public async Task QueryByIdAndPartitionKey_SuccessReturnsExpectedShape(bool isPaginated)
        {
            JObject item = JObject.Parse(@"{ ""id"": ""1"" }");
            Mock<ItemResponse<JObject>> response = new();
            response.SetupGet(x => x.Resource).Returns(item);
            Mock<Container> container = new();
            container.Setup(x => x.ReadItemAsync<JObject>(
                    "1",
                    It.IsAny<PartitionKey>(),
                    It.IsAny<ItemRequestOptions>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(response.Object);

            JObject result = await InvokeQueryByIdAndPartitionKey(container.Object, isPaginated);

            if (isPaginated)
            {
                Assert.IsFalse(result[QueryBuilder.HAS_NEXT_PAGE_FIELD_NAME]!.Value<bool>());
                Assert.AreEqual("1", result[QueryBuilder.PAGINATION_FIELD_NAME]![0]!["id"]!.Value<string>());
            }
            else
            {
                Assert.AreSame(item, result);
            }
        }

        [TestMethod]
        public async Task QueryByIdAndPartitionKey_NotFoundReturnsNull()
        {
            Mock<Container> container = new();
            container.Setup(x => x.ReadItemAsync<JObject>(
                    It.IsAny<string>(),
                    It.IsAny<PartitionKey>(),
                    It.IsAny<ItemRequestOptions>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CosmosException("missing", HttpStatusCode.NotFound, 0, string.Empty, 0));

            JObject? result = await InvokeQueryByIdAndPartitionKey(container.Object, false);

            Assert.IsNull(result);
        }

        private static Mock<Container> CreateQueryContainer(Func<QueryDefinition, QueryRequestOptions, JObject[]> select)
        {
            Mock<Container> container = new(MockBehavior.Strict);
            container.Setup(x => x.GetItemQueryIterator<JObject>(It.IsAny<QueryDefinition>(), null, It.IsAny<QueryRequestOptions>()))
                .Returns((QueryDefinition query, string _, QueryRequestOptions options) =>
                {
                    JObject[] items = select(query, options);
                    Mock<FeedResponse<JObject>> page = new();
                    page.SetupGet(x => x.Count).Returns(items.Length);
                    page.Setup(x => x.GetEnumerator()).Returns(() => items.AsEnumerable().GetEnumerator());
                    Mock<FeedIterator<JObject>> iterator = new();
                    iterator.Setup(x => x.ReadNextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(page.Object);
                    return iterator.Object;
                });
            return container;
        }

        private static Mock<Container> CreateQueryContainer(FeedIterator<JObject> iterator)
        {
            Mock<Container> container = new();
            container.Setup(x => x.GetItemQueryIterator<JObject>(
                    It.IsAny<QueryDefinition>(),
                    It.IsAny<string>(),
                    It.IsAny<QueryRequestOptions>()))
                .Returns(iterator);
            return container;
        }

        private static CosmosQueryEngine CreateQueryEngine(
            Mock<Container> container, out RuntimeConfigProvider configProvider, string? readPolicy = null, DabCacheService? cache = null)
        {
            Mock<Database> database = new();
            database.SetupGet(x => x.Id).Returns("db");
            database.Setup(x => x.GetContainer("books")).Returns(container.Object);
            container.SetupGet(x => x.Id).Returns("books");
            container.SetupGet(x => x.Database).Returns(database.Object);
            Mock<CosmosClient> client = new();
            client.Setup(x => x.GetDatabase("db")).Returns(database.Object);
            CosmosClientProvider clientProvider =
                (CosmosClientProvider)RuntimeHelpers.GetUninitializedObject(typeof(CosmosClientProvider));
            typeof(CosmosClientProvider).GetField("<Clients>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(clientProvider, new Dictionary<string, CosmosClient?> { ["cosmos"] = client.Object });

            RuntimeConfig configuration = AuthorizationHelpers.InitRuntimeConfig(
                entityName: "Book", entitySource: "db.books", roleName: READER_ROLE, operation: EntityActionOperation.Read,
                databasePolicy: readPolicy, dbType: DatabaseType.CosmosDB_NoSQL);
            configuration.DataSource.Options["schema"] = "books.gql";
            configProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(configuration with
            {
                Runtime = configuration.Runtime with { Cache = new RuntimeCacheOptions(Enabled: cache is not null, TtlSeconds: 300) }
            });
            configProvider.GetConfig().UpdateDefaultDataSourceName("cosmos");
            MockFileSystem files = new();
            files.AddFile("books.gql", new MockFileData("type Book @model(name: \"Book\") { id: ID!, shelf: String, tenant: String }"));
            CosmosSqlMetadataProvider metadata = new(configProvider,
                new RuntimeConfigValidator(configProvider, files, NullLogger<RuntimeConfigValidator>.Instance), files);
            metadata.SetPartitionKeyPath("db", "books", "/shelf");
            Mock<IMetadataProviderFactory> factory = new();
            factory.Setup(x => x.GetMetadataProvider("cosmos")).Returns(metadata);
            AuthorizationResolver authorization = new(configProvider, factory.Object);
            return new CosmosQueryEngine(clientProvider, factory.Object, authorization,
                new GQLFilterParser(configProvider, factory.Object), configProvider, cache!);
        }

        private static IRequestExecutor CreateReadExecutor(Mock<Container> container, string? readPolicy = null, DabCacheService? cache = null)
        {
            CosmosQueryEngine engine = CreateQueryEngine(container, out RuntimeConfigProvider configProvider, readPolicy, cache);
            IQueryEngineFactory engines = Mock.Of<IQueryEngineFactory>(f => f.GetQueryEngine(DatabaseType.CosmosDB_NoSQL) == engine);
            return SchemaBuilder.New().AddDocumentFromString("""
                type Query {
                    book_by_pk(id: ID, _partitionKeyValue: String): Book
                    books(filter: BookFilterInput): BookConnection!
                }
                type BookConnection { items: [Book!]!, hasNextPage: Boolean!, endCursor: String }
                type Book { id: ID!, shelf: String, tenant: String }
                input BookFilterInput { id: IdFilterInput, shelf: StringFilterInput, tenant: StringFilterInput, and: [BookFilterInput!], or: [BookFilterInput!] }
                input IdFilterInput { eq: ID, neq: ID }
                input StringFilterInput { eq: String }
                """)
                .TryAddTypeInterceptor(new ResolverTypeInterceptor(new ExecutionHelper(engines, Mock.Of<IMutationEngineFactory>(), configProvider)))
                .Create().MakeExecutable();
        }

        private static DefaultHttpContext CreateHttpContext(string? tenant = null)
        {
            ClaimsIdentity identity = new("Test", ClaimTypes.Name, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim(AuthenticationOptions.ROLE_CLAIM_TYPE, READER_ROLE));
            if (tenant is not null)
            {
                identity.AddClaim(new Claim("tenant", tenant));
            }

            DefaultHttpContext context = new() { User = new ClaimsPrincipal(identity) };
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = READER_ROLE;
            return context;
        }

        private static async Task<string?> ReadBookIdAsync(IRequestExecutor executor, string partition, string? readerTenant = null, string? alias = null)
        {
            string selection = alias is null ? "id" : $"{alias}: id";
            JsonElement data = await ExecuteReadAsync(executor,
                $$"""query($shelf: String!) { book_by_pk(id: "1", _partitionKeyValue: $shelf) { {{selection}} } }""",
                readerTenant, new Dictionary<string, object?> { ["shelf"] = partition });
            JsonElement book = data.GetProperty("book_by_pk");
            return book.ValueKind == JsonValueKind.Null ? null : book.GetProperty(alias ?? "id").GetString();
        }

        private static async Task<string[]> ReadFilteredBookIdsAsync(IRequestExecutor executor, string filter)
        {
            JsonElement data = await ExecuteReadAsync(executor, $"{{ books(filter: {filter}) {{ items {{ id }} }} }}");
            return data.GetProperty("books").GetProperty("items").EnumerateArray().Select(book => book.GetProperty("id").GetString()!).ToArray();
        }

        private static async Task<JsonElement> ExecuteReadAsync(IRequestExecutor executor, string query, string? tenant = null, Dictionary<string, object?>? variables = null)
        {
            OperationRequestBuilder request = OperationRequestBuilder.New().SetDocument(query).SetGlobalState(nameof(HttpContext), CreateHttpContext(tenant));
            if (variables is not null)
            {
                request.SetVariableValues(variables);
            }

            await using IExecutionResult execution = await executor.ExecuteAsync(request.Build());
            OperationResult result = execution.ExpectOperationResult();
            Assert.AreEqual(0, result.Errors.Count, string.Join(" | ", result.Errors.Select(error => error.ToString())));
            using JsonDocument response = JsonDocument.Parse(result.ToJson());
            return response.RootElement.GetProperty("data").Clone();
        }

        private static CosmosQueryStructure CreateStructure(bool isPaginated = false)
        {
            CosmosQueryStructure structure =
                (CosmosQueryStructure)RuntimeHelpers.GetUninitializedObject(typeof(CosmosQueryStructure));
            structure.IsPaginated = isPaginated;
            return structure;
        }

        private static async Task<JObject?> InvokeExecuteQueryAsync(
            CosmosQueryStructure structure,
            QueryRequestOptions options,
            Container container,
            string id,
            string partitionKey)
        {
            MethodInfo method = typeof(CosmosQueryEngine).GetMethod(
                "ExecuteQueryAsync",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            return await (Task<JObject>)method.Invoke(
                null,
                new object[] { structure, new QueryDefinition("SELECT * FROM c"), options, container, id, partitionKey })!;
        }

        private static async Task<JObject> InvokeQueryByIdAndPartitionKey(Container container, bool isPaginated)
        {
            MethodInfo method = typeof(CosmosQueryEngine).GetMethod(
                "QueryByIdAndPartitionKey",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            return await (Task<JObject>)method.Invoke(
                null,
                new object[] { container, "1", "tenant", isPaginated })!;
        }
    }
}
