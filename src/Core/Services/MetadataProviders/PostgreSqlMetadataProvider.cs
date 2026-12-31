// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections;
using System.Data;
using System.Net;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Service.Exceptions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Azure.DataApiBuilder.Core.Services
{
    /// <summary>
    /// PostgreSql specific override for SqlMetadataProvider.
    /// All the method definitions from base class are sufficient
    /// this class is only created for symmetricity with MySql
    /// and ease of expanding the generics specific to PostgreSql.
    /// </summary>
    public class PostgreSqlMetadataProvider :
        SqlMetadataProvider<NpgsqlConnection, NpgsqlDataAdapter, NpgsqlCommand>
    {

        public PostgreSqlMetadataProvider(
            RuntimeConfigProvider runtimeConfigProvider,
            RuntimeConfigValidator runtimeConfigValidator,
            IAbstractQueryManagerFactory queryManagerFactory,
            ILogger<ISqlMetadataProvider> logger,
            string dataSourceName,
            bool isValidateOnly = false)
            : base(runtimeConfigProvider, runtimeConfigValidator, queryManagerFactory, logger, dataSourceName, isValidateOnly)
        {
        }

        /// <summary>
        /// Only used for PostgreSql.
        /// The connection string could contain the schema,
        /// in which case it will be associated with the
        /// property 'SearchPath' in the string builder we create.
        /// If `SearchPath` is null we assign the empty string to the
        /// the out param schemaName, otherwise we assign the
        /// value associated with `SearchPath`.
        /// </summary>
        /// <param name="schemaName">the schema name we save.</param>
        /// <returns>true if non empty schema in connection string, false otherwise.</returns>
        public static bool TryGetSchemaFromConnectionString(string connectionString, out string schemaName)
        {
            NpgsqlConnectionStringBuilder connectionStringBuilder;
            try
            {
                connectionStringBuilder = new(connectionString);
            }
            catch (Exception ex)
            {
                throw new DataApiBuilderException(
                    message: DataApiBuilderException.CONNECTION_STRING_ERROR_MESSAGE,
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization,
                    innerException: ex);
            }

            schemaName = connectionStringBuilder.SearchPath is null ? string.Empty : connectionStringBuilder.SearchPath;
            return string.IsNullOrEmpty(schemaName) ? false : true;
        }

        public override string GetDefaultSchemaName()
        {
            return "public";
        }

        /// <inheritdoc/>
        protected override Task FillSchemaForStoredProcedureAsync(
            Entity procedureEntity,
            string entityName,
            string schemaName,
            string storedProcedureSourceName,
            StoredProcedureDefinition storedProcedureDefinition,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new DataApiBuilderException(
                message: $"PostgreSQL stored procedures are not supported for entity '{entityName}'. Use source type 'function' for a PostgreSQL function.",
                statusCode: HttpStatusCode.ServiceUnavailable,
                subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
        }

        /// <inheritdoc/>
        protected override async Task FillSchemaForFunctionAsync(
            Entity procedureEntity,
            string entityName,
            string schemaName,
            string storedProcedureSourceName,
            StoredProcedureDefinition storedProcedureDefinition,
            CancellationToken cancellationToken)
        {
            using NpgsqlConnection conn = new(ConnectionString);

            try
            {
                await QueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(conn, _dataSourceName, cancellationToken);
                await conn.OpenAsync(cancellationToken);

                string functionMetadataQuery = @"
                    SELECT specific_name
                    FROM information_schema.routines
                    WHERE routine_schema = @schemaName AND routine_name = @functionName
                      AND routine_type = 'FUNCTION'";

                string specificName;
                using (NpgsqlCommand functionCommand = new(functionMetadataQuery, conn))
                {
                    functionCommand.Parameters.AddWithValue("@schemaName", schemaName);
                    functionCommand.Parameters.AddWithValue("@functionName", storedProcedureSourceName);

                    using NpgsqlDataReader reader = await functionCommand.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken))
                    {
                        throw new DataApiBuilderException(
                            message: $"No function definition found for the given database object {storedProcedureSourceName}",
                            statusCode: System.Net.HttpStatusCode.ServiceUnavailable,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                    }

                    specificName = reader.GetString(0);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        throw new DataApiBuilderException(
                            message: $"The PostgreSQL function {schemaName}.{storedProcedureSourceName} is overloaded; configure a uniquely named function.",
                            statusCode: HttpStatusCode.ServiceUnavailable,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                    }
                }

                // Retrieve parameter metadata from PostgreSQL information schema
                string parameterMetadataQuery = @"
                    SELECT
                        p.parameter_name,
                        p.data_type
                    FROM
                        information_schema.parameters p
                    WHERE
                        p.parameter_mode IN ('IN', 'INOUT') AND
                        p.specific_catalog = current_database() AND
                        p.specific_schema = @schemaName AND p.specific_name = @specificName
                    ORDER BY p.ordinal_position";

                using (NpgsqlCommand parameterCommand = new(parameterMetadataQuery, conn))
                {
                    parameterCommand.Parameters.AddWithValue("@schemaName", schemaName);
                    parameterCommand.Parameters.AddWithValue("@specificName", specificName);

                    using NpgsqlDataReader reader = await parameterCommand.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                    {
                        if (reader.IsDBNull(0))
                        {
                            throw new DataApiBuilderException(
                                message: $"The PostgreSQL function {schemaName}.{storedProcedureSourceName} has an unnamed input parameter; all input parameters must be named.",
                                statusCode: HttpStatusCode.ServiceUnavailable,
                                subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
                        }

                        string sqlType = reader.GetString(1);
                        Type systemType = SqlToCLRType(sqlType);
                        ParameterDefinition paramDefinition = new()
                        {
                            SystemType = systemType,
                            DbType = TypeHelper.GetDbTypeFromSystemType(systemType)
                        };

                        storedProcedureDefinition.Parameters.Add(reader.GetString(0), paramDefinition);
                    }
                }
            }
            catch (DataApiBuilderException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string message = $"Cannot obtain Schema for entity {entityName} " +
                                 $"with underlying database object source: {schemaName}.{storedProcedureSourceName} " +
                                 $"due to: {ex.Message}";

                throw new DataApiBuilderException(
                    message: message,
                    innerException: ex,
                    statusCode: System.Net.HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }
        }

        /// <summary>
        /// Takes a string version of a PostgreSql data type and returns its .NET common language runtime (CLR) counterpart
        /// TODO: For PostgreSql stored procedure support, this needs to be implemented.
        /// </summary>
        public override Type SqlToCLRType(string sqlType)
        {
            switch (sqlType.ToLower())
            {
                case "boolean":
                case "bool":
                    return typeof(bool);

                case "smallint":
                    return typeof(short);

                case "integer":
                case "int":
                    return typeof(int);

                case "bigint":
                    return typeof(long);

                case "real":
                    return typeof(float);

                case "double precision":
                    return typeof(double);

                case "numeric":
                case "decimal":
                    return typeof(decimal);

                case "money":
                    return typeof(decimal);

                case "character varying":
                case "varchar":
                case "character":
                case "char":
                case "text":
                    return typeof(string);

                case "bytea":
                    return typeof(byte[]);

                case "date":
                    return typeof(DateTime);

                case "timestamp":
                case "timestamp without time zone":
                    return typeof(DateTime);

                case "timestamp with time zone":
                    return typeof(DateTimeOffset);

                case "time":
                case "time without time zone":
                    return typeof(TimeSpan);

                case "time with time zone":
                    return typeof(DateTimeOffset);

                case "interval":
                    return typeof(TimeSpan);

                case "uuid":
                    return typeof(Guid);

                case "json":
                case "jsonb":
                    return typeof(string);

                case "xml":
                    return typeof(string);

                case "inet":
                    return typeof(System.Net.IPAddress);

                case "cidr":
                    return typeof(ValueTuple<System.Net.IPAddress, int>);

                case "macaddr":
                    return typeof(System.Net.NetworkInformation.PhysicalAddress);

                case "bit":
                case "bit varying":
                    return typeof(BitArray);

                case "point":
                    return typeof((double, double));

                case "line":
                    return typeof(string); // Implement a custom type if needed

                case "lseg":
                    return typeof((double, double)[]);

                case "box":
                    return typeof((double, double)[]);

                case "path":
                    return typeof((double, double)[]);

                case "polygon":
                    return typeof((double, double)[]);

                case "circle":
                    return typeof((double, double, double));

                case "tsvector":
                    return typeof(string); // Implement a custom type if needed

                case "tsquery":
                    return typeof(string); // Implement a custom type if needed

                default:
                    throw new NotSupportedException($"The SQL type '{sqlType}' is not supported.");
            }
        }

        /// <summary>
        /// Maps PostgreSQL array udt_name prefixes to their CLR element types.
        /// PostgreSQL array types in information_schema use udt_name with a leading underscore
        /// (e.g., _int4 for int[], _text for text[]).
        /// </summary>
        private static readonly Dictionary<string, Type> _pgArrayUdtToElementType = new(StringComparer.OrdinalIgnoreCase)
        {
            ["_int2"] = typeof(short),
            ["_int4"] = typeof(int),
            ["_int8"] = typeof(long),
            ["_float4"] = typeof(float),
            ["_float8"] = typeof(double),
            ["_numeric"] = typeof(decimal),
            ["_bool"] = typeof(bool),
            ["_text"] = typeof(string),
            ["_varchar"] = typeof(string),
            ["_bpchar"] = typeof(string),
            ["_uuid"] = typeof(Guid),
            ["_timestamp"] = typeof(DateTime),
            ["_timestamptz"] = typeof(DateTimeOffset),
            ["_json"] = typeof(string),
            ["_jsonb"] = typeof(string),
            ["_money"] = typeof(decimal),
        };

        /// <summary>
        /// Maps PostgreSQL array data_type prefixes to their CLR element types.
        /// PostgreSQL array types in information_schema use udt_name with a leading underscore
        /// (e.g., integer[] for int[], text[] for text[]).
        /// </summary>
        private static readonly Dictionary<string, Type> _pgArrayDataTypeToElementType = new(StringComparer.OrdinalIgnoreCase)
        {
            ["smallint[]"] = typeof(short),
            ["integer[]"] = typeof(int),
            ["bigint[]"] = typeof(long),
            ["real[]"] = typeof(float),
            ["double precision[]"] = typeof(double),
            ["numeric[]"] = typeof(decimal),
            ["boolean[]"] = typeof(bool),
            ["text[]"] = typeof(string),
            ["character varying[]"] = typeof(string),
            ["character[]"] = typeof(string),
            ["uuid[]"] = typeof(Guid),
            ["timestamp without time zone[]"] = typeof(DateTime),
            ["timestamp with time zone[]"] = typeof(DateTimeOffset),
            ["json[]"] = typeof(string),
            ["jsonb[]"] = typeof(string),
            ["money[]"] = typeof(decimal),
        };

        /// <summary>
        /// Override to detect PostgreSQL array columns using information_schema metadata.
        /// Npgsql's DataAdapter reports array columns as System.Array (the abstract base class),
        /// so we use the data_type and udt_name from information_schema.columns to identify arrays
        /// and resolve their element types.
        /// </summary>
        protected override void PopulateColumnDefinitionWithHasDefaultAndDbType(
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

                    // Detect array columns: data_type is "ARRAY" in information_schema for PostgreSQL array types.
                    string dataType = columnInfo["DATA_TYPE"] is string dt ? dt : string.Empty;
                    if (string.Equals(dataType, "ARRAY", StringComparison.OrdinalIgnoreCase))
                    {
                        string udtName = columnInfo["UDT_NAME"] is string udt ? udt : string.Empty;
                        if (_pgArrayUdtToElementType.TryGetValue(udtName, out Type? elementType))
                        {
                            columnDefinition.IsArrayType = true;
                            columnDefinition.ElementSystemType = elementType;
                            columnDefinition.SystemType = elementType.MakeArrayType();
                            columnDefinition.IsReadOnly = true;
                        }
                    }
                    else if (dataType.Contains("[]", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_pgArrayDataTypeToElementType.TryGetValue(dataType, out Type? elementType))
                        {
                            columnDefinition.IsArrayType = true;
                            columnDefinition.ElementSystemType = elementType;
                            columnDefinition.SystemType = elementType.MakeArrayType();
                            columnDefinition.IsReadOnly = true;
                        }
                    }

                    columnDefinition.DbType = TypeHelper.GetDbTypeFromSystemType(columnDefinition.SystemType);
                }
            }
        }
    }
}
