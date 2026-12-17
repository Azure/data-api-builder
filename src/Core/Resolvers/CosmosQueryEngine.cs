// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#nullable disable
using System.Text;
using System.Text.Json;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Core.Services.Cache;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Newtonsoft.Json.Linq;

namespace Azure.DataApiBuilder.Core.Resolvers
{
    /// <summary>
    /// CosmosQueryEngine to execute queries against CosmosDb.
    /// </summary>
    public class CosmosQueryEngine : IQueryEngine
    {
        private readonly CosmosClientProvider _clientProvider;
        private readonly IMetadataProviderFactory _metadataProviderFactory;
        private readonly CosmosQueryBuilder _queryBuilder;
        private readonly GQLFilterParser _gQLFilterParser;
        private readonly IAuthorizationResolver _authorizationResolver;
        private readonly RuntimeConfigProvider _runtimeConfigProvider;
        private readonly DabCacheService _cache;

        /// <summary>
        /// Constructor 
        /// </summary>
        public CosmosQueryEngine(
            CosmosClientProvider clientProvider,
            IMetadataProviderFactory metadataProviderFactory,
            IAuthorizationResolver authorizationResolver,
            GQLFilterParser gQLFilterParser,
            RuntimeConfigProvider runtimeConfigProvider,
            DabCacheService cache
            )
        {
            _clientProvider = clientProvider;
            _metadataProviderFactory = metadataProviderFactory;
            _queryBuilder = new CosmosQueryBuilder();
            _gQLFilterParser = gQLFilterParser;
            _authorizationResolver = authorizationResolver;
            _runtimeConfigProvider = runtimeConfigProvider;
            _cache = cache;
        }

        /// <summary>
        /// Executes the given IMiddlewareContext of the GraphQL query and
        /// expecting a single Json back.
        /// </summary>
        public async Task<Tuple<JsonDocument, IMetadata>> ExecuteAsync(
            IMiddlewareContext context,
            IDictionary<string, object> parameters,
            string dataSourceName)
        {
            // TODO: add support for join query against another container
            // TODO: add support for TOP and Order-by push-down

            ISqlMetadataProvider metadataStoreProvider = _metadataProviderFactory.GetMetadataProvider(dataSourceName);

            CosmosQueryStructure structure = new(context, parameters, _runtimeConfigProvider, metadataStoreProvider, _authorizationResolver, _gQLFilterParser);
            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();

            string queryString = _queryBuilder.Build(structure);
            QueryDefinition querySpec = new(queryString);
            QueryRequestOptions queryRequestOptions = new();

            CosmosClient client = _clientProvider.Clients[dataSourceName];
            Container container = client.GetDatabase(structure.Database).GetContainer(structure.Container);
            bool hasFilter = parameters.ContainsKey(QueryBuilder.FILTER_FIELD_NAME);
            string partitionKeyPath = hasFilter ? await GetPartitionKeyPath(container, metadataStoreProvider) : null;
            (string pointReadId, string partitionKeyValue) = GetReadKeys(structure, partitionKeyPath);

            foreach (KeyValuePair<string, DbConnectionParam> parameterEntry in structure.Parameters)
            {
                querySpec = querySpec.WithParameter(parameterEntry.Key, parameterEntry.Value.Value);
            }

            if (!string.IsNullOrEmpty(partitionKeyValue))
            {
                queryRequestOptions.PartitionKey = new PartitionKey(partitionKeyValue);
            }

            Task<JObject> ReadAsync() => ExecuteQueryAsync(structure, querySpec, queryRequestOptions, container, pointReadId, partitionKeyValue);
            JObject executeQueryResult;

            // Like SQL reads, evaluate database policies against the current document rather than a cached response.
            if (!structure.HasReadPolicy && runtimeConfig.CanUseCache(dataSourceName) && runtimeConfig.IsEntityCachingEnabled(structure.EntityName))
            {
                // The SQL uses a container alias; the item ID is already in its bound parameters.
                string dataSourceKey = JsonSerializer.Serialize(new
                {
                    dataSourceName,
                    structure.Database,
                    structure.Container,
                    partitionKeyValue,
                    structure.Continuation,
                    MaxItemCount = structure.IsPaginated ? structure.MaxItemCount : null
                });
                DatabaseQueryMetadata queryMetadata = new(queryText: queryString, dataSource: dataSourceKey, queryParameters: structure.Parameters);

                executeQueryResult = await _cache.GetOrSetAsync(ReadAsync, queryMetadata,
                    runtimeConfig.GetEntityCacheEntryTtl(structure.EntityName), runtimeConfig.GetEntityCacheEntryLevel(structure.EntityName));
            }
            else
            {
                executeQueryResult = await ReadAsync();
            }

            JsonDocument response = executeQueryResult != null ? JsonDocument.Parse(executeQueryResult.ToString()) : null;

            return new Tuple<JsonDocument, IMetadata>(response, null);
        }

