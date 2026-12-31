// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Parsers;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Service.Exceptions;
using HotChocolate.Language;
using Microsoft.Extensions.Logging;
using static Azure.DataApiBuilder.Service.GraphQLBuilder.GraphQLNaming;
using KeyNotFoundException = System.Collections.Generic.KeyNotFoundException;

[assembly: InternalsVisibleTo("Azure.DataApiBuilder.Service.Tests")]
namespace Azure.DataApiBuilder.Core.Services
{
    /// <summary>
    /// Reads schema information from the database to make it
    /// available for the GraphQL/REST services.
    /// </summary>
    public abstract class SqlMetadataProvider<ConnectionT, DataAdapterT, CommandT> : ISqlMetadataProvider
        where ConnectionT : DbConnection, new()
        where DataAdapterT : DbDataAdapter, new()
        where CommandT : DbCommand, new()
    {
        private ODataParser _oDataParser = new();

        private readonly DatabaseType _databaseType;

        // Represents the linking entities created by DAB to support multiple mutations for entities having an M:N relationship between them.
        protected Dictionary<string, Entity> _linkingEntities = new();

        protected readonly string _dataSourceName;

        // Represents the entities exposed in the runtime config.
        private IReadOnlyDictionary<string, Entity> Entities => new ReadOnlyDictionary<string, Entity>(_runtimeConfigProvider.GetConfig().Entities.Where(x => string.Equals(_runtimeConfigProvider.GetConfig().GetDataSourceNameFromEntityName(x.Key), _dataSourceName, StringComparison.OrdinalIgnoreCase)).ToDictionary(x => x.Key, x => x.Value));

        // Represents the autoentities exposed in the runtime config.
        private IReadOnlyDictionary<string, Autoentity> Autoentities => new ReadOnlyDictionary<string, Autoentity>(_runtimeConfigProvider.GetConfig().Autoentities.Where(x => string.Equals(_runtimeConfigProvider.GetConfig().GetDataSourceNameFromAutoentityName(x.Key), _dataSourceName, StringComparison.OrdinalIgnoreCase)).ToDictionary(x => x.Key, x => x.Value));

        // Dictionary containing mapping of graphQL stored procedure exposed query/mutation name
        // to their corresponding entity names defined in the config.
        public Dictionary<string, string> GraphQLStoredProcedureExposedNameToEntityNameMap { get; set; } = new();

        // Contains all the referencing and referenced columns for each pair
        // of referencing and referenced tables.
        public Dictionary<RelationShipPair, ForeignKeyDefinition>? PairToFkDefinition { get; set; }

        /// <summary>
        /// Maps {entityName, relationshipName} to the ForeignKeyDefinition defined for the relationship.
        /// The ForeignKeyDefinition denotes referencing/referenced fields and whether the referencing/referenced fields
        /// apply to the target or source entity as defined in the relationship in the config file.
        /// </summary>
        public Dictionary<EntityRelationshipKey, ForeignKeyDefinition> RelationshipToFkDefinition { get; set; } = new();

        protected IQueryExecutor QueryExecutor { get; }

        protected const int NUMBER_OF_RESTRICTIONS = 4;

        protected string ConnectionString { get; init; }

        protected IQueryBuilder SqlQueryBuilder { get; init; }

        protected DataSet EntitiesDataSet { get; init; }

        private RuntimeConfigProvider _runtimeConfigProvider;

        private RuntimeConfigValidator _runtimeConfigValidator;

        private Dictionary<string, Dictionary<string, string>> EntityBackingColumnsToExposedNames { get; } = new();

        private Dictionary<string, Dictionary<string, string>> EntityExposedNamesToBackingColumnNames { get; } = new();

        // Keyed by schema table, which entities over the same database object share.
        private readonly Dictionary<DataTable, UnreadableColumns> _unreadableColumnsBySchemaTable = new();

        protected IAbstractQueryManagerFactory QueryManagerFactory { get; init; }

        /// <summary>
        /// Maps an entity name to a DatabaseObject.
        /// </summary>
        public virtual Dictionary<string, DatabaseObject> EntityToDatabaseObject { get; set; } =
            new(StringComparer.InvariantCulture);

        protected readonly ILogger<ISqlMetadataProvider> _logger;

        public readonly bool _isValidateOnly;
        public List<Exception> SqlMetadataExceptions { get; private set; } = new();

        private void HandleOrRecordException(Exception e)
        {
            if (_isValidateOnly)
            {
                SqlMetadataExceptions.Add(e);
            }
            else
            {
                throw e;
            }
        }

        public SqlMetadataProvider(
            RuntimeConfigProvider runtimeConfigProvider,
            RuntimeConfigValidator runtimeConfigValidator,
            IAbstractQueryManagerFactory engineFactory,
            ILogger<ISqlMetadataProvider> logger,
            string dataSourceName,
            bool isValidateOnly = false)
        {
            RuntimeConfig runtimeConfig = runtimeConfigProvider.GetConfig();
            _runtimeConfigProvider = runtimeConfigProvider;
            _runtimeConfigValidator = runtimeConfigValidator;
            _dataSourceName = dataSourceName;
            _databaseType = runtimeConfig.GetDataSourceFromDataSourceName(dataSourceName).DatabaseType;
            _logger = logger;
            _isValidateOnly = isValidateOnly;
            LogRestPathsForEntities(runtimeConfig, Entities);

            ConnectionString = runtimeConfig.GetDataSourceFromDataSourceName(dataSourceName).ConnectionString;
            EntitiesDataSet = new();
            QueryManagerFactory = engineFactory;
            SqlQueryBuilder = QueryManagerFactory.GetQueryBuilder(_databaseType);
            QueryExecutor = QueryManagerFactory.GetQueryExecutor(_databaseType);
        }

        /// <inheritdoc />
        public ODataParser GetODataParser()
        {
            return _oDataParser;
        }

        /// <inheritdoc />
        public DatabaseType GetDatabaseType()
        {
            return _databaseType;
        }

        /// <summary>
        /// Obtains the underlying query builder.
        /// </summary>
        /// <returns></returns>
        public IQueryBuilder GetQueryBuilder()
        {
            return SqlQueryBuilder;
        }

        /// <inheritdoc />
        public virtual string GetSchemaName(string entityName)
        {
            if (!EntityToDatabaseObject.TryGetValue(entityName, out DatabaseObject? databaseObject))
            {
                throw new DataApiBuilderException(message: $"Database object for entity '{entityName}' has not been inferred.",
                    statusCode: HttpStatusCode.InternalServerError,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.EntityNotFound);
            }

            return databaseObject!.SchemaName;
        }

        /// <summary>
        /// Gets the database name. This method is only relevant for MySql where the terms schema and database are used interchangeably.
        /// </summary>
        public virtual string GetDatabaseName() => string.Empty;

        /// <inheritdoc />
        public string GetDatabaseObjectName(string entityName)
        {
            if (!EntityToDatabaseObject.TryGetValue(entityName, out DatabaseObject? databaseObject))
            {
                throw new DataApiBuilderException(message: $"Database object for entity '{entityName}' has not been inferred.",
                    statusCode: HttpStatusCode.InternalServerError,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.EntityNotFound);
            }

            return databaseObject!.Name;
        }

        /// <inheritdoc />
        public SourceDefinition GetSourceDefinition(string entityName)
        {
            if (!EntityToDatabaseObject.TryGetValue(entityName, out DatabaseObject? databaseObject))
            {
                throw new DataApiBuilderException(message: $"Database object for entity '{entityName}' has not been inferred.",
                    statusCode: HttpStatusCode.InternalServerError,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.EntityNotFound);
            }

            return databaseObject.SourceDefinition;
        }

        /// <inheritdoc />
        public StoredProcedureDefinition GetStoredProcedureDefinition(string entityName)
        {
            if (!EntityToDatabaseObject.TryGetValue(entityName, out DatabaseObject? databaseObject))
            {
                throw new DataApiBuilderException(message: $"Stored procedure definition for entity '{entityName}' has not been inferred.",
                    statusCode: HttpStatusCode.InternalServerError,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.EntityNotFound);
            }

            return ((DatabaseStoredProcedure)databaseObject).StoredProcedureDefinition;
        }

        /// <inheritdoc />
        public bool TryGetExposedColumnName(string entityName, string backingFieldName, [NotNullWhen(true)] out string? name)
        {
            if (!EntityBackingColumnsToExposedNames.TryGetValue(entityName, out Dictionary<string, string>? backingToExposed))
            {
                throw new KeyNotFoundException($"Initialization of metadata incomplete for entity: {entityName}");
            }

            if (backingToExposed.TryGetValue(backingFieldName, out name))
            {
                return true;
            }

            if (Entities.TryGetValue(entityName, out Entity? entityDefinition) && entityDefinition.Fields is not null)
            {
                // Find the field by backing name and use its Alias if present.
                FieldMetadata? matched = entityDefinition
                    .Fields
                    .FirstOrDefault(f => f.Name.Equals(backingFieldName, StringComparison.OrdinalIgnoreCase)
                                        && !string.IsNullOrEmpty(f.Alias));

                if (matched is not null)
                {
                    name = matched.Alias!;
                    return true;
                }
            }

            name = null;
            return false;
        }

        /// <inheritdoc />
        public bool TryGetBackingColumn(string entityName, string field, [NotNullWhen(true)] out string? name)
        {
            Dictionary<string, string>? exposedNamesToBackingColumnsMap;
            if (!EntityExposedNamesToBackingColumnNames.TryGetValue(entityName, out exposedNamesToBackingColumnsMap))
            {
                throw new KeyNotFoundException($"Initialization of metadata incomplete for entity: {entityName}");
            }

            if (exposedNamesToBackingColumnsMap.TryGetValue(field, out name))
            {
                return true;
            }

            if (Entities.TryGetValue(entityName, out Entity? entityDefinition) && entityDefinition.Fields is not null)
            {
                FieldMetadata? matchedField = entityDefinition.Fields.FirstOrDefault(f =>
                        f.Alias != null && f.Alias.Equals(field, StringComparison.OrdinalIgnoreCase));

                if (matchedField is not null)
                {
                    name = matchedField.Name;
                    return true;
                }
            }

            return exposedNamesToBackingColumnsMap.TryGetValue(field, out name);
        }

        /// <inheritdoc />
        public IReadOnlyDictionary<string, DatabaseObject> GetEntityNamesAndDbObjects()
        {
            return EntityToDatabaseObject;
        }

        /// <inheritdoc />
        public string GetEntityName(string graphQLType)
        {
            if (Entities.ContainsKey(graphQLType))
            {
                return graphQLType;
            }

            foreach ((string entityName, Entity entity) in Entities)
            {
                if (entity.GraphQL.Singular == graphQLType)
                {
                    return entityName;
                }
            }

            throw new DataApiBuilderException(
                "GraphQL type doesn't match any entity name or singular type in the runtime config.",
                HttpStatusCode.BadRequest,
                DataApiBuilderException.SubStatusCodes.BadRequest);
        }

        /// <inheritdoc />
        public async Task InitializeAsync()
        {
            await InitializeAsync(CancellationToken.None);
        }

        /// <inheritdoc />
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();

            if (_isValidateOnly)
            {
                // Currently Validate mode only support single datasource,
                // so using the below validation we can check connection once instead of checking for each entity.
                // To enable to check for multiple data-sources just remove this validation and each entity will have its own connection check.
                try
                {
                    await ValidateDatabaseConnection(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    HandleOrRecordException(e is DataApiBuilderException dabe ? dabe : new DataApiBuilderException(
                        message: DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE + $" {e.Message}",
                        statusCode: HttpStatusCode.ServiceUnavailable,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization,
                        innerException: e));
                    return;
                }
            }

            if (GetDatabaseType() == DatabaseType.MSSQL)
            {
                await GenerateAutoentitiesIntoEntities(Autoentities, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Running these entity validations only in development mode to ensure
            // fast startup of engine in production mode.
            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();
            _runtimeConfigValidator.ValidateEntityAndAutoentityConfigurations(runtimeConfig);

            GenerateDatabaseObjectForEntities();
            await PopulateObjectDefinitionForEntities(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            GenerateExposedToBackingColumnMapsForEntities();
            ValidateReferencesToUnreadableColumns();

            // When IsLateConfigured is true we are in a hosted scenario and do not reveal primary key information.
            if (!_runtimeConfigProvider.IsLateConfigured)
            {
                LogPrimaryKeys();
            }

            GenerateRestPathToEntityMap();
            InitODataParser();

            if (_isValidateOnly)
            {
                RemoveGeneratedAutoentities();
            }

            timer.Stop();
            _logger.LogTrace($"Done inferring Sql database schema in {timer.ElapsedMilliseconds}ms.");
        }

        /// <inheritdoc />
        public void InitializeAsync(
            Dictionary<string, DatabaseObject> entityToDatabaseObject,
            Dictionary<string, string> graphQLStoredProcedureExposedNameToEntityNameMap)
        {
            EntityToDatabaseObject = entityToDatabaseObject ?? EntityToDatabaseObject;
            GraphQLStoredProcedureExposedNameToEntityNameMap = graphQLStoredProcedureExposedNameToEntityNameMap ?? GraphQLStoredProcedureExposedNameToEntityNameMap;
            GenerateExposedToBackingColumnMapsForEntities();
        }

        /// <inheritdoc/>
        public bool TryGetExposedFieldToBackingFieldMap(string entityName, [NotNullWhen(true)] out IReadOnlyDictionary<string, string>? mappings)
        {
            Dictionary<string, string>? entityToColumnMappings;
            mappings = null;
            if (EntityExposedNamesToBackingColumnNames.TryGetValue(entityName, out entityToColumnMappings))
            {
                mappings = entityToColumnMappings;
                return true;
            }

            return false;
        }

        /// <inheritdoc/>
        public bool TryGetBackingFieldToExposedFieldMap(string entityName, [NotNullWhen(true)] out IReadOnlyDictionary<string, string>? mappings)
        {
            Dictionary<string, string>? columntoEntityMappings;
            mappings = null;
            if (EntityBackingColumnsToExposedNames.TryGetValue(entityName, out columntoEntityMappings))
            {
                mappings = columntoEntityMappings;
                return true;
            }

            return false;
        }

        /// <inheritdoc/>
        public bool TryGetArrayElementSyntaxKind(string entityName, string fieldName, out SyntaxKind fieldKind)
        {
            if (TryGetBackingColumn(entityName, fieldName, out string? columnName))
            {
                SourceDefinition sourceDefinition = GetSourceDefinition(entityName);
                ColumnDefinition column = sourceDefinition.Columns[columnName];

                // If the column is an array type, we need to get the syntax kind from the element system type.
                if (column.IsArrayType && TypeHelper.TryGetSyntaxKindFromSystemType(column.ElementSystemType!, out fieldKind))
                {
                    return true;
                }
            }

            fieldKind = default;
            return false;
        }

        /// <summary>
        /// Log Primary key information. Function only called when not
        /// in a hosted scenario. Log relevant information about Primary keys
        /// including backing and exposed names, type, isNullable, and isAutoGenerated.
        /// </summary>
        private void LogPrimaryKeys()
        {
            ColumnDefinition column;
            foreach ((string entityName, Entity _) in Entities)
            {
                try
                {
                    SourceDefinition sourceDefinition = GetSourceDefinition(entityName);
                    _logger.LogDebug("Logging primary key information for entity: {entityName}.", entityName);
                    foreach (string pK in sourceDefinition.PrimaryKey)
                    {
                        column = sourceDefinition.Columns[pK];
                        if (TryGetExposedColumnName(entityName, pK, out string? exposedPKeyName))
                        {
                            _logger.LogDebug(
                                message: "Primary key column name: {pK}\n" +
                                "      Primary key mapped name: {exposedPKeyName}\n" +
                                "      Type: {column.SystemType.Name}\n" +
                                "      IsNullable: {column.IsNullable}\n" +
                                "      IsAutoGenerated: {column.IsAutoGenerated}",
                                pK,
                                exposedPKeyName,
                                column.SystemType.Name,
                                column.IsNullable,
                                column.IsAutoGenerated);
                        }
                    }
                }
                catch (Exception ex)
                {
                    HandleOrRecordException(new DataApiBuilderException(
                        message: $"Failed to log primary key information for entity: {entityName} due to: {ex.Message}",
                        innerException: ex,
                        statusCode: HttpStatusCode.InternalServerError,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization));
                }
            }
        }

        /// <summary>
        /// Verify that the stored procedure exists in the database schema, then populate its database object parameters accordingly
        /// </summary>
        /// <remarks>
        /// The cancellation-token signature intentionally replaces the former tokenless protected
        /// virtual slot. This method owns cancellable database schema I/O, and custom metadata
        /// provider subclassing is not a documented provider plug-in contract. Direct subclasses
        /// must update their override and propagate <paramref name="cancellationToken"/>. Retaining
        /// tokenless dispatch here would allow schema I/O to escape coordinated shutdown cancellation.
        /// </remarks>
        protected virtual async Task FillSchemaForStoredProcedureAsync(
            Entity procedureEntity,
            string entityName,
            string schemaName,
            string storedProcedureSourceName,
            StoredProcedureDefinition storedProcedureDefinition,
            CancellationToken cancellationToken)
        {
            using ConnectionT conn = CreateConnection();
            conn.ConnectionString = ConnectionString;
            DataTable procedureMetadata;
            string[] procedureRestrictions = new string[NUMBER_OF_RESTRICTIONS];

            try
            {
                await QueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(
                    conn,
                    _dataSourceName,
                    cancellationToken);
                await conn.OpenAsync(cancellationToken);

                // To restrict the parameters for the current stored procedure, specify its name
                procedureRestrictions[0] = conn.Database;
                procedureRestrictions[1] = schemaName;
                procedureRestrictions[2] = storedProcedureSourceName;

                procedureMetadata = await conn.GetSchemaAsync(
                    collectionName: "Procedures",
                    restrictionValues: procedureRestrictions,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string message = $"Cannot obtain Schema for entity {entityName} " +
                            $"with underlying database object source: {schemaName}.{storedProcedureSourceName} " +
                            $"due to: {ex.Message}";

                throw new DataApiBuilderException(
                    message: message,
                    innerException: ex,
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            // Stored procedure does not exist in DB schema
            if (procedureMetadata.Rows.Count == 0)
            {
                throw new DataApiBuilderException(
                    message: $"No stored procedure definition found for the given database object {storedProcedureSourceName}",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            // Each row in the procedureParams DataTable corresponds to a single parameter
            DataTable parameterMetadata = await conn.GetSchemaAsync(
                collectionName: "ProcedureParameters",
                restrictionValues: procedureRestrictions,
                cancellationToken);

            // For each row/parameter, add an entry to StoredProcedureDefinition.Parameters dictionary
            foreach (DataRow row in parameterMetadata.Rows)
            {
                // row["DATA_TYPE"] has value type string so a direct cast to System.Type is not supported.
                // See https://learn.microsoft.com/en-us/dotnet/framework/data/adonet/sql-server-data-type-mappings
                string sqlType = (string)row["DATA_TYPE"];
                Type systemType = SqlToCLRType(sqlType);
                ParameterDefinition paramDefinition = new()
                {
                    SystemType = systemType,
                    DbType = TypeHelper.GetDbTypeFromSystemType(systemType)
                };

                // Add to parameters dictionary without the leading @ sign
                storedProcedureDefinition.Parameters.TryAdd(((string)row["PARAMETER_NAME"])[1..], paramDefinition);
            }

            // Loop through parameters specified in config, throw error if not found in schema
            // else set runtime config defined default values.
            // Note: we defer type checking of parameters specified in config until request time
            List<ParameterMetadata>? configParameters = procedureEntity.Source.Parameters;
            if (configParameters is not null)
            {
                foreach (ParameterMetadata paramMeta in configParameters)
                {
                    string configParamKey = paramMeta.Name;
                    if (!storedProcedureDefinition.Parameters.TryGetValue(configParamKey, out ParameterDefinition? parameterDefinition))
                    {
                        HandleOrRecordException(new DataApiBuilderException(
                            message: $"Could not find parameter \"{configParamKey}\" specified in config for procedure \"{schemaName}.{storedProcedureSourceName}\"",
                            statusCode: HttpStatusCode.ServiceUnavailable,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization));
                    }
                    else
                    {
                        // Map all metadata from config
                        parameterDefinition.Description = paramMeta.Description;
                        parameterDefinition.Required = paramMeta.Required;
                        parameterDefinition.Default = paramMeta.Default;
                        parameterDefinition.HasConfigDefault = paramMeta.Default is not null;
                        parameterDefinition.ConfigDefaultValue = paramMeta.Default?.ToString();
                    }
                }
            }

            // Generating exposed stored-procedure query/mutation name and adding to the dictionary mapping it to its entity name.
            GraphQLStoredProcedureExposedNameToEntityNameMap.TryAdd(GenerateStoredProcedureGraphQLFieldName(entityName, procedureEntity), entityName);
        }

        /// <summary>
        /// Takes a string version of a sql data type and returns its .NET common language runtime (CLR) counterpart
        /// </summary>
        public abstract Type SqlToCLRType(string sqlType);

        /// <summary>
        /// Updates a table's SourceDefinition object's metadata with whether any enabled insert/update DML triggers exist for the table.
        /// This method is only called for tables in MsSql.
        /// </summary>
        /// <param name="entityName">Name of the entity.</param>
        /// <param name="schemaName">Name of the schema in which the table is present.</param>
        /// <param name="tableName">Name of the table.</param>
        /// <param name="sourceDefinition">Table definition to update.</param>
        public virtual Task PopulateTriggerMetadataForTable(
            string entityName,
            string schemaName,
            string tableName,
            SourceDefinition sourceDefinition)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Updates trigger metadata with cooperative cancellation. Derived implementations that
        /// only override the established member retain their existing behavior.
        /// </summary>
        public virtual Task PopulateTriggerMetadataForTable(
            string entityName,
            string schemaName,
            string tableName,
            SourceDefinition sourceDefinition,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return PopulateTriggerMetadataForTable(
                entityName,
                schemaName,
                tableName,
                sourceDefinition);
        }

        /// <summary>
        /// Generates the map used to find a given entity based
        /// on the path that will be used for that entity.
        /// </summary>
        private void GenerateRestPathToEntityMap()
        {
            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();
            string graphQLGlobalPath = runtimeConfig.GraphQLPath;

            foreach ((string entityName, Entity entity) in Entities)
            {
                try
                {
                    string path = GetEntityPath(entity, entityName).TrimStart('/');
                    ValidateEntityAndGraphQLPathUniqueness(path, graphQLGlobalPath);

                    if (!string.IsNullOrEmpty(path))
                    {
                        // add the entity path name to the entity name mapping to the runtime config for multi-db resolution.
                        runtimeConfig.TryAddEntityPathNameToEntityName(path, entityName);
                    }
                }
                catch (Exception e)
                {
                    HandleOrRecordException(e);
                }
            }
        }

        /// <summary>
        /// Validate that an Entity's REST path does not conflict with the developer configured
        /// or the internal default GraphQL path (/graphql).
        /// </summary>
        /// <param name="path">Entity's calculated REST path.</param>
        /// <param name="graphQLGlobalPath">Developer configured GraphQL Path</param>
        /// <exception cref="DataApiBuilderException"></exception>
        public void ValidateEntityAndGraphQLPathUniqueness(string path, string graphQLGlobalPath)
        {
            // Handle case when path does not have forward slash (/) prefix
            // by adding one if not present or ignoring an existing slash.
            // entityName -> /entityName
            // /entityName -> /entityName (no change)
            if (!string.IsNullOrWhiteSpace(path) && path[0] != '/')
            {
                path = '/' + path;
            }

            if (string.Equals(path, graphQLGlobalPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, GraphQLRuntimeOptions.DEFAULT_PATH, StringComparison.OrdinalIgnoreCase))
            {
                HandleOrRecordException(new DataApiBuilderException(
                    message: "Entity's REST path conflicts with GraphQL reserved paths.",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError));
            }
        }

        /// <summary>
        /// Deserialize and return the entity's path.
        /// </summary>
        /// <param name="entity">Entity object to get the path of.</param>
        /// <param name="entityName">name of the entity</param>
        /// <returns>route for the given Entity.</returns>
        private static string GetEntityPath(Entity entity, string entityName)
        {
            // if entity.Rest is null or it's enabled without a custom path, return the entity name
            if (entity.Rest is null || (entity.Rest.Enabled && string.IsNullOrEmpty(entity.Rest.Path)))
            {
                return entityName;
            }

            // for false return empty string so we know not to add in caller
            if (!entity.Rest.Enabled)
            {
                return string.Empty;
            }

            // otherwise return the custom path
            return entity.Rest.Path!;
        }

        /// <summary>
        /// Returns the default schema name. Throws exception here since
        /// each derived class should override this method.
        /// </summary>
        /// <exception cref="NotSupportedException"></exception>
        public virtual string GetDefaultSchemaName()
        {
            throw new NotSupportedException($"Cannot get default schema " +
                $"name for database type {_databaseType}");
        }

        /// <summary>
        /// Creates a Database object with the given schema and table names.
        /// </summary>
        protected virtual DatabaseTable GenerateDbTable(string schemaName, string tableName)
        {
            return new(schemaName, tableName);
        }

        /// <summary>
        /// Builds the dictionary of parameters and their values required for the
        /// foreign key query.
        /// </summary>
        /// <param name="schemaNames"></param>
        /// <param name="tableNames"></param>
        /// <returns>The dictionary populated with parameters.</returns>
        protected virtual Dictionary<string, DbConnectionParam>
            GetForeignKeyQueryParams(
                string[] schemaNames,
                string[] tableNames)
        {
            Dictionary<string, DbConnectionParam> parameters = new();
            string[] schemaNameParams =
                BaseSqlQueryBuilder.CreateParams(
                    kindOfParam: BaseSqlQueryBuilder.SCHEMA_NAME_PARAM,
                    schemaNames.Count());
            string[] tableNameParams =
                BaseSqlQueryBuilder.CreateParams(
                    kindOfParam: BaseSqlQueryBuilder.TABLE_NAME_PARAM,
                    tableNames.Count());

            for (int i = 0; i < schemaNames.Count(); ++i)
            {
                parameters.Add(schemaNameParams[i], new(schemaNames[i], DbType.String));
            }

            for (int i = 0; i < tableNames.Count(); ++i)
            {
                parameters.Add(tableNameParams[i], new(tableNames[i], DbType.String));
            }

            return parameters;
        }

        /// <summary>
        /// Create a DatabaseObject for all the exposed entities.
        /// </summary>
        private void GenerateDatabaseObjectForEntities()
        {
            Dictionary<string, DatabaseObject> sourceObjects = new();
            foreach ((string entityName, Entity entity) in Entities)
            {
                PopulateDatabaseObjectForEntity(entity, entityName, sourceObjects);
            }
        }

        /// <summary>
        /// Creates entities for each table that is found, based on the autoentity configuration.
        /// This method is only called for tables in MsSql.
        /// </summary>
        protected virtual Task GenerateAutoentitiesIntoEntities(
            IReadOnlyDictionary<string, Autoentity>? autoentities)
        {
            throw new NotSupportedException($"{GetType().Name} does not support autoentities yet.");
        }

        /// <summary>
        /// Creates autoentities with cooperative cancellation. Derived implementations that only
        /// override the established member retain their existing behavior.
        /// </summary>
        protected virtual Task GenerateAutoentitiesIntoEntities(
            IReadOnlyDictionary<string, Autoentity>? autoentities,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return GenerateAutoentitiesIntoEntities(autoentities);
        }

        /// <summary>
        /// Removes the entities that were generated from the autoentities property.
        /// This should only be done when we only want to validate the entities.
        /// </summary>
        private void RemoveGeneratedAutoentities()
        {
            _runtimeConfigProvider.RemoveGeneratedAutoentitiesFromConfig();
        }

        /// <summary>
        /// Removes whitespace from the generated entity name and capitalizes the character
        /// immediately following each removed whitespace (camelCase join).
        /// For example, "Order Items" becomes "OrderItems" and "dbo_Order Items" becomes "dbo_OrderItems".
        /// </summary>
        /// <param name="name">The entity name to process.</param>
        /// <returns>The entity name with whitespace removed and following characters capitalized.</returns>
        protected static string RemoveWhitespaceAddCamelCase(string name)
        {
            StringBuilder result = new(name.Length);
            bool capitalizeNext = false;

            foreach (char character in name)
            {
                if (char.IsWhiteSpace(character))
                {
                    capitalizeNext = true;
                    continue;
                }

                result.Append(capitalizeNext ? char.ToUpperInvariant(character) : character);
                capitalizeNext = false;
            }

            return result.ToString();
        }

        protected void PopulateDatabaseObjectForEntity(
            Entity entity,
            string entityName,
            Dictionary<string, DatabaseObject> sourceObjects)
        {
            try
            {
                EntitySourceType sourceType = GetEntitySourceType(entityName, entity);
                if (!EntityToDatabaseObject.ContainsKey(entityName))
                {
                    if (entity.Source.Object is null)
                    {
                        throw new DataApiBuilderException(
                            message: $"The entity {entityName} does not have a valid source object.",
                            statusCode: HttpStatusCode.InternalServerError,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError);
                    }

                    // Reuse the same Database object for multiple entities if they share the same source.
                    if (!sourceObjects.TryGetValue(entity.Source.Object, out DatabaseObject? sourceObject))
                    {
                        // parse source name into a tuple of (schemaName, databaseObjectName)
                        (string schemaName, string dbObjectName) = ParseSchemaAndDbTableName(entity.Source.Object)!;

                        // if specified as stored procedure in config,
                        // initialize DatabaseObject as DatabaseStoredProcedure,
                        // else with DatabaseTable (for tables) / DatabaseView (for views).

                        if (sourceType is EntitySourceType.StoredProcedure)
                        {
                            sourceObject = new DatabaseStoredProcedure(schemaName, dbObjectName)
                            {
                                SourceType = sourceType,
                                StoredProcedureDefinition = new()
                            };
                        }
                        else if (sourceType is EntitySourceType.Table)
                        {
                            sourceObject = new DatabaseTable()
                            {
                                SchemaName = schemaName,
                                Name = dbObjectName,
                                SourceType = sourceType,
                                TableDefinition = new()
                            };
                        }
                        else
                        {
                            sourceObject = new DatabaseView(schemaName, dbObjectName)
                            {
                                SchemaName = schemaName,
                                Name = dbObjectName,
                                SourceType = sourceType,
                                ViewDefinition = new()
                            };
                        }

                        sourceObjects.Add(entity.Source.Object, sourceObject);
                    }

                    EntityToDatabaseObject.Add(entityName, sourceObject);

                    if (entity.Relationships is not null && entity.Source.Type is EntitySourceType.Table)
                    {
                        ProcessRelationships(entityName, entity, (DatabaseTable)sourceObject, sourceObjects);
                    }
                }
            }
            catch (Exception e)
            {
                HandleOrRecordException(e);
            }
        }

        /// <summary>
        /// Get the EntitySourceType for the given entity or throw an exception if it is null.
        /// </summary>
        /// <param name="entityName">Name of the entity, used to provide info if an error is raised.</param>
        /// <param name="entity">Entity to get the source type from.</param>
        /// <returns>The non-nullable EntitySourceType.</returns>
        /// <exception cref="DataApiBuilderException">If the EntitySourceType is null raise an exception as it is required for a SQL entity.</exception>
        private static EntitySourceType GetEntitySourceType(string entityName, Entity entity)
        {
            return entity.Source.Type ??
                                throw new DataApiBuilderException(
                                    $"The entity {entityName} does not have a source type. A null source type is only valid if the database type is CosmosDB_NoSQL.",
                                    statusCode: HttpStatusCode.ServiceUnavailable,
                                    subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError);
        }

        /// <summary>
        /// Adds a foreign key definition for each of the nested entities
        /// specified in the relationships section of this entity
        /// to gather the referencing and referenced columns from the database at a later stage.
        /// Sets the referencing and referenced tables based on the kind of relationship.
        /// A linking object encountered is used as the referencing table
        /// for the foreign key definition.
        /// When no foreign key is defined in the database for the relationship,
        /// the relationship.source.fields and relationship.target.fields are mandatory.
        /// Initializing a FKDefinition indicates to find the foreign key
        /// between the referencing and referenced tables.
        /// </summary>
        /// <param name="entityName"></param>
        /// <param name="entity"></param>
        /// <param name="databaseTable"></param>
        /// <exception cref="InvalidOperationException"></exception>
        private void ProcessRelationships(
            string entityName,
            Entity entity,
            DatabaseTable databaseTable,
            Dictionary<string, DatabaseObject> sourceObjects)
        {
            SourceDefinition sourceDefinition = GetSourceDefinition(entityName);
            if (!sourceDefinition.SourceEntityRelationshipMap
                .TryGetValue(entityName, out RelationshipMetadata? relationshipData))
            {
                relationshipData = new();
                sourceDefinition.SourceEntityRelationshipMap.Add(entityName, relationshipData);
            }

            string targetSchemaName, targetDbTableName, linkingTableSchema, linkingTableName;
            foreach ((string relationshipName, EntityRelationship relationship) in entity.Relationships!)
            {
                string targetEntityName = relationship.TargetEntity;
                if (!Entities.TryGetValue(targetEntityName, out Entity? targetEntity))
                {
                    throw new InvalidOperationException($"Target Entity {targetEntityName} should be one of the exposed entities.");
                }

                if (targetEntity.Source.Object is null)
                {
                    throw new DataApiBuilderException(
                                message: $"Target entity {entityName} does not have a valid source object.",
                                statusCode: HttpStatusCode.InternalServerError,
                                subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError);
                }

                (targetSchemaName, targetDbTableName) = ParseSchemaAndDbTableName(targetEntity.Source.Object)!;
                DatabaseTable targetDbTable = new(targetSchemaName, targetDbTableName);
                // If a linking object is specified,
                // give that higher preference and add two foreign keys for this targetEntity.
                if (relationship.LinkingObject is not null)
                {
                    (linkingTableSchema, linkingTableName) = ParseSchemaAndDbTableName(relationship.LinkingObject)!;
                    DatabaseTable linkingDbTable = new(linkingTableSchema, linkingTableName);
                    AddForeignKeyForTargetEntity(
                        sourceEntityName: entityName,
                        relationshipName: relationshipName,
                        targetEntityName: targetEntityName,
                        referencingDbTable: linkingDbTable,
                        referencedDbTable: databaseTable,
                        referencingColumns: relationship.LinkingSourceFields,
                        referencedColumns: relationship.SourceFields,
                        referencingEntityRole: RelationshipRole.Linking,
                        referencedEntityRole: RelationshipRole.Source,
                        relationshipData: relationshipData);

                    AddForeignKeyForTargetEntity(
                        sourceEntityName: entityName,
                        relationshipName: relationshipName,
                        targetEntityName: targetEntityName,
                        referencingDbTable: linkingDbTable,
                        referencedDbTable: targetDbTable,
                        referencingColumns: relationship.LinkingTargetFields,
                        referencedColumns: relationship.TargetFields,
                        referencingEntityRole: RelationshipRole.Linking,
                        referencedEntityRole: RelationshipRole.Target,
                        relationshipData: relationshipData);

                    RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();

                    // Populating metadata for linking object is only required when multiple create operation is enabled and those database types that support multiple create operation.
                    if (runtimeConfig.IsMultipleCreateOperationEnabled())
                    {
                        // When a linking object is encountered for a database table, we will create a linking entity for the object.
                        // Subsequently, we will also populate the Database object for the linking entity. This is used to infer
                        // metadata about linking object needed to create GQL schema for multiple insertions.
                        if (entity.Source.Type is EntitySourceType.Table)
                        {
                            PopulateMetadataForLinkingObject(
                                entityName: entityName,
                                targetEntityName: targetEntityName,
                                linkingObject: relationship.LinkingObject,
                                sourceObjects: sourceObjects);
                        }
                    }
                }
                else if (relationship.Cardinality == Cardinality.One)
                {
                    // Example: books(Many) - publisher(One)
                    // where books.publisher_id is referencing publisher.id
                    // For Many-One OR One-One Relationships, DAB optimistically
                    // creates two ForeignKeyDefinitions to represent the relationship:
                    //
                    // #1
                    // Referencing Entity | Referenced Entity
                    // -------------------|-------------------
                    // Source Entity      | Target Entity
                    //
                    // #2
                    // Referencing Entity | Referenced Entity
                    // -------------------|-------------------
                    // Target Entity      | Source Entity
                    //
                    // One of the created ForeignKeyDefinitions correctly matches foreign key
                    // metadata in the database and DAB will later identify the correct
                    // ForeignKeyDefinition object when processing database schema metadata.
                    //
                    // When the runtime config doesn't specify how to relate these entities
                    // (via source/target fields), DAB expects to identity that one of
                    // the ForeignKeyDefinition objects will match foreign key metadata in the database.
                    // Create ForeignKeyDefinition #1
                    AddForeignKeyForTargetEntity(
                        sourceEntityName: entityName,
                        relationshipName: relationshipName,
                        targetEntityName,
                        referencingDbTable: databaseTable,
                        referencedDbTable: targetDbTable,
                        referencingColumns: relationship.SourceFields,
                        referencedColumns: relationship.TargetFields,
                        referencingEntityRole: RelationshipRole.Source,
                        referencedEntityRole: RelationshipRole.Target,
                        relationshipData);

                    // Create ForeignKeyDefinition #2
                    // when target and source entities differ (NOT self-referencing)
                    // because one ForeignKeyDefintion is sufficient to represent a self-joining relationship.
                    if (targetEntityName != entityName)
                    {
                        AddForeignKeyForTargetEntity(
                            sourceEntityName: entityName,
                            relationshipName: relationshipName,
                            targetEntityName,
                            referencingDbTable: targetDbTable,
                            referencedDbTable: databaseTable,
                            referencingColumns: relationship.TargetFields,
                            referencedColumns: relationship.SourceFields,
                            referencingEntityRole: RelationshipRole.Target,
                            referencedEntityRole: RelationshipRole.Source,
                            relationshipData);
                    }
                }
                else if (relationship.Cardinality is Cardinality.Many)
                {
                    // Example: publisher(One)-books(Many)
                    // where publisher.id is referenced by books.publisher_id
                    // For Many-Many relationships, DAB creates one
                    // ForeignKeyDefinition to represent the relationship:
                    //
                    // #1
                    // Referencing Entity | Referenced Entity
                    // -------------------|-------------------
                    // Target Entity      | Source Entity
                    AddForeignKeyForTargetEntity(
                        sourceEntityName: entityName,
                        relationshipName: relationshipName,
                        targetEntityName,
                        referencingDbTable: targetDbTable,
                        referencedDbTable: databaseTable,
                        referencingColumns: relationship.TargetFields,
                        referencedColumns: relationship.SourceFields,
                        referencingEntityRole: RelationshipRole.Target,
                        referencedEntityRole: RelationshipRole.Source,
                        relationshipData);
                }
            }
        }

        /// <summary>
        /// Helper method to create a linking entity and a database object for the given linking object (which relates the source and target with an M:N relationship).
        /// The created linking entity and its corresponding database object definition is later used during GraphQL schema generation
        /// to enable multiple mutations.
        /// </summary>
        /// <param name="entityName">Source entity name.</param>
        /// <param name="targetEntityName">Target entity name.</param>
        /// <param name="linkingObject">Linking object</param>
        /// <param name="sourceObjects">Dictionary storing a collection of database objects which have been created.</param>
        protected virtual void PopulateMetadataForLinkingObject(
            string entityName,
            string targetEntityName,
            string linkingObject,
            Dictionary<string, DatabaseObject> sourceObjects)
        {
            return;
        }

        /// <summary>
        /// Helper method that logs the REST paths for all entities and shows if the REST calls are enabled/disabled for any entity.
        /// </summary>
        /// <param name="runtimeConfig"></param>
        /// <param name="entities"></param>
        protected void LogRestPathsForEntities(RuntimeConfig runtimeConfig, IReadOnlyDictionary<string, Entity> entities)
        {
            if (!_isValidateOnly)
            {
                foreach ((string entityName, Entity entityMetatdata) in entities)
                {
                    if (runtimeConfig.IsRestEnabled)
                    {
                        string restPath = entityMetatdata.Rest?.Path ?? entityName;
                        _logger.LogInformation("[{entity}] REST path: {globalRestPath}/{entityRestPath}", entityName, runtimeConfig.RestPath, restPath);
                    }
                    else
                    {
                        _logger.LogInformation(message: "REST calls are disabled for the entity: {entity}", entityName);
                    }
                }
            }
        }

        /// <summary>
        /// Adds a new foreign key definition for the target entity in the relationship metadata.
        /// The last argument "relationshipData" is modified (hydrated with the new foreign key definition)
        /// as a side effect of executing this function.
        /// </summary>
        private static void AddForeignKeyForTargetEntity(
            string sourceEntityName,
            string relationshipName,
            string targetEntityName,
            DatabaseTable referencingDbTable,
            DatabaseTable referencedDbTable,
            string[]? referencingColumns,
            string[]? referencedColumns,
            RelationshipRole referencingEntityRole,
            RelationshipRole referencedEntityRole,
            RelationshipMetadata relationshipData)
        {
            ForeignKeyDefinition foreignKeyDefinition = new()
            {
                SourceEntityName = sourceEntityName,
                RelationshipName = relationshipName,
                ReferencingEntityRole = referencingEntityRole,
                ReferencedEntityRole = referencedEntityRole,
                Pair = new()
                {
                    RelationshipName = relationshipName,
                    ReferencingDbTable = referencingDbTable,
                    ReferencedDbTable = referencedDbTable
                }
            };

            if (referencingColumns is not null)
            {
                foreignKeyDefinition.ReferencingColumns.AddRange(referencingColumns);
            }

            if (referencedColumns is not null)
            {
                foreignKeyDefinition.ReferencedColumns.AddRange(referencedColumns);
            }

            if (relationshipData
                .TargetEntityToFkDefinitionMap.TryGetValue(targetEntityName, out List<ForeignKeyDefinition>? foreignKeys))
            {
                foreignKeys.Add(foreignKeyDefinition);
            }
            else
            {
                relationshipData.TargetEntityToFkDefinitionMap
                    .Add(targetEntityName,
                        new List<ForeignKeyDefinition>() { foreignKeyDefinition });
            }
        }

        /// <summary>
        /// Helper function will parse the schema and database object name
        /// from the provided source string and sort out if a default schema
        /// should be used.
        /// </summary>
        /// <param name="source">source string to parse</param>
        /// <returns>The appropriate schema and db object name as a tuple of strings.</returns>
        /// <exception cref="DataApiBuilderException"></exception>
        public (string, string) ParseSchemaAndDbTableName(string source)
        {
            (string? schemaName, string dbTableName) = EntitySourceNamesParser.ParseSchemaAndTable(source)!;

            // if schemaName is empty we check if the DB type is postgresql
            // and if the schema name was included in the connection string
            // as a value associated with the keyword 'SearchPath'.
            // if the DB type is not postgresql or if the connection string
            // does not include the schema name, we use the default schema name.
            // if schemaName is not empty we must check if Database Type is MySql
            // and in this case we throw an exception since there should be no
            // schema name in this case.
            if (string.IsNullOrEmpty(schemaName))
            {
                // if DatabaseType is not postgresql will short circuit and use default
                if (_databaseType is not DatabaseType.PostgreSQL ||
                    !PostgreSqlMetadataProvider.TryGetSchemaFromConnectionString(
                        connectionString: ConnectionString,
                        out schemaName))
                {
                    schemaName = GetDefaultSchemaName();
                }
            }
            else if (_databaseType is DatabaseType.MySQL)
            {
                throw new DataApiBuilderException(message: $"Invalid database object name: \"{schemaName}.{dbTableName}\"",
                                               statusCode: HttpStatusCode.ServiceUnavailable,
                                               subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            return (schemaName, dbTableName);
        }

        /// <inheritdoc />
        public List<string> GetSchemaGraphQLFieldNamesForEntityName(string entityName)
            => throw new NotImplementedException();

        /// <inheritdoc />
        public string? GetSchemaGraphQLFieldTypeFromFieldName(string graphQLType, string fieldName)
            => throw new NotImplementedException();

        /// <inheritdoc />
        public FieldDefinitionNode? GetSchemaGraphQLFieldFromFieldName(string graphQLType, string fieldName)
            => throw new NotImplementedException();

        public IReadOnlyDictionary<string, Entity> GetLinkingEntities()
        {
            return _linkingEntities;
        }

        /// <summary>
        /// Enrich the entities in the runtime config with the
        /// object definition information needed by the runtime to serve requests.
        /// Populates table definition for entities specified as tables or views
        /// Populates procedure definition for entities specified as stored procedures
        /// </summary>
        private async Task PopulateObjectDefinitionForEntities(
            CancellationToken cancellationToken)
        {
            foreach ((string entityName, Entity entity) in Entities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PopulateObjectDefinitionForEntity(
                    entityName,
                    entity,
                    cancellationToken);
            }

            foreach ((string entityName, Entity entity) in _linkingEntities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PopulateObjectDefinitionForEntity(
                    entityName,
                    entity,
                    cancellationToken);
            }

            try
            {
                await PopulateForeignKeyDefinitionAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                HandleOrRecordException(e);
            }
        }

        private async Task PopulateObjectDefinitionForEntity(
            string entityName,
            Entity entity,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EntitySourceType entitySourceType = GetEntitySourceType(entityName, entity);
                if (entitySourceType is EntitySourceType.StoredProcedure)
                {
                    await FillSchemaForStoredProcedureAsync(
                        entity,
                        entityName,
                        GetSchemaName(entityName),
                        GetDatabaseObjectName(entityName),
                        GetStoredProcedureDefinition(entityName),
                        cancellationToken);

                    if (GetDatabaseType() == DatabaseType.MSSQL || GetDatabaseType() == DatabaseType.DWSQL)
                    {
                        await PopulateResultSetDefinitionsForStoredProcedureAsync(
                            GetSchemaName(entityName),
                            GetDatabaseObjectName(entityName),
                            GetStoredProcedureDefinition(entityName),
                            cancellationToken);
                    }
                }
                else if (entitySourceType is EntitySourceType.Table)
                {
                    List<string> pkFields = new();

                    // Resolve PKs from fields first
                    if (entity.Fields is not null && entity.Fields.Any())
                    {
                        pkFields = entity.Fields
                            .Where(f => f.PrimaryKey)
                            .Select(f => f.Name)
                            .ToList();
                    }

                    // Fallback to key-fields from config
                    if (pkFields.Count == 0 && entity.Source.KeyFields is not null)
                    {
                        pkFields = entity.Source.KeyFields.ToList();
                    }

                    // If still empty, fallback to DB schema PKs
                    if (pkFields.Count == 0)
                    {
                        DataTable dataTable = await GetTableWithSchemaFromDataSetAsync(
                            entityName,
                            GetSchemaName(entityName),
                            GetDatabaseObjectName(entityName),
                            cancellationToken);

                        pkFields = dataTable.PrimaryKey.Select(pk => pk.ColumnName).ToList();
                    }

                    // Final safeguard
                    pkFields ??= new List<string>();

                    await PopulateSourceDefinitionAsync(
                        entityName,
                        GetSchemaName(entityName),
                        GetDatabaseObjectName(entityName),
                        GetSourceDefinition(entityName),
                        pkFields,
                        cancellationToken);
                }
                else
                {
                    List<string> pkFields = new();

                    // Resolve PKs from fields first
                    if (entity.Fields is not null && entity.Fields.Any())
                    {
                        pkFields = entity.Fields
                            .Where(f => f.PrimaryKey)
                            .Select(f => f.Name)
                            .ToList();
                    }

                    // Fallback to key-fields from config
                    if (pkFields.Count == 0 && entity.Source.KeyFields is not null)
                    {
                        pkFields = entity.Source.KeyFields.ToList();
                    }

                    // If still empty, fallback to DB schema PKs
                    if (pkFields.Count == 0)
                    {
                        DataTable dataTable = await GetTableWithSchemaFromDataSetAsync(
                            entityName,
                            GetSchemaName(entityName),
                            GetDatabaseObjectName(entityName),
                            cancellationToken);

                        pkFields = dataTable.PrimaryKey.Select(pk => pk.ColumnName).ToList();
                    }

                    ViewDefinition viewDefinition = (ViewDefinition)GetSourceDefinition(entityName);
                    await PopulateSourceDefinitionAsync(
                        entityName,
                        GetSchemaName(entityName),
                        GetDatabaseObjectName(entityName),
                        viewDefinition,
                        pkFields,
                        cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                HandleOrRecordException(e);
            }
        }

        /// <summary>
        /// Builds the query used to discover a stored procedure's result set.
        /// </summary>
        protected virtual string BuildStoredProcedureResultDetailsQuery(string schemaName, string storedProcedureName)
        {
            return SqlQueryBuilder.BuildStoredProcedureResultDetailsQuery($"{schemaName}.{storedProcedureName}");
        }

        /// <summary>
        /// Queries DB to get the result fields name and type to
        /// populate the result set definition for entities specified as stored procedures
        /// </summary>
        private async Task PopulateResultSetDefinitionsForStoredProcedureAsync(
            string schemaName,
            string storedProcedureName,
            SourceDefinition sourceDefinition,
            CancellationToken cancellationToken)
        {
            StoredProcedureDefinition storedProcedureDefinition = (StoredProcedureDefinition)sourceDefinition;
            string dbStoredProcedureName = $"{schemaName}.{storedProcedureName}";
            // Generate query to get result set details
            // of the stored procedure.
            string queryForResultSetDetails = BuildStoredProcedureResultDetailsQuery(schemaName, storedProcedureName);

            // Execute the query to get columns' details.
            JsonArray? resultArray = await QueryExecutor.ExecuteQueryAsync(
                sqltext: queryForResultSetDetails,
                parameters: null!,
                dataReaderHandler: QueryExecutor.GetJsonArrayAsync,
                dataSourceName: _dataSourceName,
                cancellationToken: cancellationToken);

            using JsonDocument sqlResult = JsonDocument.Parse(resultArray!.ToJsonString());

            // Iterate through each row returned by the query which corresponds to
            // one row in the result set.
            foreach (JsonElement element in sqlResult.RootElement.EnumerateArray())
            {
                string resultFieldName = element.GetProperty(BaseSqlQueryBuilder.STOREDPROC_COLUMN_NAME).ToString();
                Type resultFieldType = SqlToCLRType(element.GetProperty(BaseSqlQueryBuilder.STOREDPROC_COLUMN_SYSTEMTYPENAME).ToString());
                bool isResultFieldNullable = element.GetProperty(BaseSqlQueryBuilder.STOREDPROC_COLUMN_ISNULLABLE).GetBoolean();

                // Validate that the stored procedure returns columns with proper names
                // This commonly occurs when using aggregate functions or expressions without aliases
                if (string.IsNullOrWhiteSpace(resultFieldName))
                {
                    throw new DataApiBuilderException(
                        message: $"The stored procedure '{dbStoredProcedureName}' returns a column without a name. " +
                                "This typically happens when using aggregate functions (like MAX, MIN, COUNT) or expressions " +
                                "without providing an alias. Please add column aliases to your SELECT statement. " +
                                "For example: 'SELECT MAX(id) AS MaxId' instead of 'SELECT MAX(id)'.",
                        statusCode: HttpStatusCode.ServiceUnavailable,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                }

                // Store the dictionary containing result set field with its type as Columns
                storedProcedureDefinition.Columns.TryAdd(resultFieldName, new(resultFieldType) { IsNullable = isResultFieldNullable });
            }
        }

        /// <summary>
        /// Generate the mappings of exposed names to
        /// backing columns, and of backing columns to
        /// exposed names. Used to generate EDM Model using
        /// the exposed names, and to translate between
        /// exposed name and backing column (or the reverse)
        /// when needed while processing the request.
        /// For now, only do this for tables/views as Stored Procedures do not have a SourceDefinition
        /// In the future, mappings for SPs could be used for parameter renaming.
        /// We also handle logging the primary key information here since this is when we first have
        /// the exposed names suitable for logging.
        /// As part of building the database query, when generating the output columns,
        /// EntityBackingColumnsToExposedNames is looked at.
        /// But, when linking entity details are not populated, the flow will fail
        /// when generating the output columns.
        /// Hence, mappings of exposed names to backing columns
        /// and of backing columns to exposed names
        /// are generated for linking entities as well.
        /// </summary>
        private void GenerateExposedToBackingColumnMapsForEntities()
        {
            foreach ((string entityName, Entity _) in Entities)
            {
                GenerateExposedToBackingColumnMapUtil(entityName);
            }

            foreach ((string entityName, Entity _) in _linkingEntities)
            {
                GenerateExposedToBackingColumnMapUtil(entityName);
            }
        }

        /// <summary>
        /// Helper method to generate the mappings of exposed names to
        /// backing columns, and of backing columns to exposed names.
        /// </summary>
        /// <param name="entityName">Name of the entity</param>
        private void GenerateExposedToBackingColumnMapUtil(string entityName)
        {
            try
            {
                // Build case-insensitive maps per entity.
                Dictionary<string, string> backToExposed = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> exposedToBack = new(StringComparer.OrdinalIgnoreCase);

                // Pull definitions.
                Entities.TryGetValue(entityName, out Entity? entity);
                SourceDefinition sourceDefinition = GetSourceDefinition(entityName);

                // 1) Prefer new-style fields (backing = f.Name, exposed = f.Alias ?? f.Name)
                if (entity?.Fields is not null)
                {
                    foreach (FieldMetadata f in entity.Fields)
                    {
                        string backing = f.Name;
                        string exposed = string.IsNullOrWhiteSpace(f.Alias) ? backing : f.Alias!;
                        EnsureUnambiguousFieldMapping(entityName, backing, exposed, backToExposed, exposedToBack);
                        backToExposed[backing] = exposed;
                        exposedToBack[exposed] = backing;
                    }
                }

                // 2) Overlay legacy mappings (backing -> alias) only where we don't already have an alias from fields.
                if (entity?.Mappings is not null)
                {
                    foreach (KeyValuePair<string, string> kvp in entity.Mappings)
                    {
                        string backing = kvp.Key;
                        string exposed = kvp.Value;

                        // Entries that fields precedence leaves unused cannot change the maps.
                        if (!backToExposed.ContainsKey(backing) || !exposedToBack.ContainsKey(exposed))
                        {
                            EnsureUnambiguousFieldMapping(entityName, backing, exposed, backToExposed, exposedToBack);
                        }

                        // If fields already provided an alias for this backing column, keep fields precedence.
                        if (!backToExposed.ContainsKey(backing))
                        {
                            backToExposed[backing] = exposed;
                        }

                        // Always ensure reverse map is coherent (fields still take precedence if the same exposed already exists).
                        if (!exposedToBack.ContainsKey(exposed))
                        {
                            exposedToBack[exposed] = backing;
                        }
                    }
                }

                // 3) Ensure all physical columns are mapped (identity default).
                foreach (string backing in sourceDefinition.Columns.Keys)
                {
                    if (!backToExposed.ContainsKey(backing))
                    {
                        if (exposedToBack.TryGetValue(backing, out string? otherBacking))
                        {
                            throw CreateAmbiguousExposedNameException(entityName, backing, otherBacking, backing);
                        }

                        backToExposed[backing] = backing;
                    }

                    string exposed = backToExposed[backing];
                    if (!exposedToBack.ContainsKey(exposed))
                    {
                        exposedToBack[exposed] = backing;
                    }
                }

                // 4) Store maps for runtime
                EntityBackingColumnsToExposedNames[entityName] = backToExposed;
                EntityExposedNamesToBackingColumnNames[entityName] = exposedToBack;
            }
            catch (Exception e)
            {
                HandleOrRecordException(e);

                // Only reached in validate-only mode: publish identity maps so that later validation
                // steps can run and report the recorded error instead of failing on missing maps.
                PublishIdentityFieldMaps(entityName);
            }
        }

        private void PublishIdentityFieldMaps(string entityName)
        {
            try
            {
                Dictionary<string, string> identityMap = new(StringComparer.OrdinalIgnoreCase);
                foreach (string column in GetSourceDefinition(entityName).Columns.Keys)
                {
                    identityMap[column] = column;
                }

                EntityBackingColumnsToExposedNames[entityName] = identityMap;
                EntityExposedNamesToBackingColumnNames[entityName] = new Dictionary<string, string>(identityMap, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                // The entity's source definition is unavailable; the original error is already recorded.
            }
        }

        /// <summary>
        /// Ensures that adding the given backing column and exposed name to the case-insensitive
        /// field maps does not make either name resolve to a different column.
        /// </summary>
        private static void EnsureUnambiguousFieldMapping(
            string entityName,
            string backing,
            string exposed,
            Dictionary<string, string> backToExposed,
            Dictionary<string, string> exposedToBack)
        {
            if (backToExposed.TryGetValue(backing, out string? existingExposed)
                && exposedToBack.TryGetValue(existingExposed, out string? existingBacking)
                && !string.Equals(existingBacking, backing, StringComparison.Ordinal))
            {
                throw new DataApiBuilderException(
                    message: $"Entity '{entityName}' has field names '{existingBacking}' and '{backing}' that differ only by letter casing. " +
                        "Field names must be unique regardless of casing.",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError);
            }

            if (exposedToBack.TryGetValue(exposed, out string? mappedBacking)
                && !string.Equals(mappedBacking, backing, StringComparison.Ordinal))
            {
                throw CreateAmbiguousExposedNameException(entityName, exposed, mappedBacking, backing);
            }
        }

        private static DataApiBuilderException CreateAmbiguousExposedNameException(
            string entityName,
            string exposed,
            string firstBacking,
            string secondBacking)
        {
            return new DataApiBuilderException(
                message: $"Entity '{entityName}' exposes the name '{exposed}' for more than one column ('{firstBacking}' and '{secondBacking}'). " +
                    "Exposed field names and aliases must be unique regardless of casing.",
                statusCode: HttpStatusCode.ServiceUnavailable,
                subStatusCode: DataApiBuilderException.SubStatusCodes.ConfigValidationError);
        }

        /// <summary>
        /// Initialize OData parser by building OData model.
        /// The parser will be used for parsing filter clause and order by clause.
        /// </summary>
        private void InitODataParser()
        {
            _oDataParser.BuildModel(this);
        }

        /// <summary>
        /// Fills the table definition with information of all columns and
        /// primary keys.
        /// </summary>
        /// <param name="schemaName">Name of the schema.</param>
        /// <param name="tableName">Name of the table.</param>
        /// <param name="sourceDefinition">Table definition to fill.</param>
        /// <param name="entityName">EntityName included to pass on for error messaging.</param>
        private async Task PopulateSourceDefinitionAsync(
            string entityName,
            string schemaName,
            string tableName,
            SourceDefinition sourceDefinition,
            List<string> pkFields,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sourceDefinition.PrimaryKey = [.. pkFields];

            if (sourceDefinition.PrimaryKey.Count == 0)
            {
                UnreadableColumns? unreadableColumns = GetUnreadableColumns(schemaName, tableName);
                if (unreadableColumns is not null && unreadableColumns.KeyColumns.Count > 0)
                {
                    throw new DataApiBuilderException(
                        message: $"Entity '{entityName}' ({schemaName}.{tableName}) has no usable primary key: key column(s) "
                            + $"{FormatColumns(unreadableColumns.TypeNameByColumn.Where(column => unreadableColumns.KeyColumns.Contains(column.Key)))} "
                            + "have a data type that is not supported. Configure source.key-fields with supported columns that identify a row.",
                        statusCode: HttpStatusCode.ServiceUnavailable,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                }

                throw new DataApiBuilderException(
                       message: $"Primary key not configured on the given database object {tableName}",
                       statusCode: HttpStatusCode.ServiceUnavailable,
                       subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            Entities.TryGetValue(entityName, out Entity? entity);
            if (GetDatabaseType() is DatabaseType.MSSQL && entity is not null && entity.Source.Type is EntitySourceType.Table)
            {
                await PopulateTriggerMetadataForTable(
                    entityName,
                    schemaName,
                    tableName,
                    sourceDefinition,
                    cancellationToken);
            }

            DataTable dataTable = await GetTableWithSchemaFromDataSetAsync(
                entityName,
                schemaName,
                tableName,
                cancellationToken);

            if (_unreadableColumnsBySchemaTable.TryGetValue(dataTable, out UnreadableColumns? skippedColumns))
            {
                ThrowIfReferencesUnreadableColumn(entityName, skippedColumns, sourceDefinition.PrimaryKey, "the primary key");
            }

            using DataTableReader reader = new(dataTable);
            DataTable schemaTable = reader.GetSchemaTable();
            RuntimeConfig runtimeConfig = _runtimeConfigProvider.GetConfig();
            foreach (DataRow columnInfoFromAdapter in schemaTable.Rows)
            {
                string columnName = columnInfoFromAdapter["ColumnName"].ToString()!;

                if (runtimeConfig.IsGraphQLEnabled
                    && entity is not null
                    && IsGraphQLReservedName(entity, columnName, graphQLEnabledGlobally: runtimeConfig.IsGraphQLEnabled))
                {
                    throw new DataApiBuilderException(
                       message: $"The column '{columnName}' from '{entityName}' violates GraphQL name restrictions.",
                       statusCode: HttpStatusCode.ServiceUnavailable,
                       subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                }

                Type systemType = (Type)columnInfoFromAdapter["DataType"];

                // Detect array types: concrete array types (e.g., int[]) have IsArray=true,
                // while Npgsql reports abstract System.Array for PostgreSQL array columns.
                // byte[] is excluded since it maps to the bytea/ByteArray scalar type.
                bool isArrayType = (systemType.IsArray && systemType != typeof(byte[])) || systemType == typeof(Array);

                ColumnDefinition column = new()
                {
                    IsNullable = (bool)columnInfoFromAdapter["AllowDBNull"],
                    IsAutoGenerated = (bool)columnInfoFromAdapter["IsAutoIncrement"],
                    SystemType = systemType,
                    IsArrayType = isArrayType,
                    ElementSystemType = isArrayType && systemType.IsArray ? systemType.GetElementType() : null,
                    // An auto-increment column is also considered as a read-only column. For other types of read-only columns,
                    // the flag is populated later via PopulateColumnDefinitionsWithReadOnlyFlag() method.
                    // Array columns are also treated as read-only until write support for array types is implemented.
                    IsReadOnly = (bool)columnInfoFromAdapter["IsAutoIncrement"] || isArrayType
                };

                // Tests may try to add the same column simultaneously
                // hence we use TryAdd here.
                // If the addition fails, it is assumed the column definition
                // has already been added and need not error out.
                sourceDefinition.Columns.TryAdd(columnName, column);
            }

            DataTable columnsInTable = await GetColumnsAsync(
                schemaName,
                tableName,
                cancellationToken);

            PopulateColumnDefinitionWithHasDefaultAndDbType(
                sourceDefinition,
                columnsInTable);

            if (entity is not null && entity.Source.Type is EntitySourceType.Table)
            {
                // For MySql, database name is equivalent to schema name.
                string schemaOrDatabaseName = GetDatabaseType() is DatabaseType.MySQL ? GetDatabaseName() : schemaName;
                await PopulateColumnDefinitionsWithReadOnlyFlag(
                    tableName,
                    schemaOrDatabaseName,
                    sourceDefinition,
                    cancellationToken);
            }
        }

        /// <summary>
        /// Helper method to populate the column definitions of each column in a table with the info about
        /// whether the column can be updated or not.
        /// </summary>
        /// <param name="tableName">Name of the table.</param>
        /// <param name="schemaOrDatabaseName">Name of the schema (for MsSql/PgSql)/database (for MySql) of the table.</param>
        /// <param name="sourceDefinition">Table definition.</param>
        private async Task PopulateColumnDefinitionsWithReadOnlyFlag(
            string tableName,
            string schemaOrDatabaseName,
            SourceDefinition sourceDefinition,
            CancellationToken cancellationToken)
        {
            string schemaOrDatabaseParamName = $"{BaseQueryStructure.PARAM_NAME_PREFIX}param0";
            string quotedTableName = SqlQueryBuilder.QuoteTableNameAsDBConnectionParam(tableName);
            string tableParamName = $"{BaseQueryStructure.PARAM_NAME_PREFIX}param1";
            string queryToGetReadOnlyColumns = SqlQueryBuilder.BuildQueryToGetReadOnlyColumns(schemaOrDatabaseParamName, tableParamName);
            Dictionary<string, DbConnectionParam> parameters = new()
            {
                { schemaOrDatabaseParamName, new(schemaOrDatabaseName, DbType.String) },
                { tableParamName, new(quotedTableName, DbType.String) }
            };

            List<string>? readOnlyFields = await QueryExecutor.ExecuteQueryAsync(
                sqltext: queryToGetReadOnlyColumns,
                parameters: parameters,
                dataReaderHandler: SummarizeReadOnlyFieldsMetadata,
                dataSourceName: _dataSourceName,
                cancellationToken: cancellationToken);

            if (readOnlyFields is not null && readOnlyFields.Count > 0)
            {
                foreach (string readOnlyField in readOnlyFields)
                {
                    if (sourceDefinition.Columns.TryGetValue(readOnlyField, out ColumnDefinition? columnDefinition))
                    {
                        // Mark the column as read-only.
                        columnDefinition.IsReadOnly = true;
                    }
                }
            }
        }

        /// <summary>
        /// Determine whether the provided field of a GraphQL enabled entity meets GraphQL reserved name requirements.
        /// Criteria:
        /// - Is GraphQL enabled globally
        /// - Is GraphQL implicitly enabled e.g. entity.GraphQL is null, or explicitly enabled e.g. entity.GraphQL is true).
        /// - If field has a mapped value (alias), then use the mapped value to evaluate name violation.
        /// - If field does not have an alias/mapped value, then use the provided field name to
        /// check for naming violations.
        /// </summary>
        /// <param name="entity">Entity to check </param>
        /// <param name="databaseColumnName">Name to evaluate against GraphQL naming requirements</param>
        /// <param name="graphQLEnabledGlobally">Whether GraphQL is enabled globally in the runtime configuration.</param>
        /// <exception cref="DataApiBuilderException"/>
        /// <returns>True if no name rules are broken. Otherwise, false</returns>
        public static bool IsGraphQLReservedName(Entity entity, string databaseColumnName, bool graphQLEnabledGlobally)
        {
            if (graphQLEnabledGlobally)
            {
                if (entity.GraphQL is null || (entity.GraphQL.Enabled))
                {
                    if (entity.Mappings is not null
                       && entity.Mappings.TryGetValue(databaseColumnName, out string? fieldAlias)
                       && !string.IsNullOrWhiteSpace(fieldAlias))
                    {
                        databaseColumnName = fieldAlias;
                    }

                    if (entity.Fields is not null)
                    {
                        FieldMetadata? fieldMeta = entity.Fields.FirstOrDefault(f => f.Name == databaseColumnName);
                        if (fieldMeta != null && !string.IsNullOrWhiteSpace(fieldMeta.Alias))
                        {
                            databaseColumnName = fieldMeta.Alias;
                        }
                    }

                    return IsIntrospectionField(databaseColumnName);
                }
            }

            return false;
        }

        /// <summary>
        /// Gets the DataTable from the EntitiesDataSet if already present.
        /// If not present, fills it first and returns the same.
        /// </summary>
        private async Task<DataTable> GetTableWithSchemaFromDataSetAsync(
            string entityName,
            string schemaName,
            string tableName,
            CancellationToken cancellationToken)
        {
            // Because we have an instance of SqlMetadataProvider for each individual database
            // (note: this means each actual database not each database type), we do not
            // need to worry about collisions beyond that schema, hence no database name is needed.
            string tableNameWithSchemaPrefix = GetTableNameWithSchemaPrefix(
                schemaName: schemaName,
                tableName: tableName);

            DataTable? dataTable = EntitiesDataSet.Tables[tableNameWithSchemaPrefix];
            if (dataTable is null)
            {
                try
                {
                    dataTable = await FillSchemaForTableAsync(
                        entityName,
                        schemaName,
                        tableName,
                        cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not DataApiBuilderException)
                {
                    string message;
                    // Check exception content to ensure proper error message for connection string.
                    // If MySql has a non-empty, invalid connection string, it will have the
                    // MYSQL_INVALID_CONNECTION_STRING_MESSAGE in its message when the connection
                    // string is totally invalid and lacks even the basic format of a valid connection
                    // string (ie: ConnectionString="&#@&^@*&^#$"), or will have a targetsite in
                    // the exception with a name of MYSQL_INVALID_CONNECTION_STRING_OPTIONS in the
                    // case where the connection string follows the correct general form, but does
                    // not have keys with valid names (ie: ConnectionString="foo=bar;baz=qux")
                    if (ex.Message.Contains(MySqlMetadataProvider.MYSQL_INVALID_CONNECTION_STRING_MESSAGE) ||
                       (ex.TargetSite is not null &&
                        string.Equals(ex.TargetSite.Name, MySqlMetadataProvider.MYSQL_INVALID_CONNECTION_STRING_OPTIONS)))
                    {
                        message = DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE +
                            $"Underlying Exception message: {ex.Message}";
                    }
                    else
                    {
                        message = $"Cannot obtain Schema for entity {entityName} " +
                            $"with underlying database object source: {schemaName}.{tableName} " +
                            $"due to: {ex.Message}";
                    }

                    throw new DataApiBuilderException(
                        message,
                        statusCode: HttpStatusCode.ServiceUnavailable,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization,
                        innerException: ex);
                }
            }

            return dataTable!;
        }

        /// <summary>
        /// Creates an unopened connection for metadata discovery and connection validation.
        /// </summary>
        /// <returns>A new database connection.</returns>
        protected virtual ConnectionT CreateConnection() => new();

        /// <summary>
        /// This method attempts to open a database connection using the provided connection string.
        /// If the connection fails to open, it catches the exception and throws a DataApiBuilderException.
        /// It is specifically used to validate the connection string provided in the runtime configuration
        /// for single datasource.
        /// </summary>
        private async Task ValidateDatabaseConnection(
            CancellationToken cancellationToken)
        {
            using ConnectionT conn = CreateConnection();
            conn.ConnectionString = ConnectionString;
            await QueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(
                conn,
                _dataSourceName,
                cancellationToken);
            try
            {
                await conn.OpenAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string message = DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE +
                    $" Database connection failed due to: {ex.Message}";
                throw new DataApiBuilderException(
                    message,
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization,
                    innerException: ex);
            }
        }

        /// <summary>
        /// Using a data adapter, obtains the schema of the given table name
        /// and adds the corresponding DataTable to the entities data set.
        /// </summary>
        private async Task<DataTable> FillSchemaForTableAsync(
            string entityName,
            string schemaName,
            string tableName,
            CancellationToken cancellationToken)
        {
            using ConnectionT conn = CreateConnection();
            // If connection string is set to empty string
            // we throw here to avoid having to sort out
            // complicated db specific exception messages.
            // This is caught and returned as DataApiBuilderException.
            // The runtime config has a public setter so we check
            // here for empty connection string to ensure that
            // it was not set to an invalid state after initialization.
            if (string.IsNullOrWhiteSpace(ConnectionString))
            {
                throw new DataApiBuilderException(
                    DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE +
                    " Connection string is null, empty, or whitespace.",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            try
            {
                // for non-MySql DB types, this will throw an exception
                // for malformed connection strings
                conn.ConnectionString = ConnectionString;
                await QueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(
                    conn,
                    _dataSourceName,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string message = DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE +
                    $" Underlying Exception message: {ex.Message}";
                throw new DataApiBuilderException(
                    message,
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization,
                    innerException: ex);
            }

            await conn.OpenAsync(cancellationToken);

            using DataAdapterT adapterForTable = new();
            using CommandT selectCommand = new()
            {
                Connection = conn
            };

            string tableNameWithSchemaPrefix = GetTableNameWithSchemaPrefix(schemaName, tableName);
            selectCommand.CommandText
                = $"SELECT * FROM {tableNameWithSchemaPrefix}";
            adapterForTable.SelectCommand = selectCommand;

            cancellationToken.ThrowIfCancellationRequested();
            using CancellationTokenRegistration cancellationRegistration =
                cancellationToken.Register(
                    static commandState =>
                    {
                        try
                        {
                            ((DbCommand)commandState!).Cancel();
                        }
                        catch (Exception)
                        {
                            // Cancellation is best effort. The provider operation reports its
                            // own completion or failure to the thread executing FillSchema.
                        }
                    },
                    selectCommand);

            DataTable[] dataTable;
            try
            {
                dataTable = adapterForTable.FillSchema(
                    EntitiesDataSet,
                    SchemaType.Source,
                    tableNameWithSchemaPrefix);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "Schema discovery was canceled during shutdown.",
                    ex,
                    cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The data adapter rejects the whole object when the provider reports no CLR type for a column.
                DataTable? schemaWithoutUnreadableColumns = await FillSchemaWithoutUnreadableColumnsAsync(
                    entityName,
                    schemaName,
                    tableName,
                    selectCommand,
                    cancellationToken);

                if (schemaWithoutUnreadableColumns is null)
                {
                    throw;
                }

                return schemaWithoutUnreadableColumns;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return dataTable[0];
        }

        /// <summary>
        /// Builds the schema the data adapter would have built, minus the columns the provider reports no CLR
        /// type for, such as SQL Server's geometry, geography and hierarchyid. Returns null when there are none,
        /// so the caller rethrows the adapter's error.
        /// </summary>
        private async Task<DataTable?> FillSchemaWithoutUnreadableColumnsAsync(
            string entityName,
            string schemaName,
            string tableName,
            DbCommand selectCommand,
            CancellationToken cancellationToken)
        {
            DataTable? readerSchema;
            try
            {
                using DbDataReader reader = await selectCommand.ExecuteReaderAsync(
                    CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo,
                    cancellationToken);
                readerSchema = await reader.GetSchemaTableAsync(cancellationToken);
            }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "Schema discovery was canceled during shutdown.",
                    ex,
                    cancellationToken);
            }

            DataRow[] columns = readerSchema?.Rows.Cast<DataRow>()
                .OrderBy(column => Convert.ToInt32(column[SchemaTableColumn.ColumnOrdinal], System.Globalization.CultureInfo.InvariantCulture))
                .ToArray() ?? [];

            if (!columns.Any(column => column[SchemaTableColumn.DataType] is not Type))
            {
                return null;
            }

            DataTable schemaTable = new(GetTableNameWithSchemaPrefix(schemaName, tableName));
            Dictionary<string, string> unreadableColumns = new(StringComparer.OrdinalIgnoreCase);

            foreach (DataRow column in columns.Where(column => !IsSchemaFlagSet(column, SchemaTableOptionalColumn.IsHidden)))
            {
                string columnName = (string)column[SchemaTableColumn.ColumnName];
                if (column[SchemaTableColumn.DataType] is Type dataType)
                {
                    schemaTable.Columns.Add(CreateColumnAsDataAdapterWould(column, columnName, dataType));
                }
                else
                {
                    unreadableColumns[columnName] = GetDatabaseTypeName(column);
                }
            }

            if (schemaTable.Columns.Count == 0)
            {
                throw new DataApiBuilderException(
                    message: $"Entity '{entityName}' ({schemaName}.{tableName}) cannot be exposed: every column has a data type "
                        + $"that is not supported: {FormatColumns(unreadableColumns)}.",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            List<DataRow> keyRows = GetKeyAsDataAdapterWould(columns);
            List<string> unreadableKeyColumns = keyRows
                .Where(column => column[SchemaTableColumn.DataType] is not Type)
                .Select(column => (string)column[SchemaTableColumn.ColumnName])
                .ToList();

            if (keyRows.Count > 0 && unreadableKeyColumns.Count == 0)
            {
                DataColumn[] keyColumns = keyRows
                    .Select(column => schemaTable.Columns[(string)column[SchemaTableColumn.ColumnName]]!)
                    .ToArray();

                // Like the data adapter, only a key without nullable columns becomes the primary key.
                if (keyColumns.All(keyColumn => !keyColumn.AllowDBNull))
                {
                    schemaTable.PrimaryKey = keyColumns;
                }
            }

            EntitiesDataSet.Tables.Add(schemaTable);
            _unreadableColumnsBySchemaTable[schemaTable] = new UnreadableColumns(unreadableColumns, unreadableKeyColumns);

            if (unreadableColumns.Count > 0)
            {
                // Hosted deployments don't log schema details; see LogPrimaryKeys.
                if (_runtimeConfigProvider.IsLateConfigured)
                {
                    _logger.LogWarning(
                        "Skipped {columnCount} column(s) whose data type is not supported. They are not exposed through REST, GraphQL or MCP.",
                        unreadableColumns.Count);
                }
                else
                {
                    _logger.LogWarning(
                        "Skipped column(s) of {databaseObject} whose data type is not supported: {columns}. They are not exposed through REST, GraphQL or MCP.",
                        $"{schemaName}.{tableName}",
                        FormatColumns(unreadableColumns));
                }
            }

            return schemaTable;
        }

        /// <summary>
        /// Returns the key columns the data adapter would infer: the visible key columns, unless a hidden key
        /// column of the same object shows that the key is not fully selected.
        /// </summary>
        private static List<DataRow> GetKeyAsDataAdapterWould(IEnumerable<DataRow> columns)
        {
            List<DataRow> keyColumns = new();
            string? keyBaseTable = null;
            bool keySpansBaseTables = false;

            foreach (DataRow column in columns)
            {
                if (!IsSchemaFlagSet(column, SchemaTableColumn.IsKey))
                {
                    continue;
                }

                string? baseTable = column[SchemaTableColumn.BaseTableName] as string;

                if (IsSchemaFlagSet(column, SchemaTableOptionalColumn.IsHidden))
                {
                    if (keySpansBaseTables || baseTable == keyBaseTable)
                    {
                        return new List<DataRow>();
                    }

                    continue;
                }

                if (baseTable != keyBaseTable)
                {
                    if (keyBaseTable is null)
                    {
                        keyBaseTable = baseTable;
                    }
                    else
                    {
                        keySpansBaseTables = true;
                    }
                }

                keyColumns.Add(column);
            }

            return keyColumns;
        }

        /// <summary>
        /// Creates a column with the nullability and auto-increment flags the data adapter derives from a schema row.
        /// </summary>
        private static DataColumn CreateColumnAsDataAdapterWould(DataRow column, string columnName, Type dataType)
        {
            bool isKey = IsSchemaFlagSet(column, SchemaTableColumn.IsKey);
            bool isAutoIncrement = IsSchemaFlagSet(column, SchemaTableOptionalColumn.IsAutoIncrement) && IsAutoIncrementType(dataType);
            bool isUniqueNonKey = IsSchemaFlagSet(column, SchemaTableColumn.IsUnique) && !isKey && !dataType.IsArray;
            bool isReadOnly = IsSchemaFlagSet(column, SchemaTableOptionalColumn.IsReadOnly);
            bool allowsNull = !column.Table.Columns.Contains(SchemaTableColumn.AllowDBNull)
                || column[SchemaTableColumn.AllowDBNull] is not bool allowDbNull
                || allowDbNull;

            return new DataColumn(columnName, dataType)
            {
                AutoIncrement = isAutoIncrement,
                AllowDBNull = allowsNull || !(isAutoIncrement || !isReadOnly || isKey || isUniqueNonKey)
            };
        }

        // Mirrors the internal DataColumn.IsAutoIncrementType; the data adapter marks only these types auto-increment.
        private static bool IsAutoIncrementType(Type dataType) =>
            dataType == typeof(int) || dataType == typeof(long) || dataType == typeof(short) || dataType == typeof(decimal)
            || dataType == typeof(System.Numerics.BigInteger) || dataType == typeof(System.Data.SqlTypes.SqlInt32)
            || dataType == typeof(System.Data.SqlTypes.SqlInt64) || dataType == typeof(System.Data.SqlTypes.SqlInt16)
            || dataType == typeof(System.Data.SqlTypes.SqlDecimal);

        private static bool IsSchemaFlagSet(DataRow column, string flag) =>
            column.Table.Columns.Contains(flag) && column[flag] is bool isSet && isSet;

        // SQL Server qualifies a CLR type's name with its database and schema, e.g. "master.sys.geometry".
        private static string GetDatabaseTypeName(DataRow column)
        {
            string? typeName = column.Table.Columns.Contains("DataTypeName") ? column["DataTypeName"] as string : null;
            return string.IsNullOrWhiteSpace(typeName) ? "unknown" : typeName[(typeName.LastIndexOf('.') + 1)..];
        }

        private static string FormatColumns(IEnumerable<KeyValuePair<string, string>> typeNameByColumn) =>
            string.Join(", ", typeNameByColumn.Select(column => $"{column.Key} ({column.Value})"));

        private UnreadableColumns? GetUnreadableColumns(string schemaName, string tableName)
        {
            DataTable? schemaTable = EntitiesDataSet.Tables[GetTableNameWithSchemaPrefix(schemaName, tableName)];
            return schemaTable is not null && _unreadableColumnsBySchemaTable.TryGetValue(schemaTable, out UnreadableColumns? columns)
                ? columns
                : null;
        }

        private UnreadableColumns? GetUnreadableColumnsForEntity(string entityName) =>
            EntityToDatabaseObject.TryGetValue(entityName, out DatabaseObject? databaseObject)
                && databaseObject is not DatabaseStoredProcedure
                ? GetUnreadableColumns(databaseObject.SchemaName, databaseObject.Name)
                : null;

        /// <summary>
        /// Fails initialization when configuration names a column that schema discovery skipped, instead of
        /// letting every request that uses the reference fail.
        /// </summary>
        private void ValidateReferencesToUnreadableColumns()
        {
            if (_unreadableColumnsBySchemaTable.Count == 0)
            {
                return;
            }

            foreach ((string entityName, Entity entity) in Entities)
            {
                try
                {
                    ValidateReferencesToUnreadableColumns(entityName, entity);
                }
                catch (Exception e)
                {
                    HandleOrRecordException(e);
                }
            }
        }

        private void ValidateReferencesToUnreadableColumns(string entityName, Entity entity)
        {
            UnreadableColumns? unreadableColumns = GetUnreadableColumnsForEntity(entityName);

            if (unreadableColumns is not null)
            {
                ThrowIfReferencesUnreadableColumn(entityName, unreadableColumns, entity.Mappings?.Keys, "mappings");
                ThrowIfReferencesUnreadableColumn(entityName, unreadableColumns, entity.Fields?.Select(field => field.Name), "fields");

                foreach (EntityPermission permission in entity.Permissions)
                {
                    foreach (EntityAction action in permission.Actions)
                    {
                        ThrowIfReferencesUnreadableColumn(
                            entityName,
                            unreadableColumns,
                            action.Fields?.Include,
                            $"fields.include of role '{permission.Role}'");

                        // Policies name exposed fields, like the OData model they are parsed against.
                        IEnumerable<string> policyColumns = AuthorizationResolver
                            .GetFieldReferencesInDatabasePolicy(action.Policy?.Database)
                            .Select(field => TryGetBackingColumn(entityName, field, out string? backingColumn) ? backingColumn : field);
                        ThrowIfReferencesUnreadableColumn(
                            entityName,
                            unreadableColumns,
                            policyColumns,
                            $"the database policy of role '{permission.Role}'");
                    }
                }
            }

            if (entity.Relationships is null)
            {
                return;
            }

            // Relationship fields name backing columns, so they are compared as configured.
            foreach ((string relationshipName, EntityRelationship relationship) in entity.Relationships)
            {
                ThrowIfReferencesUnreadableColumn(
                    entityName,
                    unreadableColumns,
                    relationship.SourceFields,
                    $"source.fields of relationship '{relationshipName}'");
                ThrowIfReferencesUnreadableColumn(
                    entityName,
                    GetUnreadableColumnsForEntity(relationship.TargetEntity),
                    relationship.TargetFields,
                    $"target.fields of relationship '{relationshipName}'");

                if (!string.IsNullOrWhiteSpace(relationship.LinkingObject))
                {
                    (string linkingSchemaName, string linkingTableName) = ParseSchemaAndDbTableName(relationship.LinkingObject);
                    UnreadableColumns? linkingColumns = GetUnreadableColumns(linkingSchemaName, linkingTableName);
                    ThrowIfReferencesUnreadableColumn(
                        entityName,
                        linkingColumns,
                        relationship.LinkingSourceFields,
                        $"linking.source.fields of relationship '{relationshipName}'");
                    ThrowIfReferencesUnreadableColumn(
                        entityName,
                        linkingColumns,
                        relationship.LinkingTargetFields,
                        $"linking.target.fields of relationship '{relationshipName}'");
                }
            }
        }

        private static void ThrowIfReferencesUnreadableColumn(
            string entityName,
            UnreadableColumns? unreadableColumns,
            IEnumerable<string>? columnNames,
            string configurationSection)
        {
            if (unreadableColumns is null || columnNames is null)
            {
                return;
            }

            foreach (string columnName in columnNames)
            {
                if (unreadableColumns.TypeNameByColumn.TryGetValue(columnName, out string? typeName))
                {
                    throw new DataApiBuilderException(
                        message: $"Entity '{entityName}': {configurationSection} references column '{columnName}', whose data type "
                            + $"'{typeName}' is not supported. Remove the reference or use a supported column.",
                        statusCode: HttpStatusCode.ServiceUnavailable,
                        subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                }
            }
        }

        /// <summary>
        /// Columns a schema read left out because the data provider reports no CLR type for them.
        /// </summary>
        /// <param name="TypeNameByColumn">Each skipped column with its database type name.</param>
        /// <param name="KeyColumns">Skipped columns that belong to the key the data adapter would have inferred.</param>
        private sealed record UnreadableColumns(
            IReadOnlyDictionary<string, string> TypeNameByColumn,
            IReadOnlyList<string> KeyColumns);

        /// <summary>
        /// Gets the correctly formatted table name with schema as prefix, if one exists.
        /// A schema prefix is simply the correctly formatted and prefixed schema name that
        /// is provided, separated from the table name by a ".". The formatting for both the
        /// schema and table name is based on database type and may or may not include
        /// [] quotes depending how the particular database type handles said format.
        /// </summary>
        /// <param name="schemaName">Name of schema the table belongs within.</param>
        /// <param name="tableName">Name of the table.</param>
        /// <returns>Properly formatted table name with schema prefix if it exists.</returns>
        internal string GetTableNameWithSchemaPrefix(string schemaName, string tableName)
        {
            IQueryBuilder queryBuilder = GetQueryBuilder();
            StringBuilder tablePrefix = new();

            if (!string.IsNullOrEmpty(schemaName))
            {
                // Determine schemaName for prefix.
                schemaName = queryBuilder.QuoteIdentifier(schemaName);
                // Database name is empty we just need the schema name.
                tablePrefix.Append(schemaName);
            }

            string queryPrefix = string.IsNullOrEmpty(tablePrefix.ToString()) ? string.Empty : $"{tablePrefix}.";
            return $"{queryPrefix}{SqlQueryBuilder.QuoteIdentifier(tableName)}";
        }

        /// <summary>
        /// Gets the metadata information of each column of
        /// the given schema.table
        /// </summary>
        /// <returns>A data table where each row corresponds to a
        /// column of the table.</returns>
        /// <remarks>
        /// The cancellation-token signature intentionally replaces the former tokenless protected
        /// virtual slot. This method owns cancellable database schema I/O, and custom metadata
        /// provider subclassing is not a documented provider plug-in contract. Direct subclasses
        /// must update their override and propagate <paramref name="cancellationToken"/>. Retaining
        /// tokenless dispatch here would allow schema I/O to escape coordinated shutdown cancellation.
        /// </remarks>
        protected virtual async Task<DataTable> GetColumnsAsync(
            string schemaName,
            string tableName,
            CancellationToken cancellationToken)
        {
            using ConnectionT conn = CreateConnection();
            conn.ConnectionString = ConnectionString;
            await QueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(
                conn,
                _dataSourceName,
                cancellationToken);
            await conn.OpenAsync(cancellationToken);
            // We can specify the Catalog, Schema, Table Name, Column Name to get
            // the specified column(s).
            // Hence, we should create a 4 members array.
            string[] columnRestrictions = new string[NUMBER_OF_RESTRICTIONS];

            // To restrict the columns for the current table, specify the table's name
            // in column restrictions.
            columnRestrictions[0] = conn.Database;
            columnRestrictions[1] = schemaName;
            columnRestrictions[2] = tableName;

            // Each row in the columnsInTable DataTable corresponds to
            // a single column of the table.
            DataTable columnsInTable = await conn.GetSchemaAsync(
                "Columns",
                columnRestrictions,
                cancellationToken);

            return columnsInTable;
        }

        /// <summary>
        /// Helper method to populate the column definition with HasDefault and DbType properties.
        /// </summary>
        protected virtual void PopulateColumnDefinitionWithHasDefaultAndDbType(
            SourceDefinition sourceDefinition,
            DataTable allColumnsInTable)
        {
            foreach (DataRow columnInfo in allColumnsInTable.Rows)
            {
                string columnName = (string)columnInfo["COLUMN_NAME"];
                bool hasDefault =
                    Type.GetTypeCode(columnInfo["COLUMN_DEFAULT"].GetType()) != TypeCode.DBNull;
                if (sourceDefinition.Columns.TryGetValue(columnName, out ColumnDefinition? columnDefinition))
                {
                    columnDefinition.HasDefault = hasDefault;

                    if (hasDefault)
                    {
                        columnDefinition.DefaultValue = columnInfo["COLUMN_DEFAULT"];
                    }

                    columnDefinition.DbType = TypeHelper.GetDbTypeFromSystemType(columnDefinition.SystemType);
                }
            }
        }

        /// <summary>
        /// Fills the table definition with information of the foreign keys
        /// for all the tables.
        /// </summary>
        private async Task PopulateForeignKeyDefinitionAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // For each database object, that has a relationship metadata,
            // build the array storing all the schemaNames(for now the defaultSchemaName)
            // and the array for all tableNames
            List<string> schemaNames = new();
            List<string> tableNames = new();
            IEnumerable<SourceDefinition> dbEntitiesToBePopulatedWithFK =
                FindAllEntitiesWhoseForeignKeyIsToBeRetrieved(schemaNames, tableNames);

            // No need to do any further work if there are no FK to be retrieved
            if (!dbEntitiesToBePopulatedWithFK.Any())
            {
                return;
            }

            // Build the query required to get the foreign key information.
            BaseSqlQueryBuilder queryBuilder = (BaseSqlQueryBuilder)GetQueryBuilder();
            string foreignKeyMetadataQuery = queryBuilder.BuildForeignKeyInfoQuery(numberOfParameters: tableNames.Count);

            // Build the parameters dictionary for the foreign key info query
            // consisting of all schema names and table names.
            Dictionary<string, DbConnectionParam> foreignKeyMetadataQueryParameters =
                GetForeignKeyQueryParams(
                    schemaNames.ToArray(),
                    tableNames.ToArray());

            // Saves the <RelationShipPair, ForeignKeyDefinition> objects returned from query execution.
            // RelationShipPair: referencing, referenced tables
            // ForeignKeyDefinition: referecing, referenced columns
            PairToFkDefinition = await QueryExecutor.ExecuteQueryAsync(
                sqltext: foreignKeyMetadataQuery,
                parameters: foreignKeyMetadataQueryParameters,
                dataReaderHandler: SummarizeFkMetadata,
                dataSourceName: _dataSourceName,
                httpContext: null,
                args: null,
                cancellationToken: cancellationToken);

            if (PairToFkDefinition is not null)
            {
                FillInferredFkInfo(dbEntitiesToBePopulatedWithFK);
            }

            ValidateAllFkHaveBeenInferred(dbEntitiesToBePopulatedWithFK);
        }

        /// <summary>
        /// Identifies SourceDefinitions of table-backed entities that define relationships in the runtime config.
        /// Helper method to find all the entities whose foreign key information is to be retrieved.
        /// </summary>
        /// <param name="schemaNames">List of names of the schemas to which entities belong.</param>
        /// <param name="tableNames">List of names of the entities(tables)</param>
        /// <returns>A collection of distinct entity names</returns>
        private IEnumerable<SourceDefinition> FindAllEntitiesWhoseForeignKeyIsToBeRetrieved(
            List<string> schemaNames,
            List<string> tableNames)
        {
            Dictionary<string, SourceDefinition> sourceNameToSourceDefinition = new();
            foreach ((string entityName, DatabaseObject dbObject) in EntityToDatabaseObject)
            {
                // Ensure we're only doing this on tables, not stored procedures which have no table definition,
                // not views whose underlying base table's foreign key constraints are taken care of
                // by database itself.
                if (dbObject.SourceType is EntitySourceType.Table)
                {
                    // We only keep track of unique tables identified.
                    if (!sourceNameToSourceDefinition.ContainsKey(dbObject.Name))
                    {
                        SourceDefinition sourceDefinition = GetSourceDefinition(entityName);
                        foreach ((_, RelationshipMetadata relationshipData)
                            in sourceDefinition.SourceEntityRelationshipMap)
                        {
                            IEnumerable<List<ForeignKeyDefinition>> foreignKeysForAllTargetEntities
                                = relationshipData.TargetEntityToFkDefinitionMap.Values;
                            foreach (List<ForeignKeyDefinition> fkDefinitionsForTargetEntity
                                in foreignKeysForAllTargetEntities)
                            {
                                foreach (ForeignKeyDefinition fk in fkDefinitionsForTargetEntity)
                                {
                                    schemaNames.Add(fk.Pair.ReferencingDbTable.SchemaName);
                                    tableNames.Add(fk.Pair.ReferencingDbTable.Name);
                                    sourceNameToSourceDefinition.TryAdd(dbObject.Name, sourceDefinition);
                                }
                            }
                        }
                    }
                }
            }

            return sourceNameToSourceDefinition.Values;
        }

        /// <summary>
        /// Method to validate that the foreign key information is populated
        /// for all the expected entities
        /// </summary>
        /// <param name="dbEntitiesToBePopulatedWithFK">List of database entities
        /// whose definition has to be populated with foreign key information.</param>
        /// <exception cref="NotSupportedException"></exception>
        private void ValidateAllFkHaveBeenInferred(
            IEnumerable<SourceDefinition> dbEntitiesToBePopulatedWithFK)
        {
            foreach (SourceDefinition sourceDefinition in dbEntitiesToBePopulatedWithFK)
            {
                foreach ((string sourceEntityName, RelationshipMetadata relationshipData)
                        in sourceDefinition.SourceEntityRelationshipMap)
                {
                    IEnumerable<List<ForeignKeyDefinition>> foreignKeys = relationshipData.TargetEntityToFkDefinitionMap.Values;
                    // If none of the inferred foreign keys have the referencing columns,
                    // it means metadata is still missing. DAB startup must fail and terminate.
                    bool isAtLeastOneEntityMissingReferencingColumns = foreignKeys.Any(fkList => fkList.Any(fk => fk.ReferencingColumns.Count == 0));
                    if (isAtLeastOneEntityMissingReferencingColumns)
                    {
                        HandleOrRecordException(new NotSupportedException($"Some of relationship information is missing and could not be inferred for {sourceEntityName}."));
                    }
                }
            }
        }

        /// <summary>
        /// Each row in the results of the given data reader represents one column from one foreign key
        /// between an ordered pair of referencing and referenced database objects.
        /// This data reader handler summarizes this foreign key metadata so that
        /// for each referencing and referenced table pair, there is exactly one foreign key definition
        /// containing the list of all referencing columns and referenced columns.
        /// </summary>
        /// <param name="reader">The DbDataReader.</param>
        /// <param name="args">Arguments to this function.</param>
        /// <returns>A dictionary mapping ordered relationship pairs to
        /// foreign key definition between them.</returns>
        private async Task<Dictionary<RelationShipPair, ForeignKeyDefinition>?>
            SummarizeFkMetadata(DbDataReader reader, List<string>? args = null)
        {
            // Extract all the rows in the current Result Set of DbDataReader.
            DbResultSet foreignKeysInfoWithProperties =
                await QueryExecutor.ExtractResultSetFromDbDataReaderAsync(reader);

            Dictionary<RelationShipPair, ForeignKeyDefinition> pairToFkDefinition = new();

            foreach (DbResultSetRow foreignKeyInfoWithProperties in foreignKeysInfoWithProperties.Rows)
            {
                Dictionary<string, object?> foreignKeyInfo = foreignKeyInfoWithProperties.Columns;
                string referencingSchemaName =
                    (string)foreignKeyInfo[$"Referencing{nameof(DatabaseObject.SchemaName)}"]!;
                string referencingTableName = (string)foreignKeyInfo[$"Referencing{nameof(SourceDefinition)}"]!;
                string referencedSchemaName =
                    (string)foreignKeyInfo[$"Referenced{nameof(DatabaseObject.SchemaName)}"]!;
                string referencedTableName = (string)foreignKeyInfo[$"Referenced{nameof(SourceDefinition)}"]!;

                DatabaseTable referencingDbObject = GenerateDbTable(referencingSchemaName, referencingTableName);
                DatabaseTable referencedDbObject = GenerateDbTable(referencedSchemaName, referencedTableName);
                RelationShipPair pair = new(referencingDbObject, referencedDbObject);
                if (!pairToFkDefinition.TryGetValue(pair, out ForeignKeyDefinition? foreignKeyDefinition))
                {
                    foreignKeyDefinition = new()
                    {
                        Pair = pair
                    };
                    pairToFkDefinition.Add(pair, foreignKeyDefinition);
                }

                // Add the referenced and referencing columns to the foreign key definition.
                foreignKeyDefinition.ReferencedColumns.Add(
                    (string)foreignKeyInfo[nameof(ForeignKeyDefinition.ReferencedColumns)]!);
                foreignKeyDefinition.ReferencingColumns.Add(
                    (string)foreignKeyInfo[nameof(ForeignKeyDefinition.ReferencingColumns)]!);
            }

            return pairToFkDefinition;
        }

        /// <summary>
        /// Helper method to get all the read-only fields name in a table by processing the DbDataReader instance
        /// which contains the name of all the fields - one field per DbResult row.
        /// </summary>
        /// <param name="reader">The DbDataReader.</param>
        /// <param name="args">Arguments to this function. This parameter is unused in this method.
        /// This is added so that the method conforms with the Func delegate's signature.</param>
        /// <returns>List of read-only fields present in the table.</returns>
        private async Task<List<string>>
            SummarizeReadOnlyFieldsMetadata(DbDataReader reader, List<string>? args = null)
        {
            // Extract all the rows in the current Result Set of DbDataReader.
            DbResultSet readOnlyFieldRowsWithProperties =
                await QueryExecutor.ExtractResultSetFromDbDataReaderAsync(reader);

            List<string> readOnlyFields = new();

            foreach (DbResultSetRow readOnlyFieldRowWithProperties in readOnlyFieldRowsWithProperties.Rows)
            {
                Dictionary<string, object?> readOnlyFieldInfo = readOnlyFieldRowWithProperties.Columns;
                string fieldName = (string)readOnlyFieldInfo["COLUMN_NAME"]!;
                readOnlyFields.Add(fieldName);
            }

            return readOnlyFields;
        }

        /// <summary>
        /// Hydrates the table definition (SourceDefinition) with database foreign key
        /// metadata that define a relationship's referencing and referenced columns.
        /// </summary>
        /// <param name="dbEntitiesToBePopulatedWithFK">List of database entities
        /// whose definition has to be populated with foreign key information.</param>
        private void FillInferredFkInfo(
            IEnumerable<SourceDefinition> dbEntitiesToBePopulatedWithFK)
        {
            foreach (SourceDefinition sourceDefinition in dbEntitiesToBePopulatedWithFK)
            {
                foreach ((string sourceEntityName, RelationshipMetadata relationshipData)
                       in sourceDefinition.SourceEntityRelationshipMap)
                {
                    // Create ForeignKeyDefinition objects representing the relationships
                    // between the source entity and each of its defined target entities.
                    foreach ((string targetEntityName, List<ForeignKeyDefinition> fKDefinitionsToTarget) in relationshipData.TargetEntityToFkDefinitionMap)
                    {
                        // fkDefinitionsToTarget is a List that is hydrated differently depending
                        // on the source of the relationship metadata:
                        // 1. Database FK constraints:
                        //      - One ForeignKeyDefinition with the db schema specified Referencing and Referenced tables.
                        // 2. Config Defined:
                        //      - Two ForeignKeyDefinition objects:
                        //        1.  Referencing table: Source entity, Referenced table: Target entity
                        //        2.  Referencing table: Target entity, Referenced table: Source entity
                        List<ForeignKeyDefinition> validatedFKDefinitionsToTarget = GetValidatedFKs(fKDefinitionsToTarget);
                        relationshipData.TargetEntityToFkDefinitionMap[targetEntityName] = validatedFKDefinitionsToTarget;
                    }
                }
            }
        }

        /// <summary>
        /// Loops over all the foreign key definitions defined for the target entity in the source entity's definition
        /// and adds to the set of validated FK definitions:
        /// 1. All the FK definitions which actually map to a foreign key constraint defined in the database.
        ///    - When the source/target fields are also provided in the config, they override the database resolved FK constraint.
        /// 2. FK definitions for custom relationships defined by the user in the configuration file where no FK constraint exists between
        /// the pair of (source, target) entities.
        /// </summary>
        /// <param name="fKDefinitionsToTarget">List of FK definitions defined in the runtime config from source to target.</param>
        /// <returns>List of validated FK definitions from source to target.</returns>
        private List<ForeignKeyDefinition> GetValidatedFKs(List<ForeignKeyDefinition> fKDefinitionsToTarget)
        {
            List<ForeignKeyDefinition> validatedFKDefinitionsToTarget = new();
            foreach (ForeignKeyDefinition configResolvedFkDefinition in fKDefinitionsToTarget)
            {
                // Check whether DAB found a match between 'configResolvedFkDefinition' and 'databaseResolvedFKDefinition's {referencing -> referenced} entity pair.
                if (PairToFkDefinition is not null &&
                    PairToFkDefinition.TryGetValue(configResolvedFkDefinition.Pair, out ForeignKeyDefinition? databaseResolvedFkDefinition))
                {
                    if (DoesConfiguredRelationshipOverrideDatabaseFkConstraint(configResolvedFkDefinition))
                    {
                        validatedFKDefinitionsToTarget.Add(configResolvedFkDefinition);

                        // Save additional metadata for use when processing requests on self-joined/referencing entities.
                        if (IsSelfJoiningRelationship(configResolvedFkDefinition))
                        {
                            EntityRelationshipKey entityToFkDefKey = new(
                                entityName: configResolvedFkDefinition.SourceEntityName,
                                relationshipName: configResolvedFkDefinition.RelationshipName);
                            RelationshipToFkDefinition.TryAdd(entityToFkDefKey, configResolvedFkDefinition);
                        }
                    }
                    else
                    {
                        // When the configured relationship doesn't override the database FK constraint,
                        // DAB can consolidate the referenced and referencing columns from the database FK definition
                        // into the configResolvedFkDefinition object.
                        configResolvedFkDefinition.ReferencedColumns = databaseResolvedFkDefinition.ReferencedColumns;
                        configResolvedFkDefinition.ReferencingColumns = databaseResolvedFkDefinition.ReferencingColumns;
                        validatedFKDefinitionsToTarget.Add(configResolvedFkDefinition);

                        // Save additional metadata for use when processing requests on self-joined/referencing entities.
                        // Since the configResolvedFkDefinition has additional metadata populated, DAB supplements that
                        // object by using the inferred FK definition's referenced/referencing columns.
                        if (IsSelfJoiningRelationship(databaseResolvedFkDefinition))
                        {
                            EntityRelationshipKey entityToFkDefKey = new(
                                entityName: configResolvedFkDefinition.SourceEntityName,
                                relationshipName: configResolvedFkDefinition.RelationshipName);
                            RelationshipToFkDefinition.TryAdd(entityToFkDefKey, configResolvedFkDefinition);
                        }
                    }
                }
                else
                {
                    // A database foreign key doesn't exist that matches configResolvedFkDefinition's referencing and referenced
                    // tables. This section now checks whether DAB resolved a database foreign key definition
                    // matching the inverse order of the referencing/referenced tables.
                    // A match indicates that a FK constraint exists between the source and target entities and
                    // DAB can skip adding the optimstically created configResolvedFkDefinition
                    // to the list of validated foreign key definitions.
                    //
                    // A database FK constraint may exist between the inverse order of referencing/referenced tables
                    // in configResolvedFkDefinition when the relationship has a right cardinality of 1.
                    // DAB optimistically created ForeignKeyDefinition objects denoting relationships between:
                    // both source->target and target->source to the entity's SourceDefinition
                    // because during relationship preprocessing, DAB doesn't know if the relationship is an N:1 a 1:1 relationship.
                    // So here, we need to remove the "wrong" FK definition for:
                    // 1. N:1 relationships,
                    // 2. 1:1 relationships where an FK constraint exists only from source->target or target->source but not both.
                    //
                    // E.g. For a relationship between Book->Publisher entities with cardinality configured to 1 (many to one),
                    // DAB added two Foreign key definitions to Book's source definition:
                    // 1. Book->Publisher [Referencing: Book, Referenced: Publisher] ** this is the correct foreign key definition
                    // 2. Publisher->Book [Referencing: Publisher, Referenced: Book]
                    // This is because DAB pre-processes runtime config relationships prior to processing database FK definitions.
                    // Consequently, because Book->Publisher is an N:1 relationship, DAB optimistically generated ForeignKeyDefinition
                    // objects for both source->target and target->source entities because DAB doesn't yet have db metadata
                    // to confirm which combination of optimistically generated ForeignKeyDefinition objects matched
                    // the database FK relationship metadata.
                    //
                    // At this point in the code, DAB now has the database resolved FK metadata and can determine whether
                    // 1. configResolvedFkDefinition matches a database fk definition -> isn't added to the list of
                    //    validated FK definitions because it's already added.
                    // 2. configResolvedFkDefinition doesn't match a database fk definition -> added to the list of
                    //    validated FK definitions because it's not already added.
                    bool doesFkExistInDatabase = VerifyForeignKeyExistsInDB(
                        databaseTableA: configResolvedFkDefinition.Pair.ReferencingDbTable,
                        databaseTableB: configResolvedFkDefinition.Pair.ReferencedDbTable);

                    if (!doesFkExistInDatabase)
                    {
                        validatedFKDefinitionsToTarget.Add(configResolvedFkDefinition);

                        // The following operation generates FK metadata for use when processing requests on self-joined/referencing entities.
                        if (IsSelfJoiningRelationship(configResolvedFkDefinition))
                        {
                            EntityRelationshipKey key = new(entityName: configResolvedFkDefinition.SourceEntityName, configResolvedFkDefinition.RelationshipName);
                            RelationshipToFkDefinition.TryAdd(key, configResolvedFkDefinition);
                        }
                    }
                }
            }

            return validatedFKDefinitionsToTarget;
        }

        /// <summary>
        /// Returns whether the supplied foreign key definition denotes a self-joining relationship
        /// by checking whether the backing tables are the same.
        /// </summary>
        /// <param name="fkDefinition">ForeignKeyDefinition representing a relationship.</param>
        /// <returns>true when the ForeignKeyDefinition represents a self-joining relationship</returns>
        private static bool IsSelfJoiningRelationship(ForeignKeyDefinition fkDefinition)
        {
            return fkDefinition.Pair.ReferencedDbTable.FullName.Equals(fkDefinition.Pair.ReferencingDbTable.FullName);
        }

        /// <summary>
        /// When a relationship is defined in the runtime config, the user may define
        /// source and target fields. By doing so, the user overrides the
        /// foreign key constraint defined in the database.
        /// </summary>
        /// <param name="configResolvedFkDefinition">FkDefinition resolved from the runtime config.</param>
        /// <returns>True when the passed in foreign key definition defines referencing/referenced columns.</returns>
        private static bool DoesConfiguredRelationshipOverrideDatabaseFkConstraint(ForeignKeyDefinition configResolvedFkDefinition)
        {
            return configResolvedFkDefinition.ReferencingColumns.Count > 0 && configResolvedFkDefinition.ReferencedColumns.Count > 0;
        }

        /// <summary>
        /// Returns whether DAB has resolved a foreign key from the database
        /// linking databaseTableA and databaseTableB.
        /// A database foreign key definition explicitly denotes the referencing table and the referenced table.
        /// This function creates two RelationShipPair objects, interchanging which datatable is referencing
        /// and which table is referenced, so that DAB can definitevly identify whether a database foreign key exists.
        /// - When DAB pre-processes relationships in the config, DAB creates two foreign key definition objects
        /// because the config doesn't tell DAB which table is referencing vs referenced. This function is called when
        /// DAB is determining which of the two FK definitions to keep.
        /// </summary>
        public bool VerifyForeignKeyExistsInDB(
            DatabaseTable databaseTableA,
            DatabaseTable databaseTableB)
        {
            if (PairToFkDefinition is null)
            {
                return false;
            }

            RelationShipPair pairAB = new(
                referencingDbObject: databaseTableA,
                referencedDbObject: databaseTableB);

            RelationShipPair pairBA = new(
                referencingDbObject: databaseTableB,
                referencedDbObject: databaseTableA);

            return (PairToFkDefinition.ContainsKey(pairAB) || PairToFkDefinition.ContainsKey(pairBA));
        }

        /// <summary>
        /// Retrieving the partition key path, for cosmosdb_nosql only
        /// </summary>
        public string? GetPartitionKeyPath(string database, string container)
            => throw new NotImplementedException();

        /// <summary>
        /// Setting the partition key path, for cosmosdb_nosql only
        /// </summary>
        public void SetPartitionKeyPath(string database, string container, string partitionKeyPath)
            => throw new NotImplementedException();

        public bool IsDevelopmentMode()
        {
            return _runtimeConfigProvider.GetConfig().IsDevelopmentMode();
        }

        /// <inheritdoc/>
        public bool TryGetFKDefinition(
            string sourceEntityName,
            string targetEntityName,
            string referencingEntityName,
            string referencedEntityName,
            [NotNullWhen(true)] out ForeignKeyDefinition? foreignKeyDefinition,
            bool isMToNRelationship = false)
        {
            if (GetEntityNamesAndDbObjects().TryGetValue(sourceEntityName, out DatabaseObject? sourceDbObject) &&
                GetEntityNamesAndDbObjects().TryGetValue(referencingEntityName, out DatabaseObject? referencingDbObject) &&
                GetEntityNamesAndDbObjects().TryGetValue(referencedEntityName, out DatabaseObject? referencedDbObject))
            {
                DatabaseTable referencingDbTable = (DatabaseTable)referencingDbObject;
                DatabaseTable referencedDbTable = (DatabaseTable)referencedDbObject;
                SourceDefinition sourceDefinition = sourceDbObject.SourceDefinition;
                RelationShipPair referencingReferencedPair;
                List<ForeignKeyDefinition> fKDefinitions = sourceDefinition.SourceEntityRelationshipMap[sourceEntityName].TargetEntityToFkDefinitionMap[targetEntityName];

                // At this point, we are sure that a valid foreign key definition would exist from the referencing entity
                // to the referenced entity because we validate it during the startup that the Foreign key information
                // has been inferred for all the relationships.
                if (isMToNRelationship)
                {

                    foreignKeyDefinition = fKDefinitions.FirstOrDefault(
                                                            fk => string.Equals(referencedDbTable.FullName, fk.Pair.ReferencedDbTable.FullName, StringComparison.OrdinalIgnoreCase)
                                                            && fk.ReferencingColumns.Count > 0
                                                            && fk.ReferencedColumns.Count > 0)!;
                }
                else
                {
                    referencingReferencedPair = new(referencingDbTable, referencedDbTable);
                    foreignKeyDefinition = fKDefinitions.FirstOrDefault(
                                                            fk => fk.Pair.Equals(referencingReferencedPair) &&
                                                            fk.ReferencingColumns.Count > 0
                                                            && fk.ReferencedColumns.Count > 0)!;
                }

                return true;
            }

            foreignKeyDefinition = null;
            return false;
        }
    }
}

