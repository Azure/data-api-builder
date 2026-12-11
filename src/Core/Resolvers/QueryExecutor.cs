// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Telemetry.Product;
using Azure.DataApiBuilder.Service.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlTypes;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace Azure.DataApiBuilder.Core.Resolvers
{
    /// <summary>
    /// Encapsulates query execution apis.
    /// </summary>
    public class QueryExecutor<TConnection> : IQueryExecutor
        where TConnection : DbConnection, new()
    {
        private const string TOTALDBEXECUTIONTIME = "TotalDbExecutionTime";
        protected static readonly object _httpContextLock = new();

        protected DbExceptionParser DbExceptionParser { get; }
        protected ILogger<IQueryExecutor> QueryExecutorLogger { get; }
        protected RuntimeConfigProvider ConfigProvider { get; }
        protected IHttpContextAccessor HttpContextAccessor { get; }

        // The maximum number of attempts that can be made to execute the query successfully in addition to the first attempt.
        // So to say in case of transient exceptions, the query will be executed (_maxRetryCount + 1) times at max.
        private static int _maxRetryCount = 2;

        private AsyncRetryPolicy _retryPolicyAsync;

        private RetryPolicy _retryPolicy;

        private int _maxResponseSizeMB;
        private long _maxResponseSizeBytes;
        private static readonly AsyncLocal<CancellationToken> _currentExecutionCancellationToken = new();

        /// <summary>
        /// Dictionary that stores dataSourceName to its corresponding connection string builder.
        /// </summary>
        public virtual IDictionary<string, DbConnectionStringBuilder> ConnectionStringBuilders { get; set; }

        public QueryExecutor(DbExceptionParser dbExceptionParser,
                             ILogger<IQueryExecutor> logger,
                             RuntimeConfigProvider configProvider,
                             IHttpContextAccessor httpContextAccessor,
                             HotReloadEventHandler<HotReloadEventArgs>? handler)
        {
            DbExceptionParser = dbExceptionParser;
            QueryExecutorLogger = logger;
            ConnectionStringBuilders = new Dictionary<string, DbConnectionStringBuilder>();
            ConfigProvider = configProvider;
            HttpContextAccessor = httpContextAccessor;
            _maxResponseSizeMB = configProvider.GetConfig().MaxResponseSizeMB();
            _maxResponseSizeBytes = _maxResponseSizeMB * 1024 * 1024;

            _retryPolicyAsync = Policy
                .Handle<DbException>(DbExceptionParser.IsTransientException)
                .WaitAndRetryAsync(
                    retryCount: _maxRetryCount,
                    sleepDurationProvider: (attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                    onRetry: (exception, backOffTime) =>
                    {
                        QueryExecutorLogger.LogError(exception: exception, message: "Error during query execution, retrying.");
                    });

            _retryPolicy = Policy
                .Handle<DbException>(DbExceptionParser.IsTransientException)
                .WaitAndRetry(
                    retryCount: _maxRetryCount,
                    sleepDurationProvider: (attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt)),
                    onRetry: (exception, backOffTime) =>
                    {
                        QueryExecutorLogger.LogError(exception: exception, message: "Error during query execution, retrying.");
                    });
        }

        /// <inheritdoc/>
        public virtual TResult? ExecuteQuery<TResult>(
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, TResult>? dataReaderHandler,
            HttpContext? httpContext = null,
            List<string>? args = null,
            string dataSourceName = "")
        {
            if (string.IsNullOrEmpty(dataSourceName))
            {
                dataSourceName = ConfigProvider.GetConfig().DefaultDataSourceName;
            }

            using TConnection conn = CreateConnection(dataSourceName);

            // Check if connection creation succeeded
            if (conn == null)
            {
                throw new DataApiBuilderException(
                    "Connection creation failed. Connection was null",
                    HttpStatusCode.InternalServerError,
                    DataApiBuilderException.SubStatusCodes.UnexpectedError);
            }

            int retryAttempt = 0;

            SetManagedIdentityAccessTokenIfAny(conn, dataSourceName);

            TResult? result = default(TResult?);

            result = _retryPolicy.Execute(() =>
            {
                retryAttempt++;
                try
                {
                    // When IsLateConfigured is true we are in a hosted scenario and do not reveal query information.
                    if (!ConfigProvider.IsLateConfigured)
                    {
                        string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                        QueryExecutorLogger.LogDebug("{correlationId} Executing query: {queryText}", correlationId, sqltext);
                    }

                    TResult? result = ExecuteQueryAgainstDb(conn, sqltext, parameters, dataReaderHandler, httpContext, dataSourceName, args);

                    if (retryAttempt > 1)
                    {
                        string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                        int maxRetries = _maxRetryCount + 1;
                        // This implies that the request got successfully executed during one of retry attempts.
                        QueryExecutorLogger.LogInformation("{correlationId} Request executed successfully in {retryAttempt} attempt of {maxRetries} available attempts.", correlationId, retryAttempt, maxRetries);
                    }

                    return result;
                }
                catch (DbException e)
                {
                    if (DbExceptionParser.IsTransientException((DbException)e) && retryAttempt < _maxRetryCount + 1)
                    {
                        throw;
                    }
                    else
                    {
                        QueryExecutorLogger.LogError(
                            exception: e,
                            message: "{correlationId} Query execution error due to:\n{errorMessage}",
                            HttpContextExtensions.GetLoggerCorrelationId(httpContext),
                            e.Message);

                        // Throw custom DABException
                        throw DbExceptionParser.Parse(e);
                    }
                }
            });

            return result;
        }

        /// <inheritdoc/>
        public virtual async Task<TResult?> ExecuteQueryAsync<TResult>(
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            string dataSourceName,
            HttpContext? httpContext = null,
            List<string>? args = null)
        {
            return await ExecuteQueryAsyncCore(
                sqltext,
                parameters,
                dataReaderHandler,
                dataSourceName,
                CancellationToken.None,
                httpContext,
                args);
        }

        /// <inheritdoc/>
        public async Task<TResult?> ExecuteQueryAsync<TResult>(
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            string dataSourceName,
            CancellationToken cancellationToken,
            HttpContext? httpContext = null,
            List<string>? args = null)
        {
            return await ExecuteQueryAsyncCore(
                sqltext,
                parameters,
                dataReaderHandler,
                dataSourceName,
                cancellationToken,
                httpContext,
                args);
        }

        private async Task<TResult?> ExecuteQueryAsyncCore<TResult>(
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            string dataSourceName,
            CancellationToken cancellationToken,
            HttpContext? httpContext,
            List<string>? args)
        {
            CancellationToken requestAborted =
                httpContext?.RequestAborted ?? CancellationToken.None;
            using CancellationTokenSource? linkedCancellation =
                cancellationToken.CanBeCanceled &&
                requestAborted.CanBeCanceled &&
                cancellationToken != requestAborted
                    ? CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        requestAborted)
                    : null;
            CancellationToken operationCancellationToken = linkedCancellation?.Token ??
                (cancellationToken.CanBeCanceled ? cancellationToken : requestAborted);

            operationCancellationToken.ThrowIfCancellationRequested();
            int retryAttempt = 0;

            if (string.IsNullOrEmpty(dataSourceName))
            {
                dataSourceName = ConfigProvider.GetConfig().DefaultDataSourceName;
            }

            using TConnection conn = CreateConnection(dataSourceName);

            // Check if connection creation succeeded
            if (conn == null)
            {
                throw new DataApiBuilderException(
                    "Connection creation failed. Connection was null",
                    HttpStatusCode.InternalServerError,
                    DataApiBuilderException.SubStatusCodes.UnexpectedError);
            }

            await SetManagedIdentityAccessTokenIfAnyAsync(
                conn,
                dataSourceName,
                operationCancellationToken);

            TResult? result = default(TResult);

            result = await _retryPolicyAsync.ExecuteAsync(async retryCancellationToken =>
            {
                retryCancellationToken.ThrowIfCancellationRequested();
                retryAttempt++;
                try
                {
                    // When IsLateConfigured is true we are in a hosted scenario and do not reveal query information.
                    if (!ConfigProvider.IsLateConfigured)
                    {
                        string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                        QueryExecutorLogger.LogDebug("{correlationId} Executing query: {queryText}", correlationId, sqltext);
                    }

                    // Preserve virtual dispatch to the established overload for legacy callers
                    // and test doubles. The token-aware overload is required when the caller
                    // supplied a token; retryCancellationToken then represents that token linked
                    // with HttpContext.RequestAborted when both are cancellable.
                    TResult? result = cancellationToken.CanBeCanceled
                        ? await ExecuteQueryAgainstDbAsync(
                            conn,
                            sqltext,
                            parameters,
                            dataReaderHandler,
                            httpContext,
                            dataSourceName,
                            args,
                            retryCancellationToken)
                        : await ExecuteQueryAgainstDbAsync(
                            conn,
                            sqltext,
                            parameters,
                            dataReaderHandler,
                            httpContext,
                            dataSourceName,
                            args);

                    if (retryAttempt > 1)
                    {
                        string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                        int maxRetries = _maxRetryCount + 1;
                        // This implies that the request got successfully executed during one of retry attempts.
                        QueryExecutorLogger.LogInformation("{correlationId} Request executed successfully in {retryAttempt} attempt of {maxRetries} available attempts.", correlationId, retryAttempt, maxRetries);
                    }

                    return result;
                }
                // Covers provider DbExceptions thrown before databaseAttempt starts (e.g. conn.OpenAsync).
                catch (DbException e) when (retryCancellationToken.IsCancellationRequested)
                {
                    throw CreateCancellationException(e, httpContext, retryCancellationToken);
                }
                catch (DbException e)
                {
                    if (DbExceptionParser.IsTransientException((DbException)e) && retryAttempt < _maxRetryCount + 1)
                    {
                        throw;
                    }
                    else
                    {
                        QueryExecutorLogger.LogError(
                            exception: e,
                            message: "{correlationId} Query execution error due to:\n{errorMessage}",
                            HttpContextExtensions.GetLoggerCorrelationId(httpContext),
                            e.Message);

                        // Throw custom DABException
                        throw DbExceptionParser.Parse(e);
                    }
                }
            }, operationCancellationToken);

            return result;
        }

        /// <summary>
        /// Creates and setups a TConnection to the data source of given name
        /// </summary>
        /// <param name="dataSourceName">The data source name</param>
        /// <returns>A connection to the data source</returns>
        /// <exception cref="DataApiBuilderException">Exeption thrown if the data source could not be found</exception>
        public virtual TConnection CreateConnection(string dataSourceName)
        {
            if (!ConnectionStringBuilders.ContainsKey(dataSourceName))
            {
                throw new DataApiBuilderException(
                    "Query execution failed. Could not find datasource to execute query against",
                    HttpStatusCode.BadRequest,
                    DataApiBuilderException.SubStatusCodes.DataSourceNotFound);
            }

            TConnection conn = new()
            {
                ConnectionString = ConnectionStringBuilders[dataSourceName].ConnectionString,
            };

            return conn;
        }

        /// <summary>
        /// Method to execute sql query against the database.
        /// </summary>
        /// <param name="conn">Connection object used to connect to database.</param>
        /// <param name="sqltext">Sql text to be executed.</param>
        /// <param name="parameters">The parameters used to execute the SQL text.</param>
        /// <param name="dataReaderHandler">The function to invoke to handle the results
        /// in the DbDataReader obtained after executing the query.</param>
        /// <param name="httpContext">Current user httpContext.</param>
        /// <param name="args">List of string arguments to the DbDataReader handler.</param>
        /// <returns>An object formed using the results of the query as returned by the given handler.</returns>
        public virtual async Task<TResult?> ExecuteQueryAgainstDbAsync<TResult>(
            TConnection conn,
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            HttpContext? httpContext,
            string dataSourceName,
            List<string>? args = null)
        {
            return await ExecuteQueryAgainstDbAsyncCore(
                conn,
                sqltext,
                parameters,
                dataReaderHandler,
                httpContext,
                dataSourceName,
                args,
                httpContext?.RequestAborted ?? CancellationToken.None);
        }

        public virtual async Task<TResult?> ExecuteQueryAgainstDbAsync<TResult>(
            TConnection conn,
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            HttpContext? httpContext,
            string dataSourceName,
            List<string>? args,
            CancellationToken cancellationToken)
        {
            return await ExecuteQueryAgainstDbAsyncCore(
                conn,
                sqltext,
                parameters,
                dataReaderHandler,
                httpContext,
                dataSourceName,
                args,
                cancellationToken);
        }

        private async Task<TResult?> ExecuteQueryAgainstDbAsyncCore<TResult>(
            TConnection conn,
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, Task<TResult>>? dataReaderHandler,
            HttpContext? httpContext,
            string dataSourceName,
            List<string>? args,
            CancellationToken cancellationToken)
        {
            Stopwatch queryExecutionTimer = new();
            queryExecutionTimer.Start();
            try
            {
                await conn.OpenAsync(cancellationToken);
                DbCommand cmd = PrepareDbCommand(conn, sqltext, parameters, httpContext, dataSourceName);
                TResult? result = default(TResult);
                CommandBehavior commandBehavior = ConfigProvider.GetConfig().MaxResponseSizeLogicEnabled() ? CommandBehavior.SequentialAccess : CommandBehavior.CloseConnection;

                // Start only at provider execution, not connection setup or the retry-policy boundary.
                // Each execution gets its own scope, including executions in a retry attempt.
                using EngineTelemetryMeasurementScope? databaseAttempt = BeginDatabaseAttempt(dataSourceName);
                try
                {
                    // Preserve the caller's linked cancellation through actual provider execution and row reading.
                    using (DbDataReader dbDataReader = await cmd.ExecuteReaderAsync(commandBehavior, cancellationToken))
                    {
                        if (dataReaderHandler is not null && dbDataReader is not null)
                        {
                            using CancellationTokenRegistration readerCancelRegistration = cancellationToken.CanBeCanceled
                                ? cancellationToken.Register(static state =>
                                {
                                    try
                                    {
                                        ((DbCommand)state!).Cancel();
                                    }
                                    catch
                                    {
                                        // Ignore errors if the command is already completed or disposed.
                                    }
                                }, cmd)
                                : default;

                            CancellationToken previousToken = _currentExecutionCancellationToken.Value;
                            _currentExecutionCancellationToken.Value = cancellationToken;
                            try
                            {
                                result = await dataReaderHandler(dbDataReader, args);
                            }
                            finally
                            {
                                _currentExecutionCancellationToken.Value = previousToken;
                            }
                        }
                        else
                        {
                            result = default(TResult);
                        }
                    }

                    databaseAttempt?.Complete(EngineTelemetryOutcome.Success);
                }
                catch (OperationCanceledException)
                {
                    databaseAttempt?.Complete(EngineTelemetryOutcome.Canceled);
                    throw;
                }
                catch (DbException e) when (cancellationToken.IsCancellationRequested)
                {
                    databaseAttempt?.Complete(EngineTelemetryOutcome.Canceled);
                    throw CreateCancellationException(e, httpContext, cancellationToken);
                }
                catch (DbException e)
                {
                    string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                    QueryExecutorLogger.LogError(
                        exception: e,
                        message: "{correlationId} Query execution error due to:\n{errorMessage}",
                        correlationId,
                        DbExceptionParser.GetLogMessage(e));
                    throw DbExceptionParser.Parse(e);
                }

                return result;
            }
            finally
            {
                queryExecutionTimer.Stop();
                AddDbExecutionTimeToMiddlewareContext(queryExecutionTimer.ElapsedMilliseconds);
            }
        }

        private OperationCanceledException CreateCancellationException(
            DbException e,
            HttpContext? httpContext,
            CancellationToken cancellationToken)
        {
            QueryExecutorLogger.LogDebug(
                exception: e,
                message: "{correlationId} Database operation failed after cancellation was requested: {errorMessage}",
                HttpContextExtensions.GetLoggerCorrelationId(httpContext),
                e.Message);
            return new OperationCanceledException(e.Message, e, cancellationToken);
        }

        /// <summary>
        /// Prepares a database command for execution.
        /// </summary>
        /// <param name="conn">Connection object used to connect to database.</param>
        /// <param name="sqltext">Sql text to be executed.</param>
        /// <param name="parameters">The parameters used to execute the SQL text.</param>
        /// <param name="httpContext">Current user httpContext.</param>
        /// <param name="dataSourceName">The name of the data source.</param>
        /// <returns>A DbCommand object ready for execution.</returns>
        public virtual DbCommand PrepareDbCommand(
            TConnection conn,
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            HttpContext? httpContext,
            string dataSourceName)
        {
            DbCommand cmd = conn.CreateCommand();
            cmd.CommandType = CommandType.Text;

            // Add query to send user data from DAB to the underlying database to enable additional security the user might have configured
            // at the database level.
            string sessionParamsQuery = GetSessionParamsQuery(httpContext, parameters, dataSourceName);

            cmd.CommandText = sessionParamsQuery + sqltext;
            if (parameters is not null)
            {
                foreach (KeyValuePair<string, DbConnectionParam> parameterEntry in parameters)
                {
                    DbParameter parameter = cmd.CreateParameter();
                    parameter.ParameterName = parameterEntry.Key;
                    parameter.Value = parameterEntry.Value.Value ?? DBNull.Value;
                    PopulateDbTypeForParameter(parameterEntry, parameter);
                    cmd.Parameters.Add(parameter);
                }
            }

            return cmd;
        }

        /// <inheritdoc/>
        public virtual TResult? ExecuteQueryAgainstDb<TResult>(
            TConnection conn,
            string sqltext,
            IDictionary<string, DbConnectionParam> parameters,
            Func<DbDataReader, List<string>?, TResult>? dataReaderHandler,
            HttpContext? httpContext,
            string dataSourceName,
            List<string>? args = null)
        {
            Stopwatch queryExecutionTimer = new();
            queryExecutionTimer.Start();
            try
            {
                conn.Open();
                DbCommand cmd = PrepareDbCommand(conn, sqltext, parameters, httpContext, dataSourceName);

                CommandBehavior commandBehavior = ConfigProvider.GetConfig().MaxResponseSizeLogicEnabled() ? CommandBehavior.SequentialAccess : CommandBehavior.CloseConnection;
                using EngineTelemetryMeasurementScope? databaseAttempt = BeginDatabaseAttempt(dataSourceName);
                try
                {
                    TResult? result;
                    using (DbDataReader dbDataReader = cmd.ExecuteReader(commandBehavior))
                    {
                        if (dataReaderHandler is not null && dbDataReader is not null)
                        {
                            result = dataReaderHandler(dbDataReader, args);
                        }
                        else
                        {
                            result = default(TResult);
                        }
                    }

                    databaseAttempt?.Complete(EngineTelemetryOutcome.Success);
                    return result;
                }
                catch (OperationCanceledException)
                {
                    databaseAttempt?.Complete(EngineTelemetryOutcome.Canceled);
                    throw;
                }
                catch (DbException e)
                {
                    string correlationId = HttpContextExtensions.GetLoggerCorrelationId(httpContext);
                    QueryExecutorLogger.LogError(
                        exception: e,
                        message: "{correlationId} Query execution error due to:\n{errorMessage}",
                        correlationId,
                        DbExceptionParser.GetLogMessage(e));
                    throw DbExceptionParser.Parse(e);
                }
            }
            finally
            {
                queryExecutionTimer.Stop();
                AddDbExecutionTimeToMiddlewareContext(queryExecutionTimer.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// Resolves only the provider category, preserving the request's captured source IDs
        /// across reload. The session excludes work without an eligible request.
        /// </summary>
        private EngineTelemetryMeasurementScope? BeginDatabaseAttempt(string dataSourceName)
        {
            EngineTelemetrySession? session = ConfigProvider.ProductTelemetry;
            RuntimeConfig? config = session?.CurrentRequest?.Config;
            if (session?.IsEnabled != true || config is null)
            {
                return null;
            }

            try
            {
                string resolvedDataSourceName = string.IsNullOrEmpty(dataSourceName) ? config.DefaultDataSourceName : dataSourceName;
                // A later executor selection may use the replacement model, while an already
                // prepared command still uses the captured one. Match the actual source ID.
                if (!config.CheckDataSourceExists(resolvedDataSourceName) &&
                    ConfigProvider.TryGetLoadedConfig(out RuntimeConfig? currentConfig))
                {
                    config = currentConfig;
                }

                DatabaseType? provider = config.CheckDataSourceExists(resolvedDataSourceName)
                    ? config.GetDataSourceFromDataSourceName(resolvedDataSourceName).DatabaseType
                    : null;
                return session.BeginDatabaseAttempt(provider);
            }
            catch (DataApiBuilderException)
            {
                // Multiple replacements can remove both models' attribution. Preserve the
                // observed attempt as unknown rather than discard it or guess its provider.
                return session.BeginDatabaseAttempt(null);
            }
        }

        /// <inheritdoc />
        public virtual string GetSessionParamsQuery(HttpContext? httpContext, IDictionary<string, DbConnectionParam> parameters, string dataSourceName = "")
        {
            return string.Empty;
        }

        /// <inheritdoc/>
        public virtual void PopulateDbTypeForParameter(KeyValuePair<string, DbConnectionParam> parameterEntry, DbParameter parameter)
        {
            // DbType for parameter is currently only populated for MsSql which has its own overridden implementation.
            return;
        }

        /// <inheritdoc />
        public virtual async Task SetManagedIdentityAccessTokenIfAnyAsync(
            DbConnection conn,
            string dataSourceName = "")
        {
            await SetManagedIdentityAccessTokenIfAnyAsync(
                conn,
                dataSourceName,
                CancellationToken.None);
        }

        /// <inheritdoc />
        public virtual async Task SetManagedIdentityAccessTokenIfAnyAsync(
            DbConnection conn,
            string dataSourceName,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // no-op in the base class.
            await Task.Yield();
        }

        public virtual void SetManagedIdentityAccessTokenIfAny(DbConnection conn, string dataSourceName = "")
        {
            // no-op in the base class.
            Task.Yield();
        }

        /// <inheritdoc />
        public async Task<bool> ReadAsync(DbDataReader reader)
        {
            CancellationToken cancellationToken = _currentExecutionCancellationToken.Value;
            try
            {
                return await reader.ReadAsync(cancellationToken);
            }
            catch (DbException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DbException e)
            {
                QueryExecutorLogger.LogError(
                    exception: e,
                    message: "Query execution error due to:\n{errorMessage}",
                    DbExceptionParser.GetLogMessage(e));
                throw DbExceptionParser.Parse(e);
            }
        }

        /// <inheritdoc />
        public bool Read(DbDataReader reader)
        {
            try
            {
                return reader.Read();
            }
            catch (DbException e)
            {
                QueryExecutorLogger.LogError(
                    exception: e,
                    message: "Query execution error due to:\n{errorMessage}",
                    DbExceptionParser.GetLogMessage(e));
                throw DbExceptionParser.Parse(e);
            }
        }
        /// <inheritdoc />
        public async Task<DbResultSet>
            ExtractResultSetFromDbDataReaderAsync(DbDataReader dbDataReader, List<string>? args = null)
        {
            DbResultSet dbResultSet = new(resultProperties: GetResultPropertiesAsync(dbDataReader).Result ?? new());
            long availableBytes = _maxResponseSizeBytes;
            while (await ReadAsync(dbDataReader))
            {
                if (dbDataReader.HasRows)
                {
                    DbResultSetRow dbResultSetRow = new();
                    DataTable? schemaTable = dbDataReader.GetSchemaTable();

                    if (schemaTable is not null)
                    {
                        foreach (DataRow schemaRow in schemaTable.Rows)
                        {
                            string columnName = (string)schemaRow["ColumnName"];

                            if (args is not null && !args.Contains(columnName))
                            {
                                continue;
                            }

                            int colIndex = dbDataReader.GetOrdinal(columnName);
                            if (!dbDataReader.IsDBNull(colIndex))
                            {
                                if (!ConfigProvider.GetConfig().MaxResponseSizeLogicEnabled())
                                {
                                    dbResultSetRow.Columns.Add(columnName, GetColumnInformation(dbDataReader, columnName));
                                }
                                else
                                {
                                    int columnSize = (int)schemaRow["ColumnSize"];
                                    availableBytes -= StreamDataIntoDbResultSetRow(
                                        dbDataReader, dbResultSetRow, columnName, columnSize, ordinal: colIndex, availableBytes);
                                }
                            }
                            else
                            {
                                dbResultSetRow.Columns.Add(columnName, value: null);
                            }
                        }
                    }

                    dbResultSet.Rows.Add(dbResultSetRow);
                }
            }

            return dbResultSet;
        }

        /// <inheritdoc />
        public DbResultSet
            ExtractResultSetFromDbDataReader(DbDataReader dbDataReader, List<string>? args = null)
        {
            DbResultSet dbResultSet = new(resultProperties: GetResultProperties(dbDataReader) ?? new());
            long availableBytes = _maxResponseSizeBytes;
            while (Read(dbDataReader))
            {
                if (dbDataReader.HasRows)
                {
                    DbResultSetRow dbResultSetRow = new();
                    DataTable? schemaTable = dbDataReader.GetSchemaTable();

                    if (schemaTable is not null)
                    {
                        foreach (DataRow schemaRow in schemaTable.Rows)
                        {
                            string columnName = (string)schemaRow["ColumnName"];

                            if (args is not null && !args.Contains(columnName))
                            {
                                continue;
                            }

                            int colIndex = dbDataReader.GetOrdinal(columnName);
                            if (!dbDataReader.IsDBNull(colIndex))
                            {
                                if (!ConfigProvider.GetConfig().MaxResponseSizeLogicEnabled())
                                {
                                    dbResultSetRow.Columns.Add(columnName, GetColumnInformation(dbDataReader, columnName));
                                }
                                else
                                {
                                    int columnSize = (int)schemaRow["ColumnSize"];
                                    availableBytes -= StreamDataIntoDbResultSetRow(
                                        dbDataReader, dbResultSetRow, columnName, columnSize, ordinal: colIndex, availableBytes);
                                }
                            }
                            else
                            {
                                dbResultSetRow.Columns.Add(columnName, value: null);
                            }
                        }
                    }

                    dbResultSet.Rows.Add(dbResultSetRow);
                }
            }

            return dbResultSet;
        }

        /// <inheritdoc />
        /// <Note>This function is a DbDataReader handler of type Func<DbDataReader, List<string>?, Task<TResult>>
        /// The parameter args is not used but is added to conform to the signature of the DbDataReader handler
        /// function argument of ExecuteQueryAsync.</Note>
        public async Task<JsonArray> GetJsonArrayAsync(
            DbDataReader dbDataReader,
            List<string>? args = null)
        {
            DbResultSet dbResultSet = await ExtractResultSetFromDbDataReaderAsync(dbDataReader);
            JsonArray resultArray = new();

            foreach (DbResultSetRow dbResultSetRow in dbResultSet.Rows)
            {
                if (dbResultSetRow.Columns.Count > 0)
                {
                    JsonElement result =
                        JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(dbResultSetRow.Columns));
                    // FromJsonElement() added to address .NET8 regression where the .Add() throws:
                    // System.InvalidOperationException: "The element cannot be an object or array."
                    resultArray.Add(FromJsonElement(result));
                }
            }

            return resultArray;
        }

        /// <summary>
        /// Regression in .NET8 due to added validation per:
        /// https://github.com/dotnet/runtime/issues/94842
        /// This is a suggested workaround per:
        /// https://github.com/dotnet/runtime/issues/70427#issuecomment-1150960366
        /// </summary>
        /// <param name="element">Input JsonElement to convert to JsonNode</param>
        /// <returns>JsonNode with underlying type: JsonArray, JsonObject, or JsonValue</returns>
        private static JsonNode? FromJsonElement(JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Array => JsonArray.Create(element),
                JsonValueKind.Object => JsonObject.Create(element),
                _ => JsonValue.Create(element)
            };
        }

        /// <inheritdoc />
        /// <Note>This function is a DbDataReader handler of type Func<DbDataReader, List<string>?, Task<TResult?>>
        /// The parameter args is not used but is added to conform to the signature of the DbDataReader handler
        /// function argument of ExecuteQueryAsync.</Note>
        public async Task<TResult?> GetJsonResultAsync<TResult>(
            DbDataReader dbDataReader,
            List<string>? args = null)
        {
            TResult? jsonResult = default;

            // HasRows is intentionally not checked: for failing queries SqlClient reports HasRows == false and
            // surfaces the server error only when the reader is advanced, so skipping the read hid the error.
            string jsonString = await GetJsonStringFromDbReader(dbDataReader);

            ///Json string can be null or empty when the returned result from the db is NULL.
            ///In dw case when the entire result is a null, a single row with an empty string is returned, owing to the isnullcheck that is done while constructing the json in the query.
            if (!string.IsNullOrEmpty(jsonString))
            {
                // Make sure to get the complete json string in case of large document.
                jsonResult = JsonSerializer.Deserialize<TResult>(jsonString);
            }

            if (jsonResult is null)
            {
                QueryExecutorLogger.LogInformation("Did not return any rows in the JSON result.");
            }

            return jsonResult;
        }

        /// <inheritdoc />
        /// <Note>This function is a DbDataReader handler of type
        /// Func<DbDataReader, List<string>?, Task<TResult?>></Note>
        public virtual async Task<DbResultSet> GetMultipleResultSetsIfAnyAsync(
            DbDataReader dbDataReader, List<string>? args = null)
        {
            DbResultSet dbResultSet
                = await ExtractResultSetFromDbDataReaderAsync(dbDataReader);

            /// Processes a second result set from DbDataReader if it exists.
            /// In MsSQL upsert:
            /// result set #1: result of the UPDATE operation.
            /// result set #2: result of the INSERT operation.
            if (dbResultSet.Rows.Count > 0 && dbResultSet.Rows.FirstOrDefault()!.Columns.Count > 0)
            {
                dbResultSet.ResultProperties.Add(SqlMutationEngine.IS_UPDATE_RESULT_SET, true);
                return dbResultSet;
            }
            else if (await dbDataReader.NextResultAsync())
            {
                // Since no first result set exists, we return the second result set.
                return await ExtractResultSetFromDbDataReaderAsync(dbDataReader);
            }
            else
            {
                // This is the case where UPDATE and INSERT both return no results.
                // e.g. a situation where the item with the given PK doesn't exist so there's
                // no update and PK is auto generated so no insert can happen.
                if (args is not null && args.Count == 2)
                {
                    string prettyPrintPk = args[0];
                    string entityName = args[1];

                    throw new DataApiBuilderException(
                        message: $"Cannot perform INSERT and could not find {entityName} " +
                            $"with primary key {prettyPrintPk} to perform UPDATE on.",
                            statusCode: HttpStatusCode.NotFound,
                            subStatusCode: DataApiBuilderException.SubStatusCodes.ItemNotFound);
                }
            }

            return dbResultSet;
        }

        /// <inheritdoc />
        /// <Note>This function is a DbDataReader handler of type
        /// Func<DbDataReader, List<string>?, Task<TResult?>></Note>
        public Task<Dictionary<string, object>> GetResultPropertiesAsync(
            DbDataReader dbDataReader,
            List<string>? columnNames = null)
        {
            Dictionary<string, object> resultProperties = new()
            {
                { nameof(dbDataReader.RecordsAffected), dbDataReader.RecordsAffected },
                { nameof(dbDataReader.HasRows), dbDataReader.HasRows }
            };
            return Task.FromResult(resultProperties);
        }

        /// <inheritdoc />
        /// <Note>This function is a DbDataReader handler of type
        /// Func<DbDataReader, List<string>?, TResult?></Note>
        public Dictionary<string, object> GetResultProperties(
            DbDataReader dbDataReader,
            List<string>? columnNames = null)
        {
            Dictionary<string, object> resultProperties = new()
            {
                { nameof(dbDataReader.RecordsAffected), dbDataReader.RecordsAffected },
                { nameof(dbDataReader.HasRows), dbDataReader.HasRows }
            };
            return resultProperties;
        }

        /// <summary>
        /// Reads data into jsonString.
        /// </summary>
        /// <param name="dbDataReader">DbDataReader.</param>
        /// <param name="availableSize">Available buffer.</param>
        /// <param name="resultJsonString">jsonString to read into.</param>
        /// <param name="ordinal">Ordinal of column being read.</param>
        /// <returns>size of data read in bytes.</returns>
        internal int StreamCharData(DbDataReader dbDataReader, long availableSize, StringBuilder resultJsonString, int ordinal)
        {
            long resultFieldSize = dbDataReader.GetChars(ordinal: ordinal, dataOffset: 0, buffer: null, bufferOffset: 0, length: 0);

            // if the size of the field is less than available size, then we can read the entire field.
            // else we throw exception.
            ValidateSize(availableSize, resultFieldSize);

            // If the cell is empty, don't append anything to the resultJsonString and return 0.
            if (resultFieldSize == 0)
            {
                return 0;
            }

            char[] buffer = new char[resultFieldSize];

            // read entire field into buffer and reduce available size.
            dbDataReader.GetChars(ordinal: ordinal, dataOffset: 0, buffer: buffer, bufferOffset: 0, length: buffer.Length);

            resultJsonString.Append(buffer);
            return buffer.Length;
        }

        /// <summary>
        /// Reads data into byteObject.
        /// </summary>
        /// <param name="dbDataReader">DbDataReader.</param>
        /// <param name="availableSize">Available buffer.</param>
        /// <param name="ordinal"> ordinal of column being read</param>
        /// <param name="resultBytes">bytes array to read result into.</param>
        /// <returns>size of data read in bytes.</returns>
        internal int StreamByteData(DbDataReader dbDataReader, long availableSize, int ordinal, out byte[]? resultBytes)
        {
            long resultFieldSize = dbDataReader.GetBytes(
                ordinal: ordinal, dataOffset: 0, buffer: null, bufferOffset: 0, length: 0);

            // if the size of the field is less than available size, then we can read the entire field.
            // else we throw exception.
            ValidateSize(availableSize, resultFieldSize);

            // If the cell is empty, set resultBytes to an empty array and return 0.
            if (resultFieldSize == 0)
            {
                resultBytes = Array.Empty<byte>();
                return 0;
            }

            resultBytes = new byte[resultFieldSize];

            dbDataReader.GetBytes(ordinal: ordinal, dataOffset: 0, buffer: resultBytes, bufferOffset: 0, length: resultBytes.Length);

            return resultBytes.Length;
        }

        /// <summary>
        /// Streams a column into the dbResultSetRow
        /// </summary>
        /// <param name="dbDataReader">DbDataReader</param>
        /// <param name="dbResultSetRow">Result set row to read into</param>
        /// <param name="availableBytes">Available bytes to read.</param>
        /// <param name="columnName">columnName to read</param>
        /// <param name="ordinal">ordinal of column.</param>
        /// <returns>size of data read in bytes</returns>
        internal int StreamDataIntoDbResultSetRow(DbDataReader dbDataReader, DbResultSetRow dbResultSetRow, string columnName, int columnSize, int ordinal, long availableBytes)
        {
            Type systemType = dbDataReader.GetFieldType(ordinal);
            int dataRead;

            if (systemType == typeof(string))
            {
                StringBuilder jsonString = new();
                dataRead = StreamCharData(
                    dbDataReader: dbDataReader, availableSize: availableBytes, resultJsonString: jsonString, ordinal: ordinal);

                dbResultSetRow.Columns.Add(columnName, jsonString.ToString());
            }
            else if (systemType == typeof(byte[]))
            {
                dataRead = StreamByteData(
                    dbDataReader: dbDataReader, availableSize: availableBytes, ordinal: ordinal, out byte[]? result);

                dbResultSetRow.Columns.Add(columnName, result);
            }
            else
            {
                dataRead = columnSize;
                ValidateSize(availableBytes, dataRead);
                dbResultSetRow.Columns.Add(columnName, GetColumnInformation(dbDataReader, columnName));
            }

            return dataRead;
        }

        /// <summary>
        /// This function reads the data from the DbDataReader and returns a JSON string.
        /// 1. MaxResponseSizeLogicEnabled is used like a feature flag.
        /// 2. If MaxResponseSize is not specified by the customer or is null,
        /// getString is used and entire data is read into memory.
        /// 3. If MaxResponseSize is specified by the customer, getChars is used.
        /// GetChars tries to read the data in chunks and if the data is more than the specified limit, it throws an exception.
        /// </summary>
        private async Task<string> GetJsonStringFromDbReader(DbDataReader dbDataReader)
        {
            StringBuilder jsonString = new();
            // Even though we only return a single cell, we need this loop for
            // MS SQL. Sadly it splits FOR JSON PATH output across multiple
            // rows if the JSON consists of more than 2033 bytes:
            // Sources:
            // 1. https://docs.microsoft.com/en-us/sql/relational-databases/json/format-query-results-as-json-with-for-json-sql-server?view=sql-server-2017#output-of-the-for-json-clause
            // 2. https://stackoverflow.com/questions/54973536/for-json-path-results-in-ssms-truncated-to-2033-characters/54973676
            // 3. https://docs.microsoft.com/en-us/sql/relational-databases/json/use-for-json-output-in-sql-server-and-in-client-apps-sql-server?view=sql-server-2017#use-for-json-output-in-a-c-client-app

            if (!ConfigProvider.GetConfig().MaxResponseSizeLogicEnabled())
            {
                while (await ReadAsync(dbDataReader))
                {
                    jsonString.Append(dbDataReader.GetString(0));
                }
            }
            else
            {
                long availableSize = _maxResponseSizeBytes;
                while (await ReadAsync(dbDataReader))
                {
                    // We only have a single column and hence when streaming data, we pass in 0 as the ordinal.
                    availableSize -= StreamCharData(
                        dbDataReader: dbDataReader, availableSize: availableSize, resultJsonString: jsonString, ordinal: 0);
                }
            }

            return jsonString.ToString();
        }

        /// <summary>
        /// This function validates the size of data being read is within the available size limit.
        /// </summary>
        /// <param name="availableSizeBytes">available size in bytes.</param>
        /// <param name="sizeToBeReadBytes">amount of data trying to be read in bytes</param>
        /// <exception cref="DataApiBuilderException">exception if size to be read is greater than data to be read.</exception>
        private void ValidateSize(long availableSizeBytes, long sizeToBeReadBytes)
        {
            if (sizeToBeReadBytes > availableSizeBytes)
            {
                throw new DataApiBuilderException(
                    message: $"The JSON result size exceeds max result size of {_maxResponseSizeMB}MB. Please use pagination to reduce size of result.",
                    statusCode: HttpStatusCode.RequestEntityTooLarge,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorProcessingData);
            }
        }

        /// <summary>
        /// Helper function to get column information from the DbDataReader and handle special cases like SqlVector<float>.
        /// </summary>
        /// <param name="dbDataReader"></param>
        /// <param name="columnName"></param>
        /// <returns></returns>
        private static object GetColumnInformation(DbDataReader dbDataReader, string columnName)
        {
            object value = dbDataReader[columnName];
            return value is SqlVector<float> vector ? vector.Memory : value;
        }

        internal virtual void AddDbExecutionTimeToMiddlewareContext(long time)
        {
            HttpContext? httpContext = HttpContextAccessor?.HttpContext;
            if (httpContext != null)
            {
                // locking is because we could have multiple queries in a single http request and each query will be processed in parallel leading to concurrent access of the httpContext.Items.
                lock (_httpContextLock)
                {
                    if (httpContext.Items.TryGetValue(TOTALDBEXECUTIONTIME, out object? currentValue) && currentValue is not null)
                    {
                        httpContext.Items[TOTALDBEXECUTIONTIME] = (long)currentValue + time;
                    }
                    else
                    {
                        httpContext.Items[TOTALDBEXECUTIONTIME] = time;
                    }
                }
            }
        }
    }
}