        /// <summary>
        /// ExecuteQueryAsync Performs single partition and cross partition queries. 
        /// </summary>
        /// <param name="structure">CosmosQueryStructure</param>
        /// <param name="querySpec">QueryDefinition defining a Cosmos SQL Query</param>
        /// <param name="queryRequestOptions">The Cosmos query request options</param>
        /// <param name="container">CosmosDB Container</param>
        /// <param name="idValue">Item ID when the query can be satisfied by a point read in the requested partition</param>
        /// <param name="partitionKeyValue">PartitionKey Value</param>
        /// <returns>JObject</returns>
        private static async Task<JObject> ExecuteQueryAsync(
            CosmosQueryStructure structure,
            QueryDefinition querySpec,
            QueryRequestOptions queryRequestOptions,
            Container container,
            string idValue,
            string partitionKeyValue)
        {
            string requestContinuation = null;
            if (structure.IsPaginated)
            {
                queryRequestOptions.MaxItemCount = (int?)structure.MaxItemCount;
                requestContinuation = Base64Decode(structure.Continuation);
            }

            bool usePointRead = !string.IsNullOrEmpty(partitionKeyValue) && !string.IsNullOrEmpty(idValue);
            if (usePointRead)
            {
                JObject pointResult = await QueryByIdAndPartitionKey(container, idValue, partitionKeyValue, structure.IsPaginated);
                if (pointResult is not null || !structure.IsPaginated)
                {
                    return pointResult;
                }

                // A point-read 404 can also mean the container is missing. The scoped query
                // returns an empty connection for a missing item but propagates a container error.
            }

            using (FeedIterator<JObject> query = container.GetItemQueryIterator<JObject>(querySpec, requestContinuation, queryRequestOptions))
            {
                do
                {
                    FeedResponse<JObject> page = await query.ReadNextAsync();

                    if (structure.IsPaginated)
                    {
                        // For a point-read miss, confirm absence rather than returning an empty intermediate page with a cursor.
                        while (usePointRead && page.Count == 0 && query.HasMoreResults)
                        {
                            page = await query.ReadNextAsync();
                        }

                        JArray jarray = new();
                        IEnumerator<JObject> enumerator = page.GetEnumerator();
                        while (enumerator.MoveNext())
                        {
                            JObject item = enumerator.Current;
                            jarray.Add(item);
                        }

                        string responseContinuation = page.ContinuationToken;
                        if (string.IsNullOrEmpty(responseContinuation))
                        {
                            responseContinuation = null;
                        }

                        JObject res = new(
                            new JProperty(QueryBuilder.PAGINATION_TOKEN_FIELD_NAME, Base64Encode(responseContinuation)),
                            new JProperty(QueryBuilder.HAS_NEXT_PAGE_FIELD_NAME, responseContinuation != null),
                            new JProperty(QueryBuilder.PAGINATION_FIELD_NAME, jarray));

                        return res;
                    }

                    if (page.Count > 0)
                    {
                        return page.First();
                    }
                }
                while (query.HasMoreResults);
            }

            // Return null when query gets no result back
            return null;
        }

