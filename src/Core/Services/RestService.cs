// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using System.Web;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Parsers;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Core.Telemetry.Product;
using Azure.DataApiBuilder.Service.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace Azure.DataApiBuilder.Core.Services
{
    /// <summary>
    /// Service providing REST Api executions.
    /// </summary>
    public class RestService
    {
        private readonly IQueryEngineFactory _queryEngineFactory;
        private readonly IMutationEngineFactory _mutationEngineFactory;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IAuthorizationService _authorizationService;
        private readonly IAuthorizationResolver _authorizationResolver;
        private readonly IMetadataProviderFactory _sqlMetadataProviderFactory;
        private readonly RuntimeConfigProvider _runtimeConfigProvider;
        private readonly RequestValidator _requestValidator;

        public RestService(
            IQueryEngineFactory queryEngineFactory,
            IMutationEngineFactory mutationEngineFactory,
            IMetadataProviderFactory sqlMetadataProviderFactory,
            IHttpContextAccessor httpContextAccessor,
            IAuthorizationService authorizationService,
            RuntimeConfigProvider runtimeConfigProvider,
            RequestValidator requestValidator,
            IAuthorizationResolver authorizationResolver
            )
        {
            _queryEngineFactory = queryEngineFactory;
            _mutationEngineFactory = mutationEngineFactory;
            _httpContextAccessor = httpContextAccessor;
            _authorizationService = authorizationService;
            _authorizationResolver = authorizationResolver;
            _sqlMetadataProviderFactory = sqlMetadataProviderFactory;
            _runtimeConfigProvider = runtimeConfigProvider;
            _requestValidator = requestValidator;
        }

        /// <summary>
        /// Invokes the request parser to identify major components of the RestRequestContext
        /// and executes the given operation.
        /// </summary>
        /// <param name="entityName">The entity name.</param>
        /// <param name="operationType">The kind of operation to execute.</param>
        /// <param name="primaryKeyRoute">The primary key route. e.g. customerName/Xyz/saleOrderId/123</param>
        public async Task<IActionResult?> ExecuteAsync(
            string entityName,
            EntityActionOperation operationType,
            string? primaryKeyRoute)
        {
            // Begin before validation so rejected data operations are not lost. The session
            // suppresses this scope when a surrounding MCP operation already owns the call.
            using EngineTelemetryMeasurementScope? operation = BeginTelemetryOperation(entityName, operationType);
            try
            {
                IActionResult? result = await ExecuteCoreAsync(entityName, operationType, primaryKeyRoute);
                operation?.Complete(GetTelemetryOutcome(result));
                return result;
            }
            catch (OperationCanceledException)
            {
                operation?.Complete(EngineTelemetryOutcome.Canceled);
                throw;
            }
        }

        private async Task<IActionResult?> ExecuteCoreAsync(
            string entityName,
            EntityActionOperation operationType,
            string? primaryKeyRoute)
        {
            _requestValidator.ValidateEntity(entityName);
            string dataSourceName = _runtimeConfigProvider.GetConfig().GetDataSourceNameFromEntityName(entityName);
            ISqlMetadataProvider sqlMetadataProvider = _sqlMetadataProviderFactory.GetMetadataProvider(dataSourceName);
            DatabaseObject dbObject = sqlMetadataProvider.EntityToDatabaseObject[entityName];

            QueryString? query = GetHttpContext().Request.QueryString;
            string queryString = query is null ? string.Empty : GetHttpContext().Request.QueryString.ToString();

            // Read the request body early so it can be used for downstream processing.
            string requestBody = string.Empty;
            using (StreamReader reader = new(GetHttpContext().Request.Body))
            {
                requestBody = await reader.ReadToEndAsync();
            }

            if (dbObject.SourceType is not EntitySourceType.StoredProcedure)
            {
                await AuthorizationCheckForRequirementAsync(resource: entityName, requirement: new EntityRoleOperationPermissionsRequirement());
            }
            else
            {
                await AuthorizationCheckForRequirementAsync(resource: entityName, requirement: new StoredProcedurePermissionsRequirement());
            }

            RestRequestContext context;

            // If request has resolved to a stored procedure entity, initialize and validate appropriate request context
            if (dbObject.SourceType is EntitySourceType.StoredProcedure)
            {
                if (!IsHttpMethodAllowedForStoredProcedure(entityName))
                {
                    throw new DataApiBuilderException(
                        message: "This operation is not supported.",
                        statusCode: HttpStatusCode.MethodNotAllowed,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.BadRequest);
                }

                PopulateStoredProcedureContext(
                    operationType,
                    dbObject,
                    entityName,
                    queryString,
                    primaryKeyRoute,
                    requestBody,
                    out context);
            }
            else
            {
                switch (operationType)
                {
                    case EntityActionOperation.Read:
                        context = new FindRequestContext(
                            entityName,
                            dbo: dbObject,
                            isList: string.IsNullOrEmpty(primaryKeyRoute));
                        break;
                    case EntityActionOperation.Insert:
                        RequestValidator.ValidatePrimaryKeyRouteAndQueryStringInURL(operationType, primaryKeyRoute, queryString);
                        JsonElement insertPayloadRoot = RequestValidator.ValidateAndParseRequestBody(requestBody);
                        context = new InsertRequestContext(
                            entityName,
                            dbo: dbObject,
                            insertPayloadRoot,
                            operationType);
                        if (context.DatabaseObject.SourceType is EntitySourceType.Table)
                        {
                            _requestValidator.ValidateInsertRequestContext((InsertRequestContext)context);
                        }

                        break;
                    case EntityActionOperation.Delete:
                        RequestValidator.ValidatePrimaryKeyRouteAndQueryStringInURL(operationType, primaryKeyRoute);
                        context = new DeleteRequestContext(entityName,
                                                           dbo: dbObject,
                                                           isList: false);
                        break;
                    case EntityActionOperation.Update:
                    case EntityActionOperation.UpdateIncremental:
                    case EntityActionOperation.Upsert:
                    case EntityActionOperation.UpsertIncremental:
                        // For Upsert/UpsertIncremental, a keyless URL is allowed. When the
                        // primary key route is absent, ValidateUpsertRequestContext checks that
                        // the body contains all non-auto-generated PK columns so the mutation
                        // engine can resolve the target row (or insert a new one).
                        // Update/UpdateIncremental always require the PK in the URL.
                        if (!string.IsNullOrEmpty(primaryKeyRoute))
                        {
                            RequestValidator.ValidatePrimaryKeyRouteAndQueryStringInURL(operationType, primaryKeyRoute);
                        }
                        else if (operationType is not EntityActionOperation.Upsert and
                                 not EntityActionOperation.UpsertIncremental)
                        {
                            RequestValidator.ValidatePrimaryKeyRouteAndQueryStringInURL(operationType, primaryKeyRoute);
                        }

                        JsonElement upsertPayloadRoot = RequestValidator.ValidateAndParseRequestBody(requestBody);
                        context = new UpsertRequestContext(
                            entityName,
                            dbo: dbObject,
                            upsertPayloadRoot,
                            operationType);
                        if (context.DatabaseObject.SourceType is EntitySourceType.Table)
                        {
                            _requestValidator.ValidateUpsertRequestContext(
                                (UpsertRequestContext)context,
                                isPrimaryKeyInUrl: !string.IsNullOrEmpty(primaryKeyRoute),
                                authorizationResolver: _authorizationResolver,
                                clientRole: GetHttpContext().Request.Headers[Azure.DataApiBuilder.Core.Authorization.AuthorizationResolver.CLIENT_ROLE_HEADER].ToString());
                        }

                        break;
                    default:
                        throw new DataApiBuilderException(
                            message: "This operation is not supported.",
                            statusCode: HttpStatusCode.BadRequest,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.BadRequest);
                }

                if (!string.IsNullOrEmpty(primaryKeyRoute))
                {
                    // After parsing primary key, the Context will be populated with the
                    // correct PrimaryKeyValuePairs.
                    RequestParser.ParsePrimaryKey(primaryKeyRoute, context);
                    _requestValidator.ValidatePrimaryKey(context);
                }

                if (!string.IsNullOrWhiteSpace(queryString))
                {
                    context.RawQueryString = queryString;
                    context.ParsedQueryString = HttpUtility.ParseQueryString(queryString);
                    RequestParser.ParseQueryString(context, sqlMetadataProvider);
                }
            }

            // At this point for DELETE, the primary key should be populated in the Request Context.
            _requestValidator.ValidateRequestContext(context);

            // The final authorization check on columns occurs after the request is fully parsed and validated.
            // Stored procedures do not yet have semantics defined for column-level permissions
            if (dbObject.SourceType is not EntitySourceType.StoredProcedure)
            {
                await AuthorizationCheckForRequirementAsync(resource: context, requirement: new ColumnsPermissionsRequirement());
            }

            switch (operationType)
            {
                case EntityActionOperation.Read:
                    return await DispatchQuery(context, sqlMetadataProvider.GetDatabaseType());
                case EntityActionOperation.Insert:
                case EntityActionOperation.Delete:
                case EntityActionOperation.Update:
                case EntityActionOperation.UpdateIncremental:
                case EntityActionOperation.Upsert:
                case EntityActionOperation.UpsertIncremental:
                    return await DispatchMutation(context, sqlMetadataProvider.GetDatabaseType());
                default:
                    throw new NotSupportedException("This operation is not yet supported.");
            }
        }

        private EngineTelemetryMeasurementScope? BeginTelemetryOperation(string entityName, EntityActionOperation operationType)
        {
            EngineTelemetrySession? session = _runtimeConfigProvider.ProductTelemetry;
            if (session?.IsEnabled != true)
            {
                return null;
            }

            EngineTelemetryOperation operation = operationType switch
            {
                EntityActionOperation.Read => EngineTelemetryOperation.Read,
                EntityActionOperation.Execute => EngineTelemetryOperation.Execute,
                EntityActionOperation.Create or EntityActionOperation.Insert or EntityActionOperation.Delete or
                EntityActionOperation.Update or EntityActionOperation.UpdateGraphQL or EntityActionOperation.Patch or
                EntityActionOperation.UpdateIncremental or EntityActionOperation.Upsert or EntityActionOperation.UpsertIncremental
                    => EngineTelemetryOperation.Write,
                _ => EngineTelemetryOperation.Unknown
            };

            // Stored procedures execute regardless of the HTTP verb used to expose them.
            // Do not load configuration or inspect request content solely for telemetry.
            if (!string.IsNullOrEmpty(entityName) &&
                _runtimeConfigProvider.TryGetLoadedConfig(out RuntimeConfig? config) &&
                config.Entities.TryGetValue(entityName, out Entity? entity) &&
                entity?.Source?.Type is EntitySourceType.StoredProcedure)
            {
                operation = EngineTelemetryOperation.Execute;
            }

            return session.BeginOperation(entityName, operation);
        }

        private static EngineTelemetryOutcome GetTelemetryOutcome(IActionResult? result)
        {
            // RestController turns a null result into a 404, not a successful empty response.
            if (result is null)
            {
                return EngineTelemetryOutcome.Failure;
            }

            int? statusCode = (result as IStatusCodeActionResult)?.StatusCode;
            if (statusCode is null)
            {
                statusCode = result switch
                {
                    ObjectResult { Value: ProblemDetails problem } => problem.Status ?? StatusCodes.Status500InternalServerError,
                    ObjectResult or JsonResult or ContentResult or EmptyResult => StatusCodes.Status200OK,
                    ForbidResult => StatusCodes.Status403Forbidden,
                    ChallengeResult => StatusCodes.Status401Unauthorized,
                    _ => null
                };
            }

            return statusCode switch
            {
                >= StatusCodes.Status200OK and < StatusCodes.Status300MultipleChoices => EngineTelemetryOutcome.Success,
                >= StatusCodes.Status400BadRequest and < 600 => EngineTelemetryOutcome.Failure,
                _ => EngineTelemetryOutcome.Unknown
            };
        }

        /// <summary>
        /// Dispatch execution of a request context to the query engine
        /// The two overloads to ExecuteAsync take FindRequestContext and StoredProcedureRequestContext
        /// </summary>
        private async Task<IActionResult> DispatchQuery(RestRequestContext context, DatabaseType databaseType)
        {
            IQueryEngine queryEngine = _queryEngineFactory.GetQueryEngine(databaseType);

            string dataSourceName = _runtimeConfigProvider.GetConfig().GetDataSourceNameFromEntityName(context.EntityName);

            if (context is FindRequestContext findRequestContext)
            {
                using JsonDocument? restApiResponse = await queryEngine.ExecuteAsync(findRequestContext);
                return restApiResponse is null ? SqlResponseHelpers.FormatFindResult(JsonDocument.Parse("[]").RootElement.Clone(), findRequestContext, _sqlMetadataProviderFactory.GetMetadataProvider(dataSourceName), _runtimeConfigProvider.GetConfig(), GetHttpContext(), _authorizationResolver)
                                               : SqlResponseHelpers.FormatFindResult(restApiResponse.RootElement.Clone(), findRequestContext, _sqlMetadataProviderFactory.GetMetadataProvider(dataSourceName), _runtimeConfigProvider.GetConfig(), GetHttpContext(), _authorizationResolver);
            }
            else if (context is StoredProcedureRequestContext storedProcedureRequestContext)
            {
                return await queryEngine.ExecuteAsync(storedProcedureRequestContext, dataSourceName);
            }
            else
            {
                throw new NotSupportedException("This operation is not yet supported.");
            }
        }

        /// <summary>
        /// Dispatch execution of a request context to the mutation engine
        /// The two overloads to ExecuteAsync take StoredProcedureRequestContext and RestRequestContext
        /// </summary>
        private Task<IActionResult?> DispatchMutation(RestRequestContext context, DatabaseType databaseType)
        {
            IMutationEngine mutationEngine = _mutationEngineFactory.GetMutationEngine(databaseType);
            string dataSourceName = _runtimeConfigProvider.GetConfig().GetDataSourceNameFromEntityName(context.EntityName);
            return context switch
            {
                StoredProcedureRequestContext => mutationEngine.ExecuteAsync((StoredProcedureRequestContext)context, dataSourceName),
                _ => mutationEngine.ExecuteAsync(context)
            };
        }

        /// <summary>
        /// Populates the request context when the representative database object is a stored procedure.
        /// Stored procedures support arbitrary keys in the query string, so the read operation behaves differently
        /// than for requests on non-stored procedure entities.
        /// </summary>
        private void PopulateStoredProcedureContext(
            EntityActionOperation operationType,
            DatabaseObject dbObject,
            string entityName,
            string queryString,
            string? primaryKeyRoute,
            string requestBody,
            out RestRequestContext context)
        {
            switch (operationType)
            {

                case EntityActionOperation.Read:
                    // Parameters passed in query string, request body is ignored for find requests
                    context = new StoredProcedureRequestContext(
                        entityName,
                        dbo: dbObject,
                        requestPayloadRoot: null,
                        operationType);

                    // Don't want to use RequestParser.ParseQueryString here since for all non-sp requests,
                    // arbitrary keys shouldn't be allowed/recognized in the querystring.
                    // So, for the time being, filter, select, etc. fields aren't populated for sp requests
                    // So, $filter will be treated as any other parameter (inevitably will raise a Bad Request)
                    if (!string.IsNullOrWhiteSpace(queryString))
                    {
                        context.RawQueryString = queryString;
                        context.ParsedQueryString = HttpUtility.ParseQueryString(queryString);
                    }

                    break;
                case EntityActionOperation.Insert:
                case EntityActionOperation.Delete:
                case EntityActionOperation.Update:
                case EntityActionOperation.UpdateIncremental:
                case EntityActionOperation.Upsert:
                case EntityActionOperation.UpsertIncremental:
                    // Stored procedure call is semantically identical for all methods except Find.
                    // So, we can effectively treat it as Insert operation - throws error if query string is non-empty.
                    RequestValidator.ValidatePrimaryKeyRouteAndQueryStringInURL(EntityActionOperation.Insert, queryString);
                    JsonElement requestPayloadRoot = RequestValidator.ValidateAndParseRequestBody(requestBody);
                    context = new StoredProcedureRequestContext(
                        entityName,
                        dbo: dbObject,
                        requestPayloadRoot,
                        operationType);
                    break;
                default:
                    throw new DataApiBuilderException(
                        message: "This operation is not supported.",
                        statusCode: HttpStatusCode.BadRequest,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.BadRequest);
            }

            // Throws bad request if primaryKeyRoute set
            RequestValidator.ValidateStoredProcedureRequest(primaryKeyRoute);

            // At this point, either query string or request body is populated with params, so resolve which will be passed
            ((StoredProcedureRequestContext)context).PopulateResolvedParameters();

            // Validate the request parameters
            _requestValidator.ValidateStoredProcedureRequestContext((StoredProcedureRequestContext)context);
        }

        /// <summary>
        /// Returns whether the stored procedure backed entity allows the
        /// request's HTTP method. e.g. when an entity is only configured for "GET"
        /// and the request method is "POST" this method will return false.
        /// </summary>
        /// <param name="entityName">Name of the entity.</param>
        /// <returns>True if the operation is allowed. False, otherwise.</returns>
        private bool IsHttpMethodAllowedForStoredProcedure(string entityName)
        {
            if (TryGetStoredProcedureRESTVerbs(entityName, out List<SupportedHttpVerb>? httpVerbs))
            {
                HttpContext? httpContext = _httpContextAccessor.HttpContext;
                if (httpContext is not null
                    && Enum.TryParse(httpContext.Request.Method, ignoreCase: true, out SupportedHttpVerb method)
                    && httpVerbs.Contains(method))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Gets the list of HTTP methods defined for entities representing stored procedures.
        /// When no explicit REST method configuration is present for a stored procedure entity,
        /// the default method "POST" is populated in httpVerbs.
        /// </summary>
        /// <param name="entityName">Name of the entity.</param>
        /// <param name="httpVerbs">Out Param: List of http verbs configured for stored procedure backed entity.</param>
        /// <returns>True, with a list of HTTP verbs. False, when entity is not found in config
        /// or entity is not a stored procedure, and httpVerbs will be null.</returns>
        private bool TryGetStoredProcedureRESTVerbs(string entityName, [NotNullWhen(true)] out List<SupportedHttpVerb>? httpVerbs)
        {
            if (_runtimeConfigProvider.TryGetConfig(out RuntimeConfig? runtimeConfig))
            {
                if (runtimeConfig.Entities.TryGetValue(entityName, out Entity? entity))
                {
                    SupportedHttpVerb[] methods;
                    if (entity.Rest.Methods is not null)
                    {
                        methods = entity.Rest.Methods;
                    }
                    else
                    {
                        methods = (entity.Rest.Enabled) ? new SupportedHttpVerb[] { SupportedHttpVerb.Post } : Array.Empty<SupportedHttpVerb>();
                    }

                    httpVerbs = new(methods);
                    return true;
                }
            }

            httpVerbs = null;
            return false;
        }

        /// <summary>
        /// Input route: {pathBase}/{entity}/{pkName}/{pkValue}
        /// Validates that the {pathBase} value matches the configured REST path.
        /// Returns {entity}/{pkName}/{pkValue} after stripping {pathBase}
        /// and the preceding slash /.
        /// </summary>
        /// <param name="route">{pathBase}/{entity}/{pkName}/{pkValue} with no starting '/'.</param>
        /// <returns>Route without pathBase and without a forward slash.</returns>
        /// <exception cref="DataApiBuilderException">Raised when the routes path base
        /// does not match the configured REST path or the global REST endpoint is disabled.</exception>
        public string GetRouteAfterPathBase(string route)
        {
            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();
            string configuredRestPathBase = runtimeConfig.RestPath;

            // Strip the leading '/' from the REST path provided in the runtime configuration
            // because the input argument 'route' has no starting '/'.
            // The RuntimeConfigProvider enforces the expectation that the configured REST path starts with a
            // forward slash '/'.
            configuredRestPathBase = configuredRestPathBase.Substring(1);

            if (route.Equals(runtimeConfig.McpPath.Substring(1))
                && !runtimeConfig.IsMcpEnabled)
            {
                throw new DataApiBuilderException(
                    message: $"Route {route} was not found.",
                    statusCode: HttpStatusCode.NotFound,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.GlobalMcpEndpointDisabled);
            }

            if (!route.StartsWith(configuredRestPathBase))
            {
                throw new DataApiBuilderException(
                    message: $"Invalid Path for route: {route}.",
                    statusCode: HttpStatusCode.BadRequest,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.BadRequest);
            }

            // Drop {pathBase}/ from {pathBase}/{entityName}/{pkName}/{pkValue}
            // resulting in: {entityName}/{pkName}/{pkValue}
            return route.Substring(configuredRestPathBase.Length).TrimStart('/');
        }

        /// <summary>
        /// When configuration exists and the REST endpoint is enabled,
        /// return the configured REST endpoint path.
        /// </summary>
        /// <param name="configuredRestRoute">The configured REST route path</param>
        /// <returns>True when configuredRestRoute is defined, otherwise false.</returns>
        public bool TryGetRestRouteFromConfig([NotNullWhen(true)] out string? configuredRestRoute)
        {
            if (_runtimeConfigProvider.TryGetConfig(out RuntimeConfig? config) &&
                config.IsRestEnabled)
            {
                configuredRestRoute = config.RestPath;
                return true;
            }

            configuredRestRoute = null;
            return false;
        }

        /// <summary>
        /// Tries to get the Entity name and primary key route from the provided string
        /// by matching against configured entity paths (which may include '/' for sub-directories)
        /// using longest-prefix matching, then treating the remaining suffix as the primary key route.
        /// 
        /// For example, a request route should be of the form
        /// {EntityPath}/{PKColumn}/{PkValue}/{PKColumn}/{PKValue}...
        /// where {EntityPath} may be a single segment like "books" or multi-segment like "shopping-cart/item".
        /// 
        /// Uses longest-prefix matching (most-specific match wins). When multiple
        /// entity paths could match, the longest matching path takes precedence. For example,
        /// if both "cart" and "cart/item" are valid entity paths, a request to
        /// "cart/item/id/123" will match "cart/item" with primaryKeyRoute "id/123".
        /// </summary>
        /// <param name="routeAfterPathBase">The request route (no '/' prefix) containing the entity path
        /// (and optionally primary key).</param>
        /// <returns>entity name associated with entity path and primary key route.</returns>
        /// <exception cref="DataApiBuilderException"></exception>
        public (string, string) GetEntityNameAndPrimaryKeyRouteFromRoute(string routeAfterPathBase)
        {

            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();

            // Split routeAfterPath to extract segments
            string[] segments = routeAfterPathBase.Split('/');

            // Try longest paths first (most-specific match wins)
            // Start with all segments, then remove one at a time
            for (int i = segments.Length; i >= 1; i--)
            {
                string entityPath = string.Join("/", segments.Take(i));
                if (runtimeConfig.TryGetEntityNameFromPath(entityPath, out string? entityName))
                {
                    // Found entity
                    string primaryKeyRoute = i < segments.Length ? string.Join("/", segments.Skip(i)) : string.Empty;
                    return (entityName!, primaryKeyRoute);
                }
            }

            // No entity found - show the full path for better debugging
            throw new DataApiBuilderException(
                message: $"Invalid Entity path: {routeAfterPathBase}.",
                statusCode: HttpStatusCode.NotFound,
                subStatusCode: DataApiBuilderException.SubStatusCodes.EntityNotFound);
        }

        /// <summary>
        /// Gets the httpContext for the current request.
        /// </summary>
        /// <returns>Request's httpContext.</returns>
        private HttpContext GetHttpContext()
        {
            return _httpContextAccessor.HttpContext!;
        }

        /// <summary>
        /// Performs authorization check for REST with a single requirement.
        /// Called when the relevant metadata has been parsed from the request.
        /// </summary>
        /// <param name="resource">Request metadata object (RestRequestContext, DatabaseObject, or null)</param>
        /// <param name="requirement">The authorization check to perform.</param>
        /// <returns>No return value. If this method succeeds, the request is authorized for the requirement.</returns>
        /// <exception cref="ArgumentNullException">Thrown when the resource is null
        /// for requirements which need one.</exception>
        /// <exception cref="DataApiBuilderException">Thrown when authorization fails.
        /// Results in server returning 403 Unauthorized.</exception>
        public async Task AuthorizationCheckForRequirementAsync(object? resource, IAuthorizationRequirement requirement)
        {
            if (requirement is not RoleContextPermissionsRequirement && resource is null)
            {
                throw new ArgumentNullException(paramName: "resource", message: $"Resource can't be null for the requirement: {requirement.GetType()}");
            }

            AuthorizationResult authorizationResult = await _authorizationService.AuthorizeAsync(
                user: GetHttpContext().User,
                resource: resource,
                requirements: new[] { requirement });

            if (!authorizationResult.Succeeded)
            {
                // Authorization failed so the request terminates.
                throw new DataApiBuilderException(
                    message: DataApiBuilderException.AUTHORIZATION_FAILURE,
                    statusCode: HttpStatusCode.Forbidden,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed);
            }
        }

        /// <summary>
        /// Converts http verb type of RestRequestContext object to the
        /// matching CRUD operation, to facilitate authorization checks.
        /// </summary>
        /// <returns>The CRUD operation for the given http verb.</returns>
        public static EntityActionOperation HttpVerbToOperations(string httpVerbName)
        {
            switch (httpVerbName)
            {
                case "POST":
                    return EntityActionOperation.Create;
                case "PUT":
                case "PATCH":
                    // Please refer to the use of this method, which is to look out for policy based on crud operation type.
                    // Since create doesn't have filter predicates, PUT/PATCH would resolve to update operation.
                    return EntityActionOperation.Update;
                case "DELETE":
                    return EntityActionOperation.Delete;
                case "GET":
                    return EntityActionOperation.Read;
                default:
                    throw new DataApiBuilderException(
                        message: "Unsupported operation type.",
                        statusCode: HttpStatusCode.BadRequest,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.BadRequest
                    );
            }
        }
    }
}
