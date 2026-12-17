// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.GraphQLBuilder;
using Azure.DataApiBuilder.Service.GraphQLBuilder.GraphQLTypes;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using Azure.DataApiBuilder.Service.Services;
using HotChocolate.Authorization;
using HotChocolate.Execution.Processing;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Http;
using static Azure.DataApiBuilder.Core.Authorization.AuthorizationResolver;

namespace Azure.DataApiBuilder.Core.Resolvers
{
    public class CosmosQueryStructure : BaseQueryStructure
    {
        private readonly IMiddlewareContext _context;

        /// <summary>
        /// For any CosmosDB Query, the default alias for the container is 'c'
        /// </summary>
        public const string COSMOSDB_CONTAINER_DEFAULT_ALIAS = "c";

        private readonly string _containerAlias = COSMOSDB_CONTAINER_DEFAULT_ALIAS;
        public IncrementingInteger TableCounter { get; internal set; } = new();

        public override string SourceAlias { get => base.SourceAlias; set => base.SourceAlias = value; }

        public bool IsPaginated { get; internal set; }

        public string Container { get; internal set; }
        public string Database { get; internal set; }
        public string? Continuation { get; internal set; }
        public uint? MaxItemCount { get; internal set; }
        public string? PartitionKeyValue { get; internal set; }
        public List<OrderByColumn> OrderByColumns { get; internal set; }
        internal bool HasReadPolicy => !string.IsNullOrEmpty(DbPolicyPredicatesForOperations.GetValueOrDefault(EntityActionOperation.Read));
        internal ObjectType ModelType { get; set; }
        internal string ReadRole { get; private set; }

        public RuntimeConfigProvider RuntimeConfigProvider { get; internal set; }

        public string GetTableAlias()
        {
            return $"table{TableCounter.Next()}";
        }

        public CosmosQueryStructure(
            IMiddlewareContext context,
            IDictionary<string, object?> parameters,
            RuntimeConfigProvider provider,
            ISqlMetadataProvider metadataProvider,
            IAuthorizationResolver authorizationResolver,
            GQLFilterParser gQLFilterParser,
            IncrementingInteger? counter = null,
            List<Predicate>? predicates = null)
            : base(metadataProvider, authorizationResolver, gQLFilterParser, predicates: predicates, entityName: string.Empty, counter: counter)
        {
            _context = context;
            SourceAlias = _containerAlias;
            DatabaseObject.Name = _containerAlias;
            RuntimeConfigProvider = provider;
            Init(parameters);
        }

        private void AddSelectedColumns(Selection selection)
        {
            // Hot Chocolate's compiled selections expand fragments and preserve each alias of items.
            foreach (Selection child in _context.GetSelections(ModelType, selection))
            {
                Columns.Add(new LabelledColumn(string.Empty, SourceAlias, string.Empty, child.Field.Name));
            }
        }

        internal string ConfiguredEntity(ObjectType type) =>
            MetadataProvider.GetEntityName(GraphQLUtils.TryExtractGraphQLFieldModelName(type.Directives, out string? modelName) ? modelName : type.Name);

        internal void AuthorizeReadField(string fieldName, string failureMessage)
        {
            if (!ModelType.Fields.TryGetField(fieldName, out ObjectField? field) ||
                !AuthorizationResolver.AreColumnsAllowedForOperation(EntityName, ReadRole, EntityActionOperation.Read, [fieldName]) ||
                !AllowsDirectives(field.Directives))
            {
                throw new DataApiBuilderException(failureMessage, System.Net.HttpStatusCode.Forbidden,
                    DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed);
            }
        }

        private bool AllowsDirectives(DirectiveCollection directives) => directives[GraphQLUtils.AUTHORIZE_DIRECTIVE].All(directive =>
            GraphQLAuthorizationHandler.EvaluateDirective(_context.ContextData, directive.ToValue<AuthorizeDirective>(), AuthorizationResolver) == AuthorizeResult.Allowed);

        internal void AuthorizeReadEntity(ObjectType type)
        {
            if (!AuthorizationResolver.AreRoleAndOperationDefinedForEntity(ConfiguredEntity(type), ReadRole, EntityActionOperation.Read) ||
                !AllowsDirectives(type.Directives))
            {
                throw new DataApiBuilderException(DataApiBuilderException.AUTHORIZATION_FAILURE, System.Net.HttpStatusCode.Forbidden,
                    DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed);
            }
        }