        /// <summary>
        /// Executes the given IMiddlewareContext of the GraphQL query and
        /// expecting a list of Json back.
        /// </summary>
        public async Task<Tuple<IEnumerable<JsonDocument>, IMetadata>> ExecuteListAsync(IMiddlewareContext context, IDictionary<string, object> parameters, string dataSourceName)
        {
            // TODO: fixme we have multiple rounds of serialization/deserialization JsomDocument/JObject
            // TODO: add support for nesting
            // TODO: add support for join query against another container
            // TODO: add support for TOP and Order-by push-down

            ISqlMetadataProvider metadataStoreProvider = _metadataProviderFactory.GetMetadataProvider(dataSourceName);
            CosmosQueryStructure structure = new(context, parameters, _runtimeConfigProvider, metadataStoreProvider, _authorizationResolver, _gQLFilterParser);
            CosmosClient client = _clientProvider.Clients[dataSourceName];
            Container container = client.GetDatabase(structure.Database).GetContainer(structure.Container);
            QueryDefinition querySpec = new(_queryBuilder.Build(structure));

            foreach (KeyValuePair<string, DbConnectionParam> parameterEntry in structure.Parameters)
            {
                querySpec = querySpec.WithParameter(parameterEntry.Key, parameterEntry.Value.Value);
            }

            QueryRequestOptions options = new();
            if (!string.IsNullOrEmpty(structure.PartitionKeyValue))
            {
                options.PartitionKey = new PartitionKey(structure.PartitionKeyValue);
            }

            using FeedIterator<JObject> resultSetIterator = container.GetItemQueryIterator<JObject>(querySpec, requestOptions: options);

            List<JsonDocument> resultsAsList = new();
            while (resultSetIterator.HasMoreResults)
            {
                FeedResponse<JObject> nextPage = await resultSetIterator.ReadNextAsync();
                IEnumerator<JObject> enumerator = nextPage.GetEnumerator();
                while (enumerator.MoveNext())
                {
                    JObject item = enumerator.Current;
                    resultsAsList.Add(JsonDocument.Parse(item.ToString()));
                }
            }

            return new Tuple<IEnumerable<JsonDocument>, IMetadata>(resultsAsList, null);
        }

        /// <inheritdoc />
        public Task<JsonDocument> ExecuteAsync(FindRequestContext context)
        {
            throw new NotImplementedException();
        }

        /// <inheritdoc />
        public Task<IActionResult> ExecuteAsync(StoredProcedureRequestContext context, string dataSourceName)
        {
            throw new NotImplementedException();
        }

        /// <inheritdoc />
        public JsonElement ResolveObject(JsonElement element, ObjectField fieldSchema, ref IMetadata metadata)
        {
            return element;
        }

        /// <inheritdoc />
        /// metadata is not used in this method, but it is required by the interface.
        public object ResolveList(JsonElement array, ObjectField fieldSchema, ref IMetadata metadata)
        {
            IType listType = fieldSchema.Type;
            // Is the List type nullable? [...]! vs [...]
            if (listType.IsNonNullType())
            {
                listType = listType.InnerType().InnerType();
            }
            else
            {
                listType = listType.InnerType();
            }

            // Is the type of the list values nullable?
            if (listType.IsNonNullType())
            {
                listType = listType.InnerType();
            }

            if (listType.IsObjectType())
            {
                return JsonSerializer.Deserialize<List<JsonElement>>(array);
            }

            return JsonSerializer.Deserialize(array, fieldSchema.RuntimeType);
        }

