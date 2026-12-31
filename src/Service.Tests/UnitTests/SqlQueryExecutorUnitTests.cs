// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.Tests.SqlTests;
using Azure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass, TestCategory(TestCategory.MSSQL)]
    public class SqlQueryExecutorUnitTests
    {
        // Error code for semaphore timeout in MsSql.
        private const int ERRORCODE_SEMAPHORE_TIMEOUT = 121;

        // The key of the item stored in http context
        private const string TOTAL_DB_EXECUTION_TIME = "TotalDbExecutionTime";

        /// <summary>
        /// SQL Server and DWSQL connections identify DAB before login without changing the connection string.
        /// </summary>
        [DataTestMethod]
        [DataRow(DatabaseType.MSSQL)]
        [DataRow(DatabaseType.DWSQL)]
        public void CreateConnection_SetsRegisteredApplication(DatabaseType databaseType)
        {
            const string connectionString = "Server=localhost;Database=telemetry;Integrated Security=true;Application Name=custom;";
            RuntimeConfig config = new(
                Schema: "",
                DataSource: new(databaseType, connectionString, new()),
                Entities: new(new Dictionary<string, Entity>()));
            using FileSystemRuntimeConfigLoader loader = new(new MockFileSystem()) { RuntimeConfig = config };
            using RuntimeConfigProvider provider = new(loader);
            Mock<DbExceptionParser> parser = new(provider);
            MsSqlQueryExecutor executor = new(
                provider, parser.Object, new Mock<ILogger<IQueryExecutor>>().Object, new HttpContextAccessor());

            using SqlConnection connection = executor.CreateConnection(config.DefaultDataSourceName);

            Assert.AreEqual(RegisteredApplication.DataApiBuilder, connection.RegisteredApplication);
            Assert.AreEqual(ConnectionState.Closed, connection.State);
            Assert.AreEqual(executor.ConnectionStringBuilders[config.DefaultDataSourceName].ConnectionString, connection.ConnectionString);
        }

        /// <summary>
        /// SqlClient registers providers for the configured Entra ID authentication methods.
        /// </summary>
        [DataTestMethod]
        [DataRow(SqlAuthenticationMethod.ActiveDirectoryDefault)]
        [DataRow(SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)]
        [DataRow(SqlAuthenticationMethod.ActiveDirectoryServicePrincipal)]
        public void SqlClient_RegistersAzureAuthenticationProvider(SqlAuthenticationMethod authenticationMethod)
        {
            Assert.IsNotNull(SqlAuthenticationProvider.GetProvider(authenticationMethod));
        }

        /// <summary>
        /// Validates managed identity token issued ONLY when connection string does not specify
        /// User, Password, and Authentication method.
        /// </summary>
        [DataTestMethod]
        [DataRow("Server =<>;Database=<>;User=xyz;", false, false,
            DisplayName = "No managed identity access token when connection string specifies User only.")]
        [DataRow("Server =<>;Database=<>;Password=xyz;", false, false,
            DisplayName = "No managed identity access token when connection string specifies Password only.")]
        [DataRow("Server =<>;Database=<>;Authentication=Active Directory Integrated;", false, false,
            DisplayName = "No managed identity access token when connection string specifies Authentication method only.")]
        [DataRow("Server =<>;Database=<>;User=xyz;Password=xxx", false, false,
            DisplayName = "No managed identity access token when connection string specifies both User and Password.")]
        [DataRow("Server =<>;Database=<>;UID=xyz;Pwd=xxx", false, false,
            DisplayName = "No managed identity access token when connection string specifies Uid and Pwd.")]
        [DataRow("Server =<>;Database=<>;User=xyz;Authentication=Active Directory Service Principal", false, false,
            DisplayName = "No managed identity access when connection string specifies both User and Authentication method.")]
        [DataRow("Server =<>;Database=<>;Password=xxx;Authentication=Active Directory Password;", false, false,
            DisplayName = "No managed identity access token when connection string specifies both Password and Authentication method.")]
        [DataRow("Server =<>;Database=<>;User=xyz;Password=xxx;Authentication=SqlPassword", false, false,
            DisplayName = "No managed identity access token when connection string specifies User, Password and Authentication method.")]
        [DataRow("Server =<>;Database=<>;Trusted_Connection=yes", false, false,
            DisplayName = "No managed identity access token when connection string specifies Trusted Connection.")]
        [DataRow("Server =<>;Database=<>;Integrated Security=true", false, false,
            DisplayName = "No managed identity access token when connection string specifies Integrated Security.")]
        [DataRow("Server =<>;Database=<>;", true, false,
            DisplayName = "Managed identity access token from config used " +
                "when connection string specifies none of User, Password and Authentication method.")]
        [DataRow("Server =<>;Database=<>;", true, true,
            DisplayName = "Default managed identity access token used " +
                "when connection string specifies none of User, Password and Authentication method")]
        public async Task TestHandleManagedIdentityAccess(
            string connectionString,
            bool expectManagedIdentityAccessToken,
            bool isDefaultAzureCredential)
        {
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, connectionString, new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader);
            Mock<DbExceptionParser> dbExceptionParser = new(provider);
            Mock<ILogger<MsSqlQueryExecutor>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            MsSqlQueryExecutor msSqlQueryExecutor = new(provider, dbExceptionParser.Object, queryExecutorLogger.Object, httpContextAccessor.Object);

            const string DEFAULT_TOKEN = "Default access token";
            const string CONFIG_TOKEN = "Configuration controller access token";
            AccessToken testValidToken = new(accessToken: DEFAULT_TOKEN, expiresOn: DateTimeOffset.MaxValue);
            if (expectManagedIdentityAccessToken)
            {
                if (isDefaultAzureCredential)
                {
                    Mock<DefaultAzureCredential> dacMock = new();
                    dacMock
                        .Setup(m => m.GetTokenAsync(It.IsAny<TokenRequestContext>(),
                            It.IsAny<System.Threading.CancellationToken>()))
                        .Returns(ValueTask.FromResult(testValidToken));
                    msSqlQueryExecutor.AzureCredential = dacMock.Object;
                }
                else
                {
                    await provider.Initialize(
                        provider.GetConfig().ToJson(),
                        graphQLSchema: null,
                        connectionString: connectionString,
                        accessToken: CONFIG_TOKEN,
                        replacementSettings: new());
                    msSqlQueryExecutor = new(provider, dbExceptionParser.Object, queryExecutorLogger.Object, httpContextAccessor.Object);
                }
            }

            using SqlConnection conn = new(connectionString);
            await msSqlQueryExecutor.SetManagedIdentityAccessTokenIfAnyAsync(conn, string.Empty);

            if (expectManagedIdentityAccessToken)
            {
                if (isDefaultAzureCredential)
                {
                    Assert.AreEqual(expected: DEFAULT_TOKEN, actual: conn.AccessToken);
                }
                else
                {
                    Assert.AreEqual(expected: CONFIG_TOKEN, actual: conn.AccessToken);
                }
            }
            else
            {
                Assert.AreEqual(expected: default, actual: conn.AccessToken);
            }
        }

        /// <summary>
        /// Test to validate that when a query successfully executes within the allowed number of retries, a result is returned
        /// and no further retries occur.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestRetryPolicyExhaustingMaxAttempts()
        {
            int maxRetries = 2;
            int maxAttempts = maxRetries + 1; // 1 represents the original attempt to execute the query in addition to retries.
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader)
            {
                IsLateConfigured = true
            };

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, null, null);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            queryExecutor.Setup(x => x.CreateConnection(
               It.IsAny<string>())).CallBase();

            // Mock the ExecuteQueryAgainstDbAsync to throw a transient exception.
            queryExecutor.Setup(x => x.ExecuteQueryAgainstDbAsync(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<HttpContext>(),
                provider.GetConfig().DefaultDataSourceName,
                It.IsAny<List<string>>()))
            .Throws(SqlTestHelper.CreateSqlException(ERRORCODE_SEMAPHORE_TIMEOUT));

            // Call the actual ExecuteQueryAsync method.
            queryExecutor.Setup(x => x.ExecuteQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<string>(),
                It.IsAny<HttpContext>(),
                It.IsAny<List<string>>())).CallBase();

            DataApiBuilderException ex = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(async () =>
            {
                await queryExecutor.Object.ExecuteQueryAsync<object>(
                    sqltext: string.Empty,
                    parameters: new Dictionary<string, DbConnectionParam>(),
                    dataReaderHandler: null,
                    dataSourceName: String.Empty,
                    httpContext: null,
                    args: null);
            });

            Assert.AreEqual(HttpStatusCode.InternalServerError, ex.StatusCode);

            // For each attempt logger is invoked once. Currently we have hardcoded the number of attempts.
            // Once we have number of retry attempts specified in config, we will make it dynamic.
            Assert.AreEqual(maxAttempts, queryExecutorLogger.Invocations.Count);
        }

        /// <summary>
        /// Test to validate that DbCommand parameters are correctly populated with the provided values and database types.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void Test_DbCommandParameter_PopulatedWithCorrectDbTypes()
        {
            // Setup mock configuration
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "Server =<>;Database=<>;", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            // Setup file system and loader for runtime configuration
            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader);

            // Setup necessary mocks and objects for MsSqlQueryExecutor
            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);

            // Instantiate the MsSqlQueryExecutor and Setup parameters for the query
            MsSqlQueryExecutor msSqlQueryExecutor = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object);
            IDictionary<string, DbConnectionParam> parameters = new Dictionary<string, DbConnectionParam>();
            parameters.Add("@param1", new DbConnectionParam("My Awesome book", DbType.AnsiString, SqlDbType.VarChar));
            parameters.Add("@param2", new DbConnectionParam("Ramen", DbType.String, SqlDbType.NVarChar));

            // Prepare the DbCommand
            DbCommand dbCommand = msSqlQueryExecutor.PrepareDbCommand(new SqlConnection(), "SELECT * FROM books where title='My Awesome book' and author='Ramen'", parameters, null, null);

            // Assert that the parameters are correctly populated with the provided values and database types.
            List<SqlParameter> parametersList = dbCommand.Parameters.OfType<SqlParameter>().ToList();
            Assert.AreEqual(parametersList[0].Value, "My Awesome book");
            Assert.AreEqual(parametersList[0].DbType, DbType.AnsiString);
            Assert.AreEqual(parametersList[0].SqlDbType, SqlDbType.VarChar);
            Assert.AreEqual(parametersList[1].Value, "Ramen");
            Assert.AreEqual(parametersList[1].DbType, DbType.String);
            Assert.AreEqual(parametersList[1].SqlDbType, SqlDbType.NVarChar);
        }

        /// <summary>
        /// Validates that a query successfully executes within two retries by checking that the SqlQueryExecutor logger
        /// was invoked the expected number of times.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestRetryPolicySuccessfullyExecutingQueryAfterNAttempts()
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader) { IsLateConfigured = true };
            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            EventHandler handler = null;
            IOboTokenProvider oboTokenProvider = null;
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, handler, oboTokenProvider);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            queryExecutor.Setup(x => x.CreateConnection(
               It.IsAny<string>())).CallBase();

            queryExecutor.Setup(x => x.PrepareDbCommand(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<HttpContext>(),
                It.IsAny<string>())).CallBase();

            // Mock the ExecuteQueryAgainstDbAsync to throw a transient exception.
            queryExecutor.SetupSequence(x => x.ExecuteQueryAgainstDbAsync(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<HttpContext>(),
                provider.GetConfig().DefaultDataSourceName,
                It.IsAny<List<string>>()))
            .Throws(SqlTestHelper.CreateSqlException(ERRORCODE_SEMAPHORE_TIMEOUT))
            .Throws(SqlTestHelper.CreateSqlException(ERRORCODE_SEMAPHORE_TIMEOUT))
            .CallBase();

            // Call the actual ExecuteQueryAsync method.
            queryExecutor.Setup(x => x.ExecuteQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<string>(),
                It.IsAny<HttpContext>(),
                It.IsAny<List<string>>())).CallBase();

            string sqltext = "SELECT * from books";

            await queryExecutor.Object.ExecuteQueryAsync<object>(
                    sqltext: sqltext,
                    dataSourceName: String.Empty,
                    parameters: new Dictionary<string, DbConnectionParam>(),
                    dataReaderHandler: null,
                    args: null);

            // The logger is invoked three (3) times, once for each of the following events:
            // The query fails on the first attempt (log event 1).
            // The query fails on the second attempt/first retry (log event 2).
            // The query succeeds on the third attempt/second retry (log event 3).
            Assert.AreEqual(3, queryExecutorLogger.Invocations.Count);
        }

        /// <summary>
        /// Test to validate that when a query is executed the httpcontext object is populated with the time it took to run the query.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestHttpContextIsPopulatedWithDbExecutionTime()
        {
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader)
            {
                IsLateConfigured = true
            };

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            HttpContext context = new DefaultHttpContext();
            httpContextAccessor.Setup(x => x.HttpContext).Returns(context);
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, null, null);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            // Call the actual ExecuteQueryAsync method.
            queryExecutor.Setup(x => x.ExecuteQueryAgainstDbAsync(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<HttpContext>(),
                It.IsAny<string>(),
                It.IsAny<List<string>>())).CallBase();

            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                await queryExecutor.Object.ExecuteQueryAgainstDbAsync<object>(
                    conn: null,
                    sqltext: string.Empty,
                    parameters: new Dictionary<string, DbConnectionParam>(),
                    dataReaderHandler: null,
                    dataSourceName: String.Empty,
                    httpContext: null,
                    args: null);
            }
            catch (Exception)
            {
                // as the SqlConnection object is a sealed class and can't be mocked, ignore any exceptions caused to bypass
            }

            stopwatch.Stop();

            Assert.IsTrue(context.Items.ContainsKey(TOTAL_DB_EXECUTION_TIME), "HttpContext object must contain the total db execution time after execution of a query");
            Assert.IsTrue(stopwatch.ElapsedMilliseconds >= (long)context.Items[TOTAL_DB_EXECUTION_TIME], "The execution time stored in http context must be valid.");
        }

        /// <summary>
        /// Test to validate whether we are adding an info message handler when adding the connection
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestInfoMessageHandlerIsAdded()
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader) { IsLateConfigured = true };
            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            EventHandler handler = null;
            IOboTokenProvider oboTokenProvider = null;
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, handler, oboTokenProvider);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            // Call the actual CreateConnection method.
            queryExecutor.Setup(x => x.CreateConnection(
                It.IsAny<string>())).CallBase();

            SqlConnection conn = queryExecutor.Object.CreateConnection(provider.GetConfig().DefaultDataSourceName);

            FieldInfo eventField = typeof(SqlConnection).GetField("InfoMessage", BindingFlags.NonPublic | BindingFlags.Instance);

            MulticastDelegate eventDelegate = (MulticastDelegate)eventField.GetValue(conn);

            Delegate[] handlers = eventDelegate.GetInvocationList();

            Assert.IsTrue(handlers.Length != 0);
        }

        /// <summary>
        /// A database error that SqlClient hides behind HasRows (no row is ever returned) must surface
        /// as an exception instead of an empty result. A genuinely empty result must still return null.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        [DataRow(true, DisplayName = "Error surfaced when advancing the reader")]
        [DataRow(false, DisplayName = "Genuinely empty result returns null")]
        public async Task TestGetJsonResultAsyncSurfacesErrorHiddenByHasRows(bool readerFails)
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            RuntimeConfigProvider provider = new(new FileSystemRuntimeConfigLoader(new FileSystem())) { IsLateConfigured = true };
            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            MsSqlQueryExecutor queryExecutor = new(
                provider,
                new StubDbExceptionParser(provider),
                queryExecutorLogger.Object,
                httpContextAccessor.Object,
                handler: null,
                oboTokenProvider: null);

            DbException dbException = new Mock<DbException>().Object;
            Mock<DbDataReader> reader = new();
            reader.Setup(r => r.HasRows).Returns(false);
            if (readerFails)
            {
                reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ThrowsAsync(dbException);
            }
            else
            {
                reader.Setup(r => r.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
            }

            if (readerFails)
            {
                DataApiBuilderException ex = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(
                    () => queryExecutor.GetJsonResultAsync<System.Text.Json.JsonDocument>(reader.Object));
                Assert.AreEqual(HttpStatusCode.InternalServerError, ex.StatusCode);
                Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DatabaseOperationFailed, ex.SubStatusCode);

                // The original database exception must be logged at error level.
                queryExecutorLogger.Verify(
                    l => l.Log(
                        LogLevel.Error,
                        It.IsAny<EventId>(),
                        It.IsAny<It.IsAnyType>(),
                        dbException,
                        It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                    Times.Once);
            }
            else
            {
                Assert.IsNull(await queryExecutor.GetJsonResultAsync<System.Text.Json.JsonDocument>(reader.Object));
                queryExecutorLogger.Verify(
                    l => l.Log(
                        LogLevel.Error,
                        It.IsAny<EventId>(),
                        It.IsAny<It.IsAnyType>(),
                        It.IsAny<Exception>(),
                        It.IsAny<Func<It.IsAnyType, Exception, string>>()),
                    Times.Never);
            }
        }

        private class StubDbExceptionParser : DbExceptionParser
        {
            public StubDbExceptionParser(RuntimeConfigProvider provider) : base(provider) { }

            public override bool IsTransientException(DbException e) => false;

            public override HttpStatusCode GetHttpStatusCodeForException(DbException e) => HttpStatusCode.InternalServerError;
        }

        /// <summary>
        /// Test to validate that when a query is executed the httpcontext object is updated with time correctly when multiple threads are accessing it.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestToValidateLockingOfHttpContextObjectDuringCalcuationOfDbExecutionTime()
        {
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader)
            {
                IsLateConfigured = true
            };

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            HttpContext context = new DefaultHttpContext();
            httpContextAccessor.Setup(x => x.HttpContext).Returns(context);
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            MsSqlQueryExecutor queryExecutor = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, null);

            long timeToAdd = 50L;
            int threadCount = 10;  // Simulate multiple threads
            Task[] tasks = new Task[threadCount];

            // Act
            for (int i = 0; i < threadCount; i++)
            {
                tasks[i] = Task.Run(() =>
                {
                    queryExecutor.AddDbExecutionTimeToMiddlewareContext(timeToAdd);
                });
            }

            Task.WaitAll(tasks);

            // Assert
            Assert.IsTrue(context.Items.ContainsKey("TotalDbExecutionTime"), "HttpContext object must contain the total db execution time after execution of a query");

            Assert.AreEqual(50L * threadCount, context.Items["TotalDbExecutionTime"], "With 10 threads adding 50 to the total db execution time, context.items[TotalDbExecutionTime] must be 500");
        }

        /// <summary>
        /// Validates streaming logic for QueryExecutor
        /// In this test the DbDataReader.GetChars method is mocked to return 1024*1024 bytes (1MB) of data.
        /// Max available size is set to 5 MB.
        /// Based on number of loops, the data read will be 1MB * readDataLoops.Exception should be thrown in test cases where we go above 5MB.
        /// This will be in cases where readDataLoops > 5.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        [DataRow(4, false,
            DisplayName = "Max available size is set to 5MB.4 data read loop iterations * 1MB -> should successfully read 4MB because max-db-response-size-mb is 4MB")]
        [DataRow(5, false,
            DisplayName = "Max available size is set to 5MB.5 data read loop iterations * 1MB -> should successfully read 5MB because max-db-response-size-mb is 5MB")]
        [DataRow(6, true,
            DisplayName = "Max available size is set to 5MB.6 data read loop iterations * 1MB -> Fails to read 6MB because max-db-response-size-mb is 5MB")]
        public void ValidateStreamingLogicAsync(int readDataLoops, bool exceptionExpected)
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, "", Options: null),
                Runtime: new(
                        Rest: new(),
                        GraphQL: new(),
                        Mcp: new(),
                        Host: new(Cors: null, Authentication: null, MaxResponseSizeMB: 5)
                    ),
                Entities: new(new Dictionary<string, Entity>()));

            RuntimeConfigProvider runtimeConfigProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(runtimeConfig);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            // Instantiate the MsSqlQueryExecutor and Setup parameters for the query
            MsSqlQueryExecutor msSqlQueryExecutor = new(runtimeConfigProvider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object);

            try
            {
                Mock<DbDataReader> dbDataReader = new();
                dbDataReader.Setup(d => d.HasRows).Returns(true);
                dbDataReader.Setup(x => x.GetChars(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<char[]>(), It.IsAny<int>(), It.IsAny<int>())).Returns(1024 * 1024);
                int availableSize = (int)runtimeConfig.MaxResponseSizeMB() * 1024 * 1024;
                for (int i = 0; i < readDataLoops; i++)
                {
                    availableSize -= msSqlQueryExecutor.StreamCharData(
                        dbDataReader: dbDataReader.Object, availableSize: availableSize, resultJsonString: new(), ordinal: 0);
                }

            }
            catch (DataApiBuilderException ex)
            {
                Assert.IsTrue(exceptionExpected);
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, ex.StatusCode);
                Assert.AreEqual("The JSON result size exceeds max result size of 5MB. Please use pagination to reduce size of result.", ex.Message);
            }
        }

        /// <summary>
        /// Validates streaming logic for QueryExecutor
        /// In this test the streaming logic for stored procedures is tested.
        /// The test tries to validate the streaming across different column types (Byte, string, int etc)
        /// Max available size is set to 4 MB, getChars and getBytes are moqed to return 1MB per read.
        /// Exception should be thrown in test cases where we go above 4MB.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        [DataRow(4, false,
            DisplayName = "Max available size is set to 4MB.4 data read loop iterations, 4 columns of size 1MB -> should successfully read because max-db-response-size-mb is 4MB")]
        [DataRow(5, true,
            DisplayName = "Max available size is set to 4MB.5 data read loop iterations, 4 columns of size 1MB and one int read of 4 bytes -> Fails to read because max-db-response-size-mb is 4MB")]
        public void ValidateStreamingLogicForStoredProcedures(int readDataLoops, bool exceptionExpected)
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            string[] columnNames = { "NVarcharStringColumn1", "VarCharStringColumn2", "ImageByteColumn", "ImageByteColumn2", "IntColumn" };
            // 1MB -> 1024*1024 bytes, an int is 4 bytes
            int[] columnSizeBytes = { 1024 * 1024, 1024 * 1024, 1024 * 1024, 1024 * 1024, 4 };

            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, "", Options: null),
                Runtime: new(
                        Rest: new(),
                        GraphQL: new(),
                        Mcp: new(),
                        Host: new(Cors: null, Authentication: null, MaxResponseSizeMB: 4)
                    ),
                Entities: new(new Dictionary<string, Entity>()));

            RuntimeConfigProvider runtimeConfigProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(runtimeConfig);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            // Instantiate the MsSqlQueryExecutor and Setup parameters for the query
            MsSqlQueryExecutor msSqlQueryExecutor = new(runtimeConfigProvider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object);

            try
            {
                // Test for general queries and mutations
                Mock<DbDataReader> dbDataReader = new();
                dbDataReader.Setup(d => d.HasRows).Returns(true);
                dbDataReader.Setup(x => x.GetChars(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<char[]>(), It.IsAny<int>(), It.IsAny<int>())).Returns(1024 * 1024);
                dbDataReader.Setup(x => x.GetBytes(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<byte[]>(), It.IsAny<int>(), It.IsAny<int>())).Returns(1024 * 1024);
                dbDataReader.Setup(x => x.GetFieldType(0)).Returns(typeof(string));
                dbDataReader.Setup(x => x.GetFieldType(1)).Returns(typeof(string));
                dbDataReader.Setup(x => x.GetFieldType(2)).Returns(typeof(byte[]));
                dbDataReader.Setup(x => x.GetFieldType(3)).Returns(typeof(byte[]));
                dbDataReader.Setup(x => x.GetFieldType(4)).Returns(typeof(int));
                int availableSizeBytes = runtimeConfig.MaxResponseSizeMB() * 1024 * 1024;
                DbResultSetRow dbResultSetRow = new();
                for (int i = 0; i < readDataLoops; i++)
                {
                    availableSizeBytes -= msSqlQueryExecutor.StreamDataIntoDbResultSetRow(
                        dbDataReader.Object, dbResultSetRow, columnName: columnNames[i],
                        columnSize: columnSizeBytes[i], ordinal: i, availableBytes: availableSizeBytes);
                    Assert.IsTrue(dbResultSetRow.Columns.ContainsKey(columnNames[i]), $"Column {columnNames[i]} should be successfully read and added to DbResultRow while streaming.");
                }
            }
            catch (DataApiBuilderException ex)
            {
                Assert.IsTrue(exceptionExpected);
                Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, ex.StatusCode);
                Assert.AreEqual("The JSON result size exceeds max result size of 4MB. Please use pagination to reduce size of result.", ex.Message);
            }
        }

        /// <summary>
        /// Makes sure the stream logic handles cells with empty strings correctly.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        public void ValidateStreamingLogicForEmptyCellsAsync()
        {
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);
            FileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, "", Options: null),
                Runtime: new(
                        Rest: new(),
                        GraphQL: new(),
                        Mcp: new(),
                        Host: new(Cors: null, Authentication: null, MaxResponseSizeMB: 5)
                    ),
                Entities: new(new Dictionary<string, Entity>()));

            RuntimeConfigProvider runtimeConfigProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(runtimeConfig);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            // Instantiate the MsSqlQueryExecutor and Setup parameters for the query
            MsSqlQueryExecutor msSqlQueryExecutor = new(runtimeConfigProvider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object);

            Mock<DbDataReader> dbDataReader = new();
            dbDataReader.Setup(d => d.HasRows).Returns(true);

            // Make sure GetChars returns 0 when buffer is null
            dbDataReader.Setup(x => x.GetChars(It.IsAny<int>(), It.IsAny<long>(), null, It.IsAny<int>(), It.IsAny<int>())).Returns(0);

            // Make sure available size is set to > 0
            int availableSize = (int)runtimeConfig.MaxResponseSizeMB() * 1024 * 1024;

            // Stream char data should not return an exception
            availableSize -= msSqlQueryExecutor.StreamCharData(
                dbDataReader: dbDataReader.Object, availableSize: availableSize, resultJsonString: new(), ordinal: 0);

            Assert.AreEqual(availableSize, (int)runtimeConfig.MaxResponseSizeMB() * 1024 * 1024);
        }

        #region Per-User Connection Pooling Tests

        /// <summary>
        /// Creates MsSqlQueryExecutor with the specified configuration for per-user connection pooling tests.
        /// </summary>
        /// <param name="connectionString">The connection string to use.</param>
        /// <param name="enableObo">Whether to enable user-delegated-auth (OBO).</param>
        /// <param name="httpContextAccessor">The HttpContextAccessor mock to use.</param>
        /// <returns>A tuple containing the query executor and runtime config provider.</returns>
        private static (MsSqlQueryExecutor QueryExecutor, RuntimeConfigProvider Provider) CreateQueryExecutorForPoolingTest(
            string connectionString,
            bool enableObo,
            Mock<IHttpContextAccessor> httpContextAccessor,
            IOboTokenProvider? oboTokenProvider = null)
        {
            DataSource dataSource = new(
                DatabaseType: DatabaseType.MSSQL,
                ConnectionString: connectionString,
                Options: null)
            {
                UserDelegatedAuth = enableObo
                    ? new UserDelegatedAuthOptions(
                        Enabled: true,
                        Provider: "EntraId",
                        DatabaseAudience: "https://database.windows.net")
                    : null
            };

            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: dataSource,
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);

            MsSqlQueryExecutor queryExecutor = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, oboTokenProvider: oboTokenProvider);
            return (queryExecutor, provider);
        }

        /// <summary>
        /// Creates an HttpContextAccessor mock with the specified user claims.
        /// </summary>
        /// <param name="issuer">The issuer claim value, or empty string for no context.</param>
        /// <param name="objectId">The oid claim value, or empty string for no context.</param>
        /// <returns>A configured HttpContextAccessor mock.</returns>
        private static Mock<IHttpContextAccessor> CreateHttpContextAccessorWithClaims(string issuer, string objectId)
        {
            Mock<IHttpContextAccessor> httpContextAccessor = new();

            if (string.IsNullOrEmpty(issuer) && string.IsNullOrEmpty(objectId))
            {
                httpContextAccessor.Setup(x => x.HttpContext).Returns(value: null);
            }
            else
            {
                DefaultHttpContext context = new();
                System.Security.Claims.ClaimsIdentity identity = new("TestAuth");
                if (!string.IsNullOrEmpty(issuer))
                {
                    identity.AddClaim(new System.Security.Claims.Claim("iss", issuer));
                }

                if (!string.IsNullOrEmpty(objectId))
                {
                    identity.AddClaim(new System.Security.Claims.Claim("oid", objectId));
                }

                context.User = new System.Security.Claims.ClaimsPrincipal(identity);
                httpContextAccessor.Setup(x => x.HttpContext).Returns(context);
            }

            return httpContextAccessor;
        }

        /// <summary>
        /// Test that the Pooling property from the connection string is never modified by DAB,
        /// regardless of whether OBO is enabled or disabled. If Pooling=true, it stays true.
        /// If Pooling=false, it stays false. DAB respects the user's explicit configuration.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        [DataRow(true, true, DisplayName = "OBO enabled, Pooling=true stays true")]
        [DataRow(true, false, DisplayName = "OBO enabled, Pooling=false stays false")]
        [DataRow(false, true, DisplayName = "OBO disabled, Pooling=true stays true")]
        [DataRow(false, false, DisplayName = "OBO disabled, Pooling=false stays false")]
        public void TestPoolingPropertyIsNeverModified(bool enableObo, bool poolingValue)
        {
            // Arrange
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            string connectionString = $"Server=localhost;Database=test;Pooling={poolingValue};";

            // Act
            (MsSqlQueryExecutor queryExecutor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: connectionString,
                enableObo: enableObo,
                httpContextAccessor: httpContextAccessor);

            SqlConnectionStringBuilder connBuilder = new(
                queryExecutor.ConnectionStringBuilders[provider.GetConfig().DefaultDataSourceName].ConnectionString);

            // Assert - Pooling property should be unchanged from the original connection string
            Assert.AreEqual(poolingValue, connBuilder.Pooling,
                $"Pooling={poolingValue} should remain unchanged when OBO is {(enableObo ? "enabled" : "disabled")}");
        }

        /// <summary>
        /// Test that when OBO is enabled and user claims are present, CreateConnection returns
        /// a connection string with a user-specific Application Name containing the pool hash.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestOboWithUserClaims_ConnectionStringHasUserSpecificAppName()
        {
            // Arrange & Act
            Mock<IHttpContextAccessor> httpContextAccessor = CreateHttpContextAccessorWithClaims(
                issuer: "https://login.microsoftonline.com/tenant-id/v2.0",
                objectId: "user-object-id-12345");

            (MsSqlQueryExecutor queryExecutor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: "Server=localhost;Database=test;Application Name=TestApp;",
                enableObo: true,
                httpContextAccessor: httpContextAccessor);

            SqlConnection conn = queryExecutor.CreateConnection(provider.GetConfig().DefaultDataSourceName);
            SqlConnectionStringBuilder connBuilder = new(conn.ConnectionString);

            // Assert - Application Name should have hash prefix followed by the base name
            // Format: {hash}|{user-custom-appname}
            // Hash is 16 bytes truncated SHA256, Base64-encoded to ~22 chars (16 bytes * 4/3 = 21.3)
            // Hash is placed first to ensure it's never truncated if app name exceeds 128 chars
            Assert.IsTrue(connBuilder.ApplicationName.Contains("|"),
                $"Application Name should contain '|' separator but was '{connBuilder.ApplicationName}'");
            Assert.IsTrue(connBuilder.ApplicationName.Contains("TestApp"),
                $"Application Name should contain 'TestApp' but was '{connBuilder.ApplicationName}'");
            // Hash should be at the start (before the | separator)
            // 16 bytes Base64-encoded (without padding) = ~22 characters
            string hashPart = connBuilder.ApplicationName.Split('|')[0];
            Assert.IsTrue(hashPart.Length >= 20 && hashPart.Length <= 25,
                $"Hash prefix should be ~22 chars (16 bytes Base64) but was {hashPart.Length} chars: '{hashPart}'");
            Assert.IsTrue(connBuilder.Pooling, "Pooling should be enabled");
        }

        /// <summary>
        /// Test that when the base Application Name + hash prefix exceeds 128 characters,
        /// the base app name is truncated (not the hash) to fit within SQL Server's limit.
        /// This verifies the hash-first format ensures pool isolation even with long app names.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestOboWithLongAppName_TruncatesToFitWithinLimit()
        {
            // Arrange - Create an Application Name that would exceed 128 chars when hash is added
            // Hash prefix is ~22 chars + "|" = 23 chars, so base app name of 120 chars would exceed limit
            string longAppName = new('A', 120); // 120 chars, plus 23 for hash = 143 total

            Mock<IHttpContextAccessor> httpContextAccessor = CreateHttpContextAccessorWithClaims(
                issuer: "https://login.microsoftonline.com/tenant-id/v2.0",
                objectId: "user-object-id-12345");

            (MsSqlQueryExecutor queryExecutor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: $"Server=localhost;Database=test;Application Name={longAppName};",
                enableObo: true,
                httpContextAccessor: httpContextAccessor);

            // Act
            SqlConnection conn = queryExecutor.CreateConnection(provider.GetConfig().DefaultDataSourceName);
            SqlConnectionStringBuilder connBuilder = new(conn.ConnectionString);

            // Assert - Application Name should be truncated to 128 chars max
            Assert.IsTrue(connBuilder.ApplicationName.Length <= 128,
                $"Application Name should be <= 128 chars but was {connBuilder.ApplicationName.Length} chars");

            // Hash should still be at the start and complete (not truncated)
            string[] parts = connBuilder.ApplicationName.Split('|');
            Assert.AreEqual(2, parts.Length, "Application Name should have exactly one '|' separator");

            string hashPart = parts[0];
            Assert.IsTrue(hashPart.Length >= 20 && hashPart.Length <= 25,
                $"Hash prefix should be ~22 chars (16 bytes Base64) but was {hashPart.Length} chars: '{hashPart}'");

            // The base app name should be truncated, not the hash
            string truncatedAppName = parts[1];
            Assert.IsTrue(truncatedAppName.Length < longAppName.Length,
                $"Base app name should be truncated from {longAppName.Length} chars but was {truncatedAppName.Length} chars");
            Assert.IsTrue(truncatedAppName.All(c => c == 'A'),
                "Truncated app name should contain only the original characters (no corruption)");
        }

        /// <summary>
        /// Test that different users get different pool hashes (different Application Names).
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestObo_DifferentUsersGetDifferentPoolHashes()
        {
            // Arrange & Act - User 1
            Mock<IHttpContextAccessor> httpContextAccessor1 = CreateHttpContextAccessorWithClaims(
                issuer: "https://login.microsoftonline.com/tenant-id/v2.0",
                objectId: "user1-oid-aaaa");

            (MsSqlQueryExecutor queryExecutor1, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: "Server=localhost;Database=test;Application Name=DAB;",
                enableObo: true,
                httpContextAccessor: httpContextAccessor1);

            SqlConnection conn1 = queryExecutor1.CreateConnection(provider.GetConfig().DefaultDataSourceName);
            SqlConnectionStringBuilder connBuilder1 = new(conn1.ConnectionString);

            // Arrange & Act - User 2
            Mock<IHttpContextAccessor> httpContextAccessor2 = CreateHttpContextAccessorWithClaims(
                issuer: "https://login.microsoftonline.com/tenant-id/v2.0",
                objectId: "user2-oid-bbbb");

            (MsSqlQueryExecutor queryExecutor2, RuntimeConfigProvider provider2) = CreateQueryExecutorForPoolingTest(
                connectionString: "Server=localhost;Database=test;Application Name=DAB;",
                enableObo: true,
                httpContextAccessor: httpContextAccessor2);

            SqlConnection conn2 = queryExecutor2.CreateConnection(provider2.GetConfig().DefaultDataSourceName);
            SqlConnectionStringBuilder connBuilder2 = new(conn2.ConnectionString);

            // Assert - both should have hash prefix and different hashes
            // Format: {hash}|{appname} - hash is first to prevent truncation
            Assert.IsTrue(connBuilder1.ApplicationName.Contains("|"), "User 1 should have hash prefix");
            Assert.IsTrue(connBuilder2.ApplicationName.Contains("|"), "User 2 should have hash prefix");
            Assert.AreNotEqual(connBuilder1.ApplicationName, connBuilder2.ApplicationName,
                "Different users should have different Application Names (different pool hashes)");
        }

        /// <summary>
        /// Test that when no user context is present (e.g., startup), connection string uses base Application Name.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void TestOboNoUserContext_UsesBaseConnectionString()
        {
            // Arrange & Act
            Mock<IHttpContextAccessor> httpContextAccessor = CreateHttpContextAccessorWithClaims(issuer: string.Empty, objectId: string.Empty);

            (MsSqlQueryExecutor queryExecutor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: "Server=localhost;Database=test;Application Name=BaseApp;",
                enableObo: true,
                httpContextAccessor: httpContextAccessor);

            SqlConnection conn = queryExecutor.CreateConnection(provider.GetConfig().DefaultDataSourceName);
            SqlConnectionStringBuilder connBuilder = new(conn.ConnectionString);

            // Assert - without user context, should use base Application Name (no hash prefix)
            // Note: The actual format includes version suffix, e.g., "BaseApp,dab_oss_2.0.0"
            Assert.IsTrue(connBuilder.ApplicationName.StartsWith("BaseApp"),
                $"Without user context, Application Name should start with 'BaseApp' but was '{connBuilder.ApplicationName}'");
            // When no user context, the app name should NOT have the hash prefix pattern
            // (hash prefix is 16 bytes Base64-encoded = ~22 chars, followed by |)
            string[] parts = connBuilder.ApplicationName.Split('|');
            bool hasHashPrefix = parts.Length > 1 && parts[0].Length >= 20 && parts[0].Length <= 25;
            Assert.IsFalse(hasHashPrefix,
                $"Without user context, Application Name should not have hash prefix but was '{connBuilder.ApplicationName}'");
        }

        /// <summary>
        /// Test that when OBO is enabled and a user is authenticated but missing required claims
        /// (iss or oid/sub), CreateConnection throws DataApiBuilderException with OboAuthenticationFailure.
        /// This fail-safe behavior prevents cross-user connection pool contamination.
        /// </summary>
        [DataTestMethod, TestCategory(TestCategory.MSSQL)]
        [DataRow("https://login.microsoftonline.com/tenant/v2.0", null, "oid/sub",
            DisplayName = "Authenticated user with iss but missing oid/sub throws OboAuthenticationFailure")]
        [DataRow(null, "user-object-id", "iss",
            DisplayName = "Authenticated user with oid but missing iss throws OboAuthenticationFailure")]
        [DataRow(null, null, "iss and oid/sub",
            DisplayName = "Authenticated user with no claims throws OboAuthenticationFailure")]
        public void TestOboEnabled_AuthenticatedUserMissingClaims_ThrowsException(
            string issuer,
            string objectId,
            string missingClaimDescription)
        {
            // Arrange - Create an authenticated HttpContext with incomplete claims
            Mock<IHttpContextAccessor> httpContextAccessor = CreateHttpContextAccessorWithAuthenticatedUserMissingClaims(
                issuer: issuer,
                objectId: objectId);

            (MsSqlQueryExecutor queryExecutor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                connectionString: "Server=localhost;Database=test;Application Name=TestApp;",
                enableObo: true,
                httpContextAccessor: httpContextAccessor);

            // Act & Assert - CreateConnection should throw DataApiBuilderException
            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
            {
                queryExecutor.CreateConnection(provider.GetConfig().DefaultDataSourceName);
            });

            Assert.AreEqual(HttpStatusCode.Unauthorized, exception.StatusCode,
                $"Expected Unauthorized status code when missing {missingClaimDescription}");
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.OboAuthenticationFailure, exception.SubStatusCode,
                $"Expected OboAuthenticationFailure sub-status code when missing {missingClaimDescription}");
            Assert.IsTrue(exception.Message.Contains("iss") && exception.Message.Contains("oid"),
                $"Exception message should mention required claims. Actual: {exception.Message}");
        }

        /// <summary>
        /// Creates an HttpContextAccessor mock with an authenticated user that has incomplete claims.
        /// Used to test fail-safe behavior when OBO is enabled but required claims are missing.
        /// </summary>
        /// <param name="issuer">The issuer claim value, or null to omit.</param>
        /// <param name="objectId">The oid claim value, or null to omit.</param>
        /// <returns>A configured HttpContextAccessor mock with authenticated user.</returns>
        private static Mock<IHttpContextAccessor> CreateHttpContextAccessorWithAuthenticatedUserMissingClaims(
            string issuer,
            string objectId)
        {
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DefaultHttpContext context = new();

            // Create an authenticated identity (passing authenticationType makes IsAuthenticated = true)
            System.Security.Claims.ClaimsIdentity identity = new("TestAuth");

            // Only add claims if they are provided (non-null)
            if (!string.IsNullOrEmpty(issuer))
            {
                identity.AddClaim(new System.Security.Claims.Claim("iss", issuer));
            }

            if (!string.IsNullOrEmpty(objectId))
            {
                identity.AddClaim(new System.Security.Claims.Claim("oid", objectId));
            }

            context.User = new System.Security.Claims.ClaimsPrincipal(identity);
            httpContextAccessor.Setup(x => x.HttpContext).Returns(context);

            return httpContextAccessor;
        }

        [TestMethod]
        public void AddStatementId_NoHttpContextReturns()
        {
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(value: null);
            (MsSqlQueryExecutor executor, _) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);

            InvokeAddStatementId(executor, "id-1");
        }

        [TestMethod]
        public void AddStatementId_AddsThenAppendsValues()
        {
            DefaultHttpContext context = new();
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            (MsSqlQueryExecutor executor, _) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);

            InvokeAddStatementId(executor, "id-1");
            InvokeAddStatementId(executor, "id-2");

            Assert.AreEqual("id-1;id-2", context.Items["QueryIdentifyingIds"]);
        }

        [TestMethod]
        public void AddStatementId_NonStringExistingValueIsPreserved()
        {
            DefaultHttpContext context = new();
            context.Items["QueryIdentifyingIds"] = 42;
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            (MsSqlQueryExecutor executor, _) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);

            InvokeAddStatementId(executor, "id-2");

            Assert.AreEqual(42, context.Items["QueryIdentifyingIds"]);
        }

        private static void InvokeAddStatementId(MsSqlQueryExecutor executor, string statementId) =>
            typeof(MsSqlQueryExecutor).GetMethod(
                "AddStatementIDToMiddlewareContext",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(executor, new object[] { statementId });

        private static void InvokeInfoMessageHandler(SqlConnection connection, int errorNumber, string message)
        {
            SqlException exception = SqlTestHelper.CreateSqlException(errorNumber, message);
            ConstructorInfo constructor = typeof(SqlInfoMessageEventArgs)
                .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            ParameterInfo parameter = constructor.GetParameters().Single();
            object constructorArgument = parameter.ParameterType == typeof(SqlException)
                ? exception
                : exception.Errors;
            SqlInfoMessageEventArgs eventArgs = (SqlInfoMessageEventArgs)constructor.Invoke(new[] { constructorArgument });

            SqlInfoMessageEventHandler? handler = GetInstanceFields(typeof(SqlConnection))
                .Where(field => typeof(Delegate).IsAssignableFrom(field.FieldType))
                .Select(field => field.GetValue(connection))
                .OfType<SqlInfoMessageEventHandler>()
                .FirstOrDefault();

            Assert.IsNotNull(handler, "The SqlConnection InfoMessage handler was not registered.");
            handler(connection, eventArgs);
        }

        private static IEnumerable<FieldInfo> GetInstanceFields(Type type)
        {
            for (Type? current = type; current is not null; current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    yield return field;
                }
            }
        }

        [TestMethod]
        public void CreateConnection_MissingDataSourceThrows()
        {
            Mock<IHttpContextAccessor> accessor = new();
            (MsSqlQueryExecutor executor, _) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                executor.CreateConnection("missing"));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DataSourceNotFound, exception.SubStatusCode);
        }

        [TestMethod]
        public void CreateConnection_InfoMessageHandlerCapturesKnownCodeAndHandlesContextFailure()
        {
            DefaultHttpContext context = new();
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            (MsSqlQueryExecutor executor, RuntimeConfigProvider provider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);
            using SqlConnection connection = executor.CreateConnection(provider.GetConfig().DefaultDataSourceName);

            InvokeInfoMessageHandler(connection, 15806, "statement-id");

            Assert.IsTrue(context.Items.ContainsKey("QueryIdentifyingIds"));

            Mock<HttpContext> failingContext = new();
            failingContext.SetupGet(x => x.Items).Throws(new InvalidOperationException("Unavailable items collection."));
            accessor.Setup(x => x.HttpContext).Returns(failingContext.Object);

            InvokeInfoMessageHandler(connection, 15806, "second-statement-id");
        }

        [TestMethod]
        public async Task SetManagedIdentityAccessToken_OboBearerTokenSetsConnectionToken()
        {
            DefaultHttpContext context = new();
            context.Request.Headers.Authorization = "Bearer incoming-token";
            context.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test"));
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            Mock<IOboTokenProvider> tokenProvider = new();
            tokenProvider.Setup(x => x.GetAccessTokenOnBehalfOfAsync(
                    context.User, "incoming-token", "https://database.windows.net"))
                .ReturnsAsync("database-token");
            (MsSqlQueryExecutor executor, RuntimeConfigProvider configProvider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", true, accessor, tokenProvider.Object);
            using SqlConnection connection = new();

            await executor.SetManagedIdentityAccessTokenIfAnyAsync(
                connection, configProvider.GetConfig().DefaultDataSourceName);

            Assert.AreEqual("database-token", connection.AccessToken);
        }

        [DataTestMethod]
        [DataRow("", DisplayName = "Missing Authorization header")]
        [DataRow("Basic credentials", DisplayName = "Non-Bearer Authorization header")]
        public async Task SetManagedIdentityAccessToken_OboMissingBearerTokenThrows(string authorization)
        {
            DefaultHttpContext context = new();
            context.Request.Headers.Authorization = authorization;
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            (MsSqlQueryExecutor executor, RuntimeConfigProvider configProvider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", true, accessor, Mock.Of<IOboTokenProvider>());
            using SqlConnection connection = new();

            DataApiBuilderException exception = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(() =>
                executor.SetManagedIdentityAccessTokenIfAnyAsync(
                    connection, configProvider.GetConfig().DefaultDataSourceName));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.OboAuthenticationFailure, exception.SubStatusCode);
        }

        [TestMethod]
        public async Task SetManagedIdentityAccessToken_OboWithoutTokenProviderThrows()
        {
            DefaultHttpContext context = new();
            context.Request.Headers.Authorization = "Bearer incoming-token";
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(context);
            (MsSqlQueryExecutor executor, RuntimeConfigProvider configProvider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", true, accessor);
            using SqlConnection connection = new();

            DataApiBuilderException exception = await Assert.ThrowsExceptionAsync<DataApiBuilderException>(() =>
                executor.SetManagedIdentityAccessTokenIfAnyAsync(
                    connection, configProvider.GetConfig().DefaultDataSourceName));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.OboAuthenticationFailure, exception.SubStatusCode);
        }

        [TestMethod]
        public async Task SetManagedIdentityAccessToken_OboWithoutHttpContextUsesConfiguredAuthentication()
        {
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(value: null);
            (MsSqlQueryExecutor executor, RuntimeConfigProvider configProvider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;User ID=user;Password=password;", true, accessor, Mock.Of<IOboTokenProvider>());
            using SqlConnection connection = new();

            await executor.SetManagedIdentityAccessTokenIfAnyAsync(
                connection, configProvider.GetConfig().DefaultDataSourceName);

            Assert.IsNull(connection.AccessToken);
        }

        [TestMethod]
        public async Task SetManagedIdentityAccessToken_UnavailableDefaultCredentialIsIgnored()
        {
            Mock<IHttpContextAccessor> accessor = new();
            accessor.Setup(x => x.HttpContext).Returns(value: null);
            (MsSqlQueryExecutor executor, RuntimeConfigProvider configProvider) = CreateQueryExecutorForPoolingTest(
                "Server=localhost;Database=test;", false, accessor);
            Mock<DefaultAzureCredential> credential = new();
            credential
                .Setup(x => x.GetTokenAsync(It.IsAny<TokenRequestContext>(), It.IsAny<CancellationToken>()))
                .Returns(ValueTask.FromException<AccessToken>(new CredentialUnavailableException("Credential unavailable.")));
            executor.AzureCredential = credential.Object;
            using SqlConnection connection = new();

            await executor.SetManagedIdentityAccessTokenIfAnyAsync(
                connection, configProvider.GetConfig().DefaultDataSourceName);

            Assert.IsNull(connection.AccessToken);
        }

        #endregion

        [DataTestMethod]
        [DataRow(true, DisplayName = "RequestAborted cancels an explicitly cancellable query")]
        [DataRow(false, DisplayName = "The explicit token cancels a query with RequestAborted")]
        public async Task ExecuteQueryAsync_WithExplicitAndRequestTokens_ObservesEitherCancellation(
            bool cancelRequest)
        {
            RuntimeConfig mockConfig = new(
                Schema: string.Empty,
                DataSource: new(DatabaseType.MSSQL, string.Empty, new()),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null)),
                Entities: new(new Dictionary<string, Entity>()));
            MockFileSystem fileSystem = new();
            fileSystem.AddFile(
                FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME,
                new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader) { IsLateConfigured = true };
            Mock<ILogger<IQueryExecutor>> logger = new();
            DefaultHttpContext context = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            httpContextAccessor.Setup(accessor => accessor.HttpContext).Returns(context);
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            Mock<MsSqlQueryExecutor> queryExecutor = new(
                provider,
                dbExceptionParser,
                logger.Object,
                httpContextAccessor.Object,
                null,
                null)
            {
                CallBase = true
            };
            queryExecutor
                .Setup(executor => executor.CreateConnection(It.IsAny<string>()))
                .Returns(new SqlConnection());
            queryExecutor
                .Setup(executor => executor.SetManagedIdentityAccessTokenIfAnyAsync(
                    It.IsAny<DbConnection>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            CancellationToken observedToken = default;
            TaskCompletionSource executionEntered = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            queryExecutor
                .Setup(executor => executor.ExecuteQueryAgainstDbAsync<object>(
                    It.IsAny<SqlConnection>(),
                    It.IsAny<string>(),
                    It.IsAny<IDictionary<string, DbConnectionParam>>(),
                    It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                    It.IsAny<HttpContext>(),
                    It.IsAny<string>(),
                    It.IsAny<List<string>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(
                    (SqlConnection connection,
                     string sql,
                     IDictionary<string, DbConnectionParam> parameters,
                     Func<DbDataReader, List<string>, Task<object>> handler,
                     HttpContext requestContext,
                     string dataSourceName,
                     List<string> arguments,
                     CancellationToken token) =>
                    {
                        observedToken = token;
                        executionEntered.TrySetResult();
                        return WaitUntilCanceledAsync(token);
                    });

            using CancellationTokenSource explicitCancellation = new();
            using CancellationTokenSource requestCancellation = new();
            context.RequestAborted = requestCancellation.Token;
            Task<object?> queryTask = queryExecutor.Object.ExecuteQueryAsync<object>(
                sqltext: string.Empty,
                parameters: new Dictionary<string, DbConnectionParam>(),
                dataReaderHandler: null,
                dataSourceName: provider.GetConfig().DefaultDataSourceName,
                cancellationToken: explicitCancellation.Token,
                httpContext: context,
                args: null);

            try
            {
                await executionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (cancelRequest)
                {
                    requestCancellation.Cancel();
                }
                else
                {
                    explicitCancellation.Cancel();
                }

                try
                {
                    await queryTask.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Fail("Expected linked query cancellation.");
                }
                catch (OperationCanceledException)
                {
                    // Expected from either linked source.
                }

                Assert.IsTrue(observedToken.IsCancellationRequested);
                Assert.AreEqual(cancelRequest, requestCancellation.IsCancellationRequested);
                Assert.AreEqual(!cancelRequest, explicitCancellation.IsCancellationRequested);
                queryExecutor.Verify(executor => executor.ExecuteQueryAgainstDbAsync<object>(
                    It.IsAny<SqlConnection>(),
                    It.IsAny<string>(),
                    It.IsAny<IDictionary<string, DbConnectionParam>>(),
                    It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                    It.IsAny<HttpContext>(),
                    It.IsAny<string>(),
                    It.IsAny<List<string>>()),
                    Times.Never);
            }
            finally
            {
                explicitCancellation.Cancel();
                requestCancellation.Cancel();
                try
                {
                    await queryTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                    // Expected during cleanup.
                }

                await loader.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }

            static async Task<object> WaitUntilCanceledAsync(CancellationToken token)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            }
        }

        /// <summary>
        /// Validates that when the CancellationToken from httpContext.RequestAborted times out
        /// during a long-running query execution (simulating ExecuteReaderAsync being interrupted
        /// by a token timeout), the resulting TaskCanceledException propagates through the Polly
        /// retry policy without any retry attempts.
        /// Unlike TestCancellationExceptionIsNotRetriedByRetryPolicy which throws immediately,
        /// this test simulates a real timeout where the cancellation occurs asynchronously
        /// after a delay.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestCancellationTokenTimeoutDuringQueryExecutionAsync()
        {
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader)
            {
                IsLateConfigured = true
            };

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            HttpContext context = new DefaultHttpContext();
            httpContextAccessor.Setup(x => x.HttpContext).Returns(context);
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, null, null);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            queryExecutor.Setup(x => x.CreateConnection(
               It.IsAny<string>())).CallBase();

            // Set up a CancellationTokenSource that times out after a short delay,
            // simulating httpContext.RequestAborted firing due to a client timeout.
            CancellationTokenSource cts = new();
            cts.CancelAfter(TimeSpan.FromMilliseconds(100));
            context.RequestAborted = cts.Token;

            // Mock ExecuteQueryAgainstDbAsync to simulate a long-running database query
            // that is interrupted when the CancellationToken times out.
            // Task.Delay with the cancellation token throws TaskCanceledException when the
            // token fires, mimicking cmd.ExecuteReaderAsync being cancelled by a timed-out token.
            // The Stopwatch + finally block mirrors the real ExecuteQueryAgainstDbAsync to verify
            // that execution time is recorded even when a timeout occurs.
            queryExecutor.Setup(x => x.ExecuteQueryAgainstDbAsync(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<HttpContext>(),
                provider.GetConfig().DefaultDataSourceName,
                It.IsAny<List<string>>()))
            .Returns(async () =>
            {
                Stopwatch timer = Stopwatch.StartNew();
                try
                {
                    // Simulate a long-running query interrupted by token timeout.
                    // Timeout.Infinite (-1) means "wait forever" — the only way this
                    // completes is when cts.Token fires after ~100 ms, which causes
                    // Task.Delay to throw TaskCanceledException.
                    await Task.Delay(Timeout.Infinite, cts.Token);
                    return (object)null;
                }
                finally
                {
                    timer.Stop();
                    queryExecutor.Object.AddDbExecutionTimeToMiddlewareContext(timer.ElapsedMilliseconds);
                }
            });

            // Call the actual ExecuteQueryAsync method (includes Polly retry policy).
            queryExecutor.Setup(x => x.ExecuteQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<string>(),
                It.IsAny<HttpContext>(),
                It.IsAny<List<string>>())).CallBase();

            // Act & Assert: TaskCanceledException should propagate without retries.
            await Assert.ThrowsExceptionAsync<TaskCanceledException>(async () =>
            {
                await queryExecutor.Object.ExecuteQueryAsync<object>(
                    sqltext: string.Empty,
                    parameters: new Dictionary<string, DbConnectionParam>(),
                    dataReaderHandler: null,
                    dataSourceName: String.Empty,
                    httpContext: context,
                    args: null);
            });

            // Verify that the underlying database execution is invoked exactly once,
            // confirming that Polly does not perform any retries for TaskCanceledException.
            queryExecutor.Verify(q => q.ExecuteQueryAgainstDbAsync(
                    It.IsAny<SqlConnection>(),
                    It.IsAny<string>(),
                    It.IsAny<IDictionary<string, DbConnectionParam>>(),
                    It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                    It.IsAny<HttpContext>(),
                    provider.GetConfig().DefaultDataSourceName,
                    It.IsAny<List<string>>()),
                Times.Once);

            // Verify the finally block recorded execution time even though the token timed out.
            Assert.IsTrue(
                context.Items.ContainsKey(TOTAL_DB_EXECUTION_TIME),
                "HttpContext must contain the total db execution time even when the request is cancelled.");
        }

        /// <summary>
        /// Validates that when ExecuteQueryAgainstDbAsync throws OperationCanceledException
        /// (e.g., due to client disconnect via httpContext.RequestAborted cancellation token),
        /// the Polly retry policy does NOT retry and the exception propagates to the caller.
        /// The retry policy is configured to only handle DbException, so OperationCanceledException
        /// should be immediately re-thrown without any retry attempts.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public async Task TestCancellationExceptionIsNotRetriedByRetryPolicy()
        {
            RuntimeConfig mockConfig = new(
               Schema: "",
               DataSource: new(DatabaseType.MSSQL, "", new()),
               Runtime: new(
                   Rest: new(),
                   GraphQL: new(),
                   Mcp: new(),
                   Host: new(null, null)
               ),
               Entities: new(new Dictionary<string, Entity>())
           );

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(mockConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider provider = new(loader)
            {
                IsLateConfigured = true
            };

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(provider);
            Mock<MsSqlQueryExecutor> queryExecutor
                = new(provider, dbExceptionParser, queryExecutorLogger.Object, httpContextAccessor.Object, null, null);

            queryExecutor.Setup(x => x.ConnectionStringBuilders).Returns(new Dictionary<string, DbConnectionStringBuilder>());

            queryExecutor.Setup(x => x.CreateConnection(
               It.IsAny<string>())).CallBase();

            // Mock ExecuteQueryAgainstDbAsync to throw OperationCanceledException,
            // simulating a cancelled CancellationToken from httpContext.RequestAborted.
            queryExecutor.Setup(x => x.ExecuteQueryAgainstDbAsync(
                It.IsAny<SqlConnection>(),
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<HttpContext>(),
                provider.GetConfig().DefaultDataSourceName,
                It.IsAny<List<string>>()))
            .ThrowsAsync(new OperationCanceledException("The operation was canceled."));

            // Call the actual ExecuteQueryAsync method.
            queryExecutor.Setup(x => x.ExecuteQueryAsync(
                It.IsAny<string>(),
                It.IsAny<IDictionary<string, DbConnectionParam>>(),
                It.IsAny<Func<DbDataReader, List<string>, Task<object>>>(),
                It.IsAny<string>(),
                It.IsAny<HttpContext>(),
                It.IsAny<List<string>>())).CallBase();

            // Act & Assert: OperationCanceledException should propagate without retries.
            await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () =>
            {
                await queryExecutor.Object.ExecuteQueryAsync<object>(
                    sqltext: string.Empty,
                    parameters: new Dictionary<string, DbConnectionParam>(),
                    dataReaderHandler: null,
                    dataSourceName: String.Empty,
                    httpContext: null,
                    args: null);
            });

            // Verify no retry log messages were emitted. Since IsLateConfigured is true,
            // the debug log is skipped, and since Polly doesn't handle OperationCanceledException,
            // no retry occurs → zero logger invocations.
            Assert.AreEqual(0, queryExecutorLogger.Invocations.Count);
        }

        /// <summary>  
        /// Validates that GetSessionParamsQuery includes all observability values:
        /// - OpenTelemetry correlation values (dab.trace_id, dab.span_id) when an Activity is present
        /// - OBO observability values (dab.auth_type, dab.user_id, dab.tenant_id) when user-delegated auth is enabled
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void GetSessionParamsQuery_IncludesAllObservabilityValues_WhenActivityAndOboEnabled()
        {
            // Arrange
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);

            // Create runtime config with user-delegated-auth enabled and set-session-context
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(
                    DatabaseType: DatabaseType.MSSQL,
                    ConnectionString: "Server=localhost;Database=TestDb;",
                    Options: new Dictionary<string, object> { { "set-session-context", true } })
                {
                    UserDelegatedAuth = new UserDelegatedAuthOptions(
                        Enabled: true,
                        Provider: "EntraId",
                        DatabaseAudience: "https://database.windows.net/")
                },
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(Cors: null, Authentication: null)),
                Entities: new(new Dictionary<string, Entity>()));

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(runtimeConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider runtimeConfigProvider = new(loader);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            MsSqlQueryExecutor msSqlQueryExecutor = new(
                runtimeConfigProvider,
                dbExceptionParser,
                queryExecutorLogger.Object,
                httpContextAccessor.Object);

            // Create a mock HttpContext with OBO-specific claims (oid, tid, sub)
            Mock<HttpContext> mockContext = new();
            Mock<HttpRequest> mockRequest = new();
            Mock<IHeaderDictionary> mockHeaders = new();

            mockHeaders.Setup(h => h["Authorization"]).Returns("Bearer test-token");
            mockRequest.Setup(r => r.Headers).Returns(mockHeaders.Object);
            mockContext.Setup(c => c.Request).Returns(mockRequest.Object);

            var identity = new System.Security.Claims.ClaimsIdentity(
                new[]
                {
                    new System.Security.Claims.Claim("oid", "00000000-0000-0000-0000-000000000001"),
                    new System.Security.Claims.Claim("tid", "11111111-1111-1111-1111-111111111111"),
                    new System.Security.Claims.Claim("sub", "test-subject")
                },
                "TestAuth");
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            mockContext.Setup(c => c.User).Returns(principal);

            Dictionary<string, DbConnectionParam> parameters = new();

            // Act - Create an Activity to simulate OpenTelemetry tracing
            using ActivitySource activitySource = new("TestActivitySource");
            using ActivityListener listener = new()
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
            };
            ActivitySource.AddActivityListener(listener);

            using Activity testActivity = activitySource.StartActivity("TestOperation")!;
            Assert.IsNotNull(testActivity, "Activity should be created for test");

            string sessionParamsQuery = msSqlQueryExecutor.GetSessionParamsQuery(
                mockContext.Object,
                parameters,
                runtimeConfigProvider.GetConfig().DefaultDataSourceName);

            // Assert
            Assert.IsFalse(string.IsNullOrEmpty(sessionParamsQuery), "Session params query should not be empty");

            // Verify OpenTelemetry correlation values are included
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.trace_id'"),
                "Session params query should include dab.trace_id");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.span_id'"),
                "Session params query should include dab.span_id");

            // Verify the correlation values are in the parameters
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == testActivity.TraceId.ToString()),
                $"Parameters should contain trace_id value: {testActivity.TraceId}");
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == testActivity.SpanId.ToString()),
                $"Parameters should contain span_id value: {testActivity.SpanId}");

            // Verify OBO-specific observability values are included
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.auth_type'"),
                "Session params query should include dab.auth_type for OBO");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.user_id'"),
                "Session params query should include dab.user_id for OBO");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.tenant_id'"),
                "Session params query should include dab.tenant_id for OBO");

            // Verify the OBO parameter values are correct
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "obo"),
                "Parameters should contain auth_type value: obo");
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "00000000-0000-0000-0000-000000000001"),
                "Parameters should contain user_id value (oid)");
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "11111111-1111-1111-1111-111111111111"),
                "Parameters should contain tenant_id value");
        }

        /// <summary>
        /// Validates that GetSessionParamsQuery does NOT include trace_id and span_id
        /// when no Activity is present, but still includes other OBO observability values.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void GetSessionParamsQuery_ExcludesCorrelationIds_WhenNoActivity()
        {
            // Arrange
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);

            // Create runtime config with user-delegated-auth enabled
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(
                    DatabaseType: DatabaseType.MSSQL,
                    ConnectionString: "Server=localhost;Database=TestDb;",
                    Options: new Dictionary<string, object> { { "set-session-context", true } })
                {
                    UserDelegatedAuth = new UserDelegatedAuthOptions(
                        Enabled: true,
                        Provider: "EntraId",
                        DatabaseAudience: "https://database.windows.net/")
                },
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(Cors: null, Authentication: null)),
                Entities: new(new Dictionary<string, Entity>()));

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(runtimeConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider runtimeConfigProvider = new(loader);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            MsSqlQueryExecutor msSqlQueryExecutor = new(
                runtimeConfigProvider,
                dbExceptionParser,
                queryExecutorLogger.Object,
                httpContextAccessor.Object);

            // Create a mock HttpContext with OBO-specific claims
            Mock<HttpContext> mockContext = new();
            Mock<HttpRequest> mockRequest = new();
            Mock<IHeaderDictionary> mockHeaders = new();

            mockHeaders.Setup(h => h["Authorization"]).Returns("Bearer test-token");
            mockRequest.Setup(r => r.Headers).Returns(mockHeaders.Object);
            mockContext.Setup(c => c.Request).Returns(mockRequest.Object);

            var identity = new System.Security.Claims.ClaimsIdentity(
                new[]
                {
                    new System.Security.Claims.Claim("oid", "44444444-4444-4444-4444-444444444444"),
                    new System.Security.Claims.Claim("tid", "55555555-5555-5555-5555-555555555555"),
                    new System.Security.Claims.Claim("sub", "test-user-no-activity")
                },
                "TestAuth");
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            mockContext.Setup(c => c.User).Returns(principal);

            Dictionary<string, DbConnectionParam> parameters = new();

            // Act - Ensure no Activity is present (Activity.Current should be null)
            // We don't start any activity here, so trace_id and span_id should NOT be included
            string sessionParamsQuery = msSqlQueryExecutor.GetSessionParamsQuery(
                mockContext.Object,
                parameters,
                runtimeConfigProvider.GetConfig().DefaultDataSourceName);

            // Assert
            Assert.IsFalse(string.IsNullOrEmpty(sessionParamsQuery), "Session params query should not be empty");

            // Verify trace_id and span_id are NOT included when no Activity
            Assert.IsFalse(
                sessionParamsQuery.Contains("'dab.trace_id'"),
                "Session params query should NOT include dab.trace_id when no Activity present");
            Assert.IsFalse(
                sessionParamsQuery.Contains("'dab.span_id'"),
                "Session params query should NOT include dab.span_id when no Activity present");

            // Verify other OBO observability values ARE still included (they don't depend on Activity)
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.auth_type'"),
                "Session params query should include dab.auth_type even without Activity");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.user_id'"),
                "Session params query should include dab.user_id even without Activity");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.tenant_id'"),
                "Session params query should include dab.tenant_id even without Activity");
        }

        /// <summary>
        /// Validates that GetSessionParamsQuery includes OBO observability values
        /// even when set-session-context is FALSE.
        /// OBO observability is independent of the set-session-context setting.
        /// This addresses the concern that OBO session context should be set regardless
        /// of whether user claims are forwarded via set-session-context.
        /// </summary>
        [TestMethod, TestCategory(TestCategory.MSSQL)]
        public void GetSessionParamsQuery_IncludesOboValues_WhenOboEnabledButSessionContextDisabled()
        {
            // Arrange
            TestHelper.SetupDatabaseEnvironment(TestCategory.MSSQL);

            // Create runtime config with user-delegated-auth enabled but set-session-context DISABLED
            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(
                    DatabaseType: DatabaseType.MSSQL,
                    ConnectionString: "Server=localhost;Database=TestDb;",
                    Options: new Dictionary<string, object> { { "set-session-context", false } })  // Explicitly disabled
                {
                    UserDelegatedAuth = new UserDelegatedAuthOptions(
                        Enabled: true,
                        Provider: "EntraId",
                        DatabaseAudience: "https://database.windows.net/")
                },
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(Cors: null, Authentication: null)),
                Entities: new(new Dictionary<string, Entity>()));

            MockFileSystem fileSystem = new();
            fileSystem.AddFile(FileSystemRuntimeConfigLoader.DEFAULT_CONFIG_FILE_NAME, new MockFileData(runtimeConfig.ToJson()));
            FileSystemRuntimeConfigLoader loader = new(fileSystem);
            RuntimeConfigProvider runtimeConfigProvider = new(loader);

            Mock<ILogger<QueryExecutor<SqlConnection>>> queryExecutorLogger = new();
            Mock<IHttpContextAccessor> httpContextAccessor = new();
            DbExceptionParser dbExceptionParser = new MsSqlDbExceptionParser(runtimeConfigProvider);

            MsSqlQueryExecutor msSqlQueryExecutor = new(
                runtimeConfigProvider,
                dbExceptionParser,
                queryExecutorLogger.Object,
                httpContextAccessor.Object);

            // Create a mock HttpContext with OBO-specific claims (oid, tid, sub)
            Mock<HttpContext> mockContext = new();
            Mock<HttpRequest> mockRequest = new();
            Mock<IHeaderDictionary> mockHeaders = new();

            mockHeaders.Setup(h => h["Authorization"]).Returns("Bearer test-token");
            mockRequest.Setup(r => r.Headers).Returns(mockHeaders.Object);
            mockContext.Setup(c => c.Request).Returns(mockRequest.Object);

            var identity = new System.Security.Claims.ClaimsIdentity(
                new[]
                {
                    new System.Security.Claims.Claim("oid", "22222222-2222-2222-2222-222222222222"),
                    new System.Security.Claims.Claim("tid", "33333333-3333-3333-3333-333333333333"),
                    new System.Security.Claims.Claim("sub", "test-subject-obo"),
                    new System.Security.Claims.Claim("roles", "admin")  // User claim that should NOT be included
                },
                "TestAuth");
            var principal = new System.Security.Claims.ClaimsPrincipal(identity);
            mockContext.Setup(c => c.User).Returns(principal);

            Dictionary<string, DbConnectionParam> parameters = new();

            // Act - Create an Activity to simulate OpenTelemetry tracing
            using ActivitySource activitySource = new("TestActivitySource");
            using ActivityListener listener = new()
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
            };
            ActivitySource.AddActivityListener(listener);

            using Activity testActivity = activitySource.StartActivity("TestOperation")!;
            Assert.IsNotNull(testActivity, "Activity should be created for test");

            string sessionParamsQuery = msSqlQueryExecutor.GetSessionParamsQuery(
                mockContext.Object,
                parameters,
                runtimeConfigProvider.GetConfig().DefaultDataSourceName);

            // Assert - OBO values should be present even with set-session-context=false
            Assert.IsFalse(string.IsNullOrEmpty(sessionParamsQuery),
                "Session params query should not be empty when OBO is enabled, even if set-session-context is false");

            // Verify OBO-specific observability values ARE included
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.auth_type'"),
                "Session params query should include dab.auth_type even when set-session-context is false");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.user_id'"),
                "Session params query should include dab.user_id even when set-session-context is false");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.tenant_id'"),
                "Session params query should include dab.tenant_id even when set-session-context is false");

            // Verify OpenTelemetry correlation values ARE included (when OBO is enabled)
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.trace_id'"),
                "Session params query should include dab.trace_id when OBO is enabled");
            Assert.IsTrue(
                sessionParamsQuery.Contains("'dab.span_id'"),
                "Session params query should include dab.span_id when OBO is enabled");

            // Verify the OBO parameter values are correct
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "obo"),
                "Parameters should contain auth_type value: obo");
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "22222222-2222-2222-2222-222222222222"),
                "Parameters should contain user_id value (oid)");
            Assert.IsTrue(
                parameters.Values.Any(p => p.Value?.ToString() == "33333333-3333-3333-3333-333333333333"),
                "Parameters should contain tenant_id value");

            // Verify that user claims (like 'roles') are NOT forwarded when set-session-context=false
            Assert.IsFalse(
                sessionParamsQuery.Contains("'roles'"),
                "User claims should NOT be included when set-session-context is false");
            Assert.IsFalse(
                parameters.Values.Any(p => p.Value?.ToString() == "admin"),
                "User claim values should NOT be in parameters when set-session-context is false");
        }

        [TestCleanup]
        public void CleanupAfterEachTest()
        {
            TestHelper.UnsetAllDABEnvironmentVariables();
        }
    }
}