        [MemberNotNull(nameof(Container))]
        [MemberNotNull(nameof(Database))]
        [MemberNotNull(nameof(OrderByColumns))]
        [MemberNotNull(nameof(ModelType))]
        [MemberNotNull(nameof(ReadRole))]
        private void Init(IDictionary<string, object?> queryParams)
        {
            Selection selection = _context.Selection;
            ObjectType underlyingType = selection.Field.Type.NamedType<ObjectType>();

            IsPaginated = QueryBuilder.IsPaginationType(underlyingType);
            OrderByColumns = new();
            ModelType = IsPaginated ? underlyingType.Fields[QueryBuilder.PAGINATION_FIELD_NAME].Type.NamedType<ObjectType>() : underlyingType;
            EntityName = ConfiguredEntity(ModelType);
            Database = MetadataProvider.GetSchemaName(EntityName);
            Container = MetadataProvider.GetDatabaseObjectName(EntityName);
            HttpContext httpContext = GraphQLFilterParser.GetHttpContextFromMiddlewareContext(_context);
            if (httpContext is null || !httpContext.Request.Headers.TryGetValue(CLIENT_ROLE_HEADER, out var role) ||
                role.Count != 1 || string.IsNullOrWhiteSpace(role[0]))
            {
                throw new DataApiBuilderException(DataApiBuilderException.AUTHORIZATION_FAILURE, System.Net.HttpStatusCode.Forbidden,
                    DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed);
            }

            ReadRole = role.ToString();
            AuthorizeReadEntity(ModelType);
            if (IsPaginated)
            {
                foreach (Selection field in _context.GetSelections(underlyingType, selection))
                {
                    if (field.Field.Name == QueryBuilder.PAGINATION_FIELD_NAME)
                    {
                        AddSelectedColumns(field);
                    }
                }
            }
            else
            {
                AddSelectedColumns(selection);
            }

            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                EntityActionOperation.Read, this, httpContext, AuthorizationResolver, MetadataProvider);

            RuntimeConfigProvider.TryGetConfig(out RuntimeConfig? runtimeConfig);
            // first and after will not be part of query parameters. They will be going into headers instead.
            // TODO: Revisit 'first' while adding support for TOP queries
            if (queryParams.ContainsKey(QueryBuilder.PAGE_START_ARGUMENT_NAME))
            {
                object? firstArgument = queryParams[QueryBuilder.PAGE_START_ARGUMENT_NAME];
                MaxItemCount = runtimeConfig?.GetPaginationLimit((int?)firstArgument);

                queryParams.Remove(QueryBuilder.PAGE_START_ARGUMENT_NAME);
            }
            else
            {
                // set max item count to default value.
                MaxItemCount = runtimeConfig?.DefaultPageSize();
            }

            if (queryParams.ContainsKey(QueryBuilder.PAGINATION_TOKEN_ARGUMENT_NAME))
            {
                Continuation = (string?)queryParams[QueryBuilder.PAGINATION_TOKEN_ARGUMENT_NAME];
                queryParams.Remove(QueryBuilder.PAGINATION_TOKEN_ARGUMENT_NAME);
            }

            if (queryParams.ContainsKey(QueryBuilder.PARTITION_KEY_FIELD_NAME))
            {
                PartitionKeyValue = (string?)queryParams[QueryBuilder.PARTITION_KEY_FIELD_NAME];
                queryParams.Remove(QueryBuilder.PARTITION_KEY_FIELD_NAME);
            }

            if (queryParams.ContainsKey("orderBy"))
            {
                object? orderByObject = queryParams["orderBy"];

                if (orderByObject is not null)
                {
                    OrderByColumns = ProcessGraphQLOrderByArg((List<ObjectFieldNode>)orderByObject);
                }

                queryParams.Remove("orderBy");
            }

            if (queryParams.ContainsKey(QueryBuilder.FILTER_FIELD_NAME))
            {
                object? filterObject = queryParams[QueryBuilder.FILTER_FIELD_NAME];

                if (filterObject is not null)
                {
                    List<ObjectFieldNode> filterFields = (List<ObjectFieldNode>)filterObject;
                    Predicates.Add(
                        GraphQLFilterParser.Parse(
                            _context,
                            filterArgumentSchema: selection.Field.Arguments[QueryBuilder.FILTER_FIELD_NAME],
                            fields: filterFields,
                            queryStructure: this));

                    // after parsing all the GraphQL filters,
                    // reset the source alias and object name to the generic container alias
                    // since these may potentially be updated due to the presence of nested filters.
                    SourceAlias = _containerAlias;
                    DatabaseObject.Name = _containerAlias;
                }
            }
            else
            {
                // As with SQL by-key reads, lookup keys identify the item independently of the fields a role can read.
                foreach (KeyValuePair<string, object?> parameter in queryParams)
                {
                    Predicates.Add(new Predicate(
                        new PredicateOperand(new Column(tableSchema: string.Empty, _containerAlias, parameter.Key)),
                        PredicateOperation.Equal,
                        new PredicateOperand($"{MakeDbConnectionParam(parameter.Value)}")
                    ));
                }
            }
        }

        /// <summary>
        /// Create a list of orderBy columns from the orderBy argument
        /// passed to the gql query
        /// </summary>
        private List<OrderByColumn> ProcessGraphQLOrderByArg(List<ObjectFieldNode> orderByFields)
        {
            List<OrderByColumn> orderByColumnsList = new();
            InputObjectType inputType = ExecutionHelper.InputObjectTypeFromIInputField(_context.Selection.Field.Arguments[QueryBuilder.ORDER_BY_FIELD_NAME]);

            foreach (ObjectFieldNode field in orderByFields)
            {
                string fieldName = field.Name.Value;
                object? direction = ExecutionHelper.ExtractValueFromIValueNode(field.Value, inputType.Fields[fieldName], _context.Variables);
                if (direction is null)
                {
                    continue;
                }

                AuthorizeReadField(fieldName, DataApiBuilderException.GRAPHQL_ORDERBY_FIELD_AUTHZ_FAILURE);
                orderByColumnsList.Add(new OrderByColumn(string.Empty, _containerAlias, fieldName,
                    direction: Equals(direction, nameof(OrderBy.DESC)) ? OrderBy.DESC : OrderBy.ASC));
            }

            return orderByColumnsList;
        }
    }
}