        /// <summary>
        /// Query cosmos container using a single partition key, returns a single document. 
        /// </summary>
        /// <param name="container"></param>
        /// <param name="idValue"></param>
        /// <param name="partitionKeyValue"></param>
        /// <param name="IsPaginated"></param>
        /// <returns></returns>
        private static async Task<JObject> QueryByIdAndPartitionKey(Container container, string idValue, string partitionKeyValue, bool IsPaginated)
        {
            try
            {
                JObject item = await container.ReadItemAsync<JObject>(idValue, new PartitionKey(partitionKeyValue));

                // If paginated, returning a Connection type document.
                if (IsPaginated)
                {
                    JObject res = new(
                         new JProperty(QueryBuilder.PAGINATION_TOKEN_FIELD_NAME, null),
                         new JProperty(QueryBuilder.HAS_NEXT_PAGE_FIELD_NAME, false),
                         new JProperty(QueryBuilder.PAGINATION_FIELD_NAME, new JArray { item }));
                    return res;
                }

                return item;
            }
            catch (CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound &&
                (!IsPaginated || ex.SubStatusCode == 0))
            {
                return null;
            }
        }

        private static async Task<string> GetPartitionKeyPath(Container container, ISqlMetadataProvider metadataStoreProvider)
        {
            string partitionKeyPath = metadataStoreProvider.GetPartitionKeyPath(container.Database.Id, container.Id);
            if (partitionKeyPath is not null)
            {
                return partitionKeyPath;
            }

            ContainerResponse properties = await container.ReadContainerAsync();
            partitionKeyPath = properties.Resource.PartitionKeyPath;
            metadataStoreProvider.SetPartitionKeyPath(container.Database.Id, container.Id, partitionKeyPath);

            return partitionKeyPath;
        }

#nullable enable

        /// <summary>
        /// A conjunctive equality can restrict the query to a partition. Return a point-read ID
        /// only if the ID and partition key equalities account for the entire query.
        /// </summary>
        private static (string? PointReadId, string? PartitionKey) GetReadKeys(CosmosQueryStructure structure, string? partitionKeyPath)
        {
            string? id = null;
            string? partitionKey = structure.PartitionKeyValue;
            bool keysOnly = true;
            foreach (Predicate predicate in structure.Predicates)
            {
                Visit(predicate);
            }

            bool canPointRead = keysOnly && !structure.HasReadPolicy && structure.Continuation is null && structure.OrderByColumns.Count == 0;
            return (canPointRead ? id : null, partitionKey);

            void Visit(Predicate predicate)
            {
                if (predicate.Op == PredicateOperation.AND &&
                    predicate.Left?.AsPredicate() is Predicate left && predicate.Right.AsPredicate() is Predicate right)
                {
                    Visit(left);
                    Visit(right);
                    return;
                }

                // Never infer a key from one branch of an OR, a subquery, or a non-string value.
                if (predicate.Op != PredicateOperation.Equal || predicate.Left?.AsColumn() is not Column column ||
                    predicate.Right.AsString() is not string parameterName ||
                    !structure.Parameters.TryGetValue(parameterName, out DbConnectionParam? parameter) || parameter.Value is not string value)
                {
                    keysOnly = false;
                    return;
                }

                const string root = CosmosQueryStructure.COSMOSDB_CONTAINER_DEFAULT_ALIAS;
                string qualifiedName = $"{column.TableAlias ?? root}.{column.ColumnName}";
                bool isId = qualifiedName == root + "." + QueryBuilder.ID_FIELD_NAME;
                bool isPartitionKey = qualifiedName.StartsWith(root + ".", StringComparison.Ordinal) &&
                    qualifiedName[root.Length..].Replace('.', '/') == partitionKeyPath;
                if (isId)
                {
                    keysOnly &= id is null || id == value;
                    id = value;
                }

                if (isPartitionKey)
                {
                    keysOnly &= partitionKey is null || partitionKey == value;
                    partitionKey ??= value;
                }

                keysOnly &= isId || isPartitionKey;
            }
        }

        private static string? Base64Encode(string plainText)
        {
            if (plainText == default)
            {
                return null;
            }

            byte[] plainTextBytes = Encoding.UTF8.GetBytes(plainText);
            return Convert.ToBase64String(plainTextBytes);
        }

        private static string? Base64Decode(string base64EncodedData)
        {
            if (base64EncodedData == default)
            {
                return null;
            }

            byte[] base64EncodedBytes = Convert.FromBase64String(base64EncodedData);
            return Encoding.UTF8.GetString(base64EncodedBytes);
        }
    }
}
