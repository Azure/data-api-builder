// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.DataApiBuilder.Config.Converters;
using Azure.DataApiBuilder.Config.Telemetry;
using Azure.DataApiBuilder.Product;
using Azure.DataApiBuilder.Service;
using Cli.Constants;
using Microsoft.Data.SqlClient;

namespace Cli.Tests;

/// <summary>
/// End To End Tests for CLI.
/// </summary>
[TestClass]
public class EndToEndTests
    : VerifyBase
{
    private IFileSystem? _fileSystem;
    private FileSystemRuntimeConfigLoader? _runtimeConfigLoader;
    private ILogger<Program>? _cliLogger;

    [TestInitialize]
    public void TestInitialize()
    {
        MockFileSystem fileSystem = FileSystemUtils.ProvisionMockFileSystem();
        // Mock GraphQL Schema File
        fileSystem.AddFile(TEST_SCHEMA_FILE, new MockFileData(""));
        // Empty runtime config file
        fileSystem.AddFile("dab-config-empty.json", new MockFileData(""));

        _fileSystem = fileSystem;

        _runtimeConfigLoader = new FileSystemRuntimeConfigLoader(_fileSystem);

        ILoggerFactory loggerFactory = TestLoggerSupport.ProvisionLoggerFactory();

        _cliLogger = loggerFactory.CreateLogger<Program>();
        SetLoggerForCliConfigGenerator(loggerFactory.CreateLogger<ConfigGenerator>());
        SetCliUtilsLogger(loggerFactory.CreateLogger<Utils>());

        Environment.SetEnvironmentVariable($"connection-string", TEST_CONNECTION_STRING);
    }

    [TestCleanup]
    public void TestCleanup()
    {
        _fileSystem = null;
        _runtimeConfigLoader = null;
        _cliLogger = null;

        // Reset the LoggerFactoryForCli to avoid impacting other tests.
        Utils.LoggerFactoryForCli = Utils.GetLoggerFactoryForCli();
    }

    /// <summary>
    /// Initializing config for CosmosDB_NoSQL.
    /// </summary>
    [TestMethod]
    public Task TestInitForCosmosDBNoSql()
    {
        string[] args = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "cosmosdb_nosql",
                          "--connection-string", TEST_ENV_CONN_STRING, "--cosmosdb_nosql-database",
                          "graphqldb", "--cosmosdb_nosql-container", "planet", "--graphql-schema", TEST_SCHEMA_FILE, "--cors-origin", "localhost:3000,www.nolocalhost.com:80" };
        Program.Execute(args, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        Assert.IsNotNull(runtimeConfig);
        Assert.IsTrue(runtimeConfig.AllowIntrospection);
        Assert.AreEqual(DatabaseType.CosmosDB_NoSQL, runtimeConfig.DataSource!.DatabaseType);
        CosmosDbNoSQLDataSourceOptions? cosmosDataSourceOptions = runtimeConfig.DataSource.GetTypedOptions<CosmosDbNoSQLDataSourceOptions>();
        Assert.IsNotNull(cosmosDataSourceOptions);
        Assert.AreEqual("graphqldb", cosmosDataSourceOptions.Database);
        Assert.AreEqual("planet", cosmosDataSourceOptions.Container);
        Assert.AreEqual(TEST_SCHEMA_FILE, cosmosDataSourceOptions.Schema);
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.Host);

        HostOptions hostGlobalSettings = runtimeConfig.Runtime.Host;
        CollectionAssert.AreEqual(new string[] { "localhost:3000", "www.nolocalhost.com:80" }, hostGlobalSettings.Cors!.Origins);

        return Verify(runtimeConfig);
    }

    /// <summary>
    /// Initializing config for cosmosdb_postgresql.
    /// </summary>
    [TestMethod]
    public void TestInitForCosmosDBPostgreSql()
    {
        string[] args = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "cosmosdb_postgresql", "--rest.path", "/rest-api",
                          "--graphql.path", "/graphql-api", "--connection-string", "localhost:5000", "--cors-origin", "localhost:3000,www.nolocalhost.com:80" };
        Program.Execute(args, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(DatabaseType.CosmosDB_PostgreSQL, runtimeConfig.DataSource!.DatabaseType);
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.Rest);
        Assert.AreEqual("/rest-api", runtimeConfig.Runtime.Rest.Path);
        Assert.IsTrue(runtimeConfig.Runtime.Rest.Enabled);
        Assert.IsNotNull(runtimeConfig.Runtime.GraphQL);
        Assert.AreEqual("/graphql-api", runtimeConfig.Runtime.GraphQL.Path);
        Assert.IsTrue(runtimeConfig.Runtime.GraphQL.Enabled);

        HostOptions? hostGlobalSettings = runtimeConfig.Runtime?.Host;
        Assert.IsNotNull(hostGlobalSettings);
        Assert.IsNotNull(hostGlobalSettings.Cors);
        CollectionAssert.AreEqual(new string[] { "localhost:3000", "www.nolocalhost.com:80" }, hostGlobalSettings.Cors.Origins);
    }

    /// <summary>
    /// Initializing config for REST and GraphQL global settings,
    /// such as custom path and enabling/disabling endpoints.
    /// </summary>
    [TestMethod]
    public void TestInitializingRestAndGraphQLGlobalSettings()
    {
        string[] args = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--connection-string", SAMPLE_TEST_CONN_STRING, "--database-type", "mssql", "--rest.path", "/rest-api", "--rest.enabled", "false", "--graphql.path", "/graphql-api" };
        Program.Execute(args, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        DeserializationVariableReplacementSettings replacementSettings = new(azureKeyVaultOptions: null, doReplaceEnvVar: true, doReplaceAkvVar: true, envFailureMode: EnvironmentVariableReplacementFailureMode.Ignore);
        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(
            TEST_RUNTIME_CONFIG_FILE,
            out RuntimeConfig? runtimeConfig,
            replacementSettings: replacementSettings));

        SqlConnectionStringBuilder builder = new(runtimeConfig.DataSource!.ConnectionString);
        // Application Name now embeds the dab_oss telemetry block (dab_oss_<version>+<payload>+),
        // so assert it begins with the product user agent rather than exact-matching it.
        Assert.IsTrue(builder.ApplicationName.StartsWith(ProductInfo.GetDataApiBuilderUserAgent()),
            $"Expected Application Name to start with '{ProductInfo.GetDataApiBuilderUserAgent()}' but was '{builder.ApplicationName}'.");

        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(DatabaseType.MSSQL, runtimeConfig.DataSource.DatabaseType);
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.AreEqual("/rest-api", runtimeConfig.Runtime.Rest?.Path);
        Assert.IsFalse(runtimeConfig.Runtime.Rest?.Enabled);
        Assert.AreEqual("/graphql-api", runtimeConfig.Runtime.GraphQL?.Path);
        Assert.IsTrue(runtimeConfig.Runtime.GraphQL?.Enabled);
    }

    [TestMethod]
    public void TestInitializingCustomJwtRoleSettings()
    {
        string[] args =
        {
            "init",
            "-c",
            TEST_RUNTIME_CONFIG_FILE,
            "--connection-string",
            SAMPLE_TEST_CONN_STRING,
            "--database-type",
            "mssql",
            "--auth.provider",
            "Custom",
            "--auth.audience",
            "dab-api",
            "--auth.issuer",
            "https://issuer.example.com",
            "--auth.roles-path",
            "scope",
            "--auth.roles-format",
            "delimited-string",
            "--auth.roles-delimiter",
            ","
        };
        Program.Execute(args, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        JwtOptions? jwt = runtimeConfig.Runtime?.Host?.Authentication?.Jwt;
        Assert.IsNotNull(jwt);
        Assert.AreEqual("scope", jwt.RolesPath);
        Assert.AreEqual("delimited-string", jwt.RolesFormat);
        Assert.AreEqual(",", jwt.RolesDelimiter);
    }

    /// <summary>
    /// The `appname` command encodes the telemetry Application Name from a config (offline — no
    /// validation and no database connection) and decodes a telemetry string back into a
    /// human-readable description.
    /// </summary>
    [TestMethod]
    public void TestAppNameEncodeAndDecode()
    {
        // Arrange: a minimal, self-contained MSSQL config in the mock file system.
        string configJson = @"{
            ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
            ""data-source"": { ""database-type"": ""mssql"", ""connection-string"": ""Server=localhost;Database=demo;User Id=sa;Password=Placeholder1;"" },
            ""runtime"": { ""rest"": { ""enabled"": true }, ""graphql"": { ""enabled"": true }, ""host"": { ""mode"": ""development"", ""authentication"": { ""provider"": ""StaticWebApps"" } } },
            ""entities"": { ""Book"": { ""source"": { ""object"": ""dbo.books"", ""type"": ""table"" }, ""permissions"": [ { ""role"": ""anonymous"", ""actions"": [ ""read"" ] } ] } }
        }";
        _fileSystem!.File.WriteAllText("appname-config.json", configJson);

        // Act: encode to an output file. This must succeed offline (no validation / no DB connection).
        int encodeCode = Program.Execute(
            new[] { "appname", "--config", "appname-config.json", "--output", "appname-out.txt" },
            _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: encode succeeded and produced a well-formed telemetry string.
        Assert.AreEqual(0, encodeCode, "appname --config should succeed offline");
        string telemetry = _fileSystem.File.ReadAllText("appname-out.txt");
        Assert.IsTrue(telemetry.StartsWith("dab_oss_"), telemetry);
        Assert.IsTrue(telemetry.EndsWith("+"), telemetry);
        string[] sections = telemetry[(telemetry.IndexOf('+') + 1)..^1].Split('|');
        Assert.AreEqual(4, sections.Length, "General settings must not shift runtime/entity sections.");
        Assert.AreEqual("XXXX", sections[0], "The CLI still has no live connection context.");
        Assert.AreEqual(6, sections[1].Length, "The CLI should emit all six general flags.");
        Assert.AreEqual('0', sections[1][4], "One parsed data source is not multiple data sources.");
        Assert.AreEqual('0', sections[1][5], "The default data source uses explicit SQL credentials, not MI.");

        // Act: decode the produced string back into a human-readable description.
        int decodeCode = Program.Execute(
            new[] { "appname", "--decode", telemetry, "--output", "appname-decoded.txt" },
            _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: decode succeeded and produced recognizable lines.
        Assert.AreEqual(0, decodeCode, "appname --decode should succeed");
        string decoded = _fileSystem.File.ReadAllText("appname-decoded.txt");
        Assert.IsTrue(decoded.Contains("Version: dab_oss_"), decoded);
        Assert.IsTrue(decoded.Contains("General > operating-system:"), decoded);
        Assert.IsTrue(decoded.Contains("General > running-in-container:"), decoded);
        Assert.IsTrue(decoded.Contains("General > hosting-environment:"), decoded);
        Assert.IsTrue(decoded.Contains("General > azure-hosting-service:"), decoded);
        Assert.IsTrue(decoded.Contains("General > multiple-data-sources: 0"), decoded);
        Assert.IsTrue(decoded.Contains("General > managed-identity: 0"), decoded);
        Assert.IsTrue(decoded.Contains("runtime.rest.enabled"), decoded);
        Assert.IsTrue(decoded.Contains("entities.any.table"), decoded);
    }

    /// <summary>
    /// The `appname` encode path accepts absolute config and output paths. The relative-path case is
    /// covered by <see cref="TestAppNameEncodeAndDecode"/>.
    /// </summary>
    [TestMethod]
    public void TestAppNameEncodeSupportsAbsolutePaths()
    {
        string configPath = _fileSystem!.Path.GetFullPath("absolute-appname-config.json");
        string outputPath = _fileSystem.Path.GetFullPath("absolute-appname-output.txt");
        string configJson = @"{
            ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
            ""data-source"": { ""database-type"": ""mssql"", ""connection-string"": ""Server=localhost;Database=demo;"" },
            ""entities"": { }
        }";
        _fileSystem.File.WriteAllText(configPath, configJson);

        int code = Program.Execute(
            new[] { "appname", "--config", configPath, "--output", outputPath },
            _cliLogger!, _fileSystem, _runtimeConfigLoader!);

        Assert.AreEqual(CliReturnCode.SUCCESS, code, "appname should support absolute config and output paths.");
        Assert.IsTrue(_fileSystem.File.Exists(outputPath), "The absolute output path should be written.");
        Assert.IsTrue(_fileSystem.File.ReadAllText(outputPath).StartsWith("dab_oss_", StringComparison.Ordinal));
    }

    /// <summary>Inspection must not require a resolvable connection string or create a Key Vault client.</summary>
    [DataTestMethod]
    [DataRow("@env('DAB_GENERAL_REVIEW_UNSET_CONNECTION')")]
    [DataRow("not a connection string")]
    [DataRow("@akv('database-connection')")]
    public void TestAppNameReview_InspectsUnresolvedCredentialsOffline(string connectionString)
    {
        // The invalid URI fails before any network access if the runtime AKV resolver is invoked.
        string configJson = $$"""
        {
            "data-source": { "database-type": "mssql", "connection-string": "{{connectionString}}" },
            "azure-key-vault": { "endpoint": "not-a-valid-vault-uri" },
            "entities": {}
        }
        """;
        _fileSystem!.File.WriteAllText("appname-review.json", configJson);

        int code = Program.Execute(
            new[] { "appname", "--config", "appname-review.json", "--output", "appname-review.txt" },
            _cliLogger!, _fileSystem, _runtimeConfigLoader!);

        Assert.AreEqual(CliReturnCode.SUCCESS, code);
        string telemetry = _fileSystem.File.ReadAllText("appname-review.txt");
        string[] sections = telemetry[(telemetry.IndexOf('+') + 1)..^1].Split('|');
        Assert.AreEqual('M', sections[1][5]);
    }

    /// <summary>Inspection applies the offline policy recursively and preserves global/runtime semantics.</summary>
    [TestMethod]
    public void TestAppNameReview_NestedConfigurationsAreOffline()
    {
        const string root = """
        {
            "data-source-files": ["appname-child.json", "appname-missing.json"],
            "runtime": { "rest": { "enabled": false } },
            "entities": {}
        }
        """;
        const string child = """
        {
            "data-source": { "database-type": "mssql", "connection-string": "@akv('connection')" },
            "azure-key-vault": { "endpoint": "not-a-vault-uri" },
            "data-source-files": ["appname-grandchild.json"],
            "entities": { "Table": { "source": { "object": "table", "type": "table" }, "permissions": [] } }
        }
        """;
        const string grandchild = """
        {
            "data-source": { "database-type": "postgresql", "connection-string": "@akv('connection')" },
            "azure-key-vault": { "endpoint": "not-a-vault-uri" },
            "entities": { "View": { "source": { "object": "view", "type": "view" }, "permissions": [] } }
        }
        """;
        _fileSystem!.File.WriteAllText("appname-review.json", root);
        _fileSystem.File.WriteAllText("appname-child.json", child);
        _fileSystem.File.WriteAllText("appname-grandchild.json", grandchild);

        int code = Program.Execute(
            new[] { "appname", "--config", "appname-review.json", "--output", "appname-review.txt" },
            _cliLogger!, _fileSystem, _runtimeConfigLoader!);

        Assert.AreEqual(CliReturnCode.SUCCESS, code);
        string telemetry = _fileSystem.File.ReadAllText("appname-review.txt");
        string[] sections = telemetry[(telemetry.IndexOf('+') + 1)..^1].Split('|');
        Assert.AreEqual('1', sections[1][4], "Two loaded sources, not three file references.");
        Assert.AreEqual('M', sections[1][5], "The root has no default connection context.");
        Assert.AreEqual('0', sections[2][0], "Use the root runtime, not the child's defaults.");
        Assert.AreEqual("11", sections[3][..2], "Both descendants' entities must be counted.");
        Assert.IsNull(_runtimeConfigLoader!.RuntimeConfig, "Inspection must not configure or start the runtime loader.");
        Assert.AreEqual(root, _fileSystem.File.ReadAllText("appname-review.json"));
        Assert.AreEqual(child, _fileSystem.File.ReadAllText("appname-child.json"));
    }

    /// <summary>Bad/cyclic child configs fail predictably without runaway recursive loading.</summary>
    [DataTestMethod]
    [DataRow("{ not json }")]
    [DataRow("{\"data-source-files\":[\"appname-review.json\"],\"entities\":{}}")]
    public void TestAppNameReview_InvalidOrCyclicChildFails(string child)
    {
        _fileSystem!.File.WriteAllText("appname-review.json", "{\"data-source-files\":[\"appname-child.json\"],\"entities\":{}}");
        _fileSystem.File.WriteAllText("appname-child.json", child);

        int code = Program.Execute(
            new[] { "appname", "--config", "appname-review.json", "--output", "appname-review.txt" },
            _cliLogger!, _fileSystem, _runtimeConfigLoader!);

        Assert.AreEqual(CliReturnCode.GENERAL_ERROR, code);
        Assert.IsFalse(_fileSystem.File.Exists("appname-review.txt"));
    }

    /// <summary>Local environment substitution remains supported without resolving external secrets.</summary>
    [TestMethod]
    public void TestAppNameReview_UsesLocalEnvironmentAuthentication()
    {
        const string variable = "DAB_GENERAL_REVIEW_CONNECTION";
        string? original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "Server=unit-test.invalid;Authentication=Active Directory Managed Identity;");
            _fileSystem!.File.WriteAllText("appname-review.json", """
            {
                "data-source": { "database-type": "mssql", "connection-string": "@env('DAB_GENERAL_REVIEW_CONNECTION')" },
                "entities": {}
            }
            """);

            int code = Program.Execute(
                new[] { "appname", "--config", "appname-review.json", "--output", "appname-review.txt" },
                _cliLogger!, _fileSystem, _runtimeConfigLoader!);

            Assert.AreEqual(CliReturnCode.SUCCESS, code);
            string telemetry = _fileSystem.File.ReadAllText("appname-review.txt");
            Assert.AreEqual('1', telemetry[(telemetry.IndexOf('+') + 1)..^1].Split('|')[1][5]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    /// <summary>
    /// The `appname` encode path returns GENERAL_ERROR (and writes no output file) when the config
    /// file cannot be found.
    /// </summary>
    [TestMethod]
    public void TestAppNameEncodeFailsWhenConfigMissing()
    {
        int code = Program.Execute(
            new[] { "appname", "--config", "does-not-exist.json", "--output", "appname-out.txt" },
            _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.AreEqual(CliReturnCode.GENERAL_ERROR, code, "appname encode should fail when the config cannot be found.");
        Assert.IsFalse(_fileSystem!.File.Exists("appname-out.txt"), "No output file should be written on failure.");
    }

    /// <summary>
    /// The `appname` encode path writes the telemetry string to stdout when --output is omitted.
    /// </summary>
    [TestMethod]
    public void TestAppNameEncodeWritesToStdout()
    {
        string configJson = @"{
            ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
            ""data-source"": { ""database-type"": ""mssql"", ""connection-string"": ""Server=localhost;Database=demo;User Id=sa;Password=Placeholder1;"" },
            ""runtime"": { ""rest"": { ""enabled"": true }, ""graphql"": { ""enabled"": true } },
            ""entities"": { }
        }";
        _fileSystem!.File.WriteAllText("appname-config.json", configJson);

        TextWriter originalOut = Console.Out;
        StringWriter capturedOut = new();
        Console.SetOut(capturedOut);
        int code;
        try
        {
            code = Program.Execute(
                new[] { "appname", "--config", "appname-config.json" },
                _cliLogger!, _fileSystem!, _runtimeConfigLoader!);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.AreEqual(CliReturnCode.SUCCESS, code, "appname encode to stdout should succeed.");
        string stdout = capturedOut.ToString();
        Assert.IsTrue(stdout.Contains("dab_oss_"), $"stdout should contain the telemetry marker but was '{stdout}'.");
        Assert.IsTrue(stdout.TrimEnd().EndsWith("+"), $"stdout telemetry should end with '+' but was '{stdout}'.");
    }

    /// <summary>
    /// The `appname` command is a design-time inspection tool: it always shows the full telemetry
    /// encoding so users can see what would be collected, independent of either runtime opt-out
    /// switch. This pins that intentional behavior without configuring the engine.
    /// </summary>
    [DataTestMethod]
    [DataRow("1", null)]
    [DataRow(null, "true")]
    [DataRow("1", "1")]
    public void TestAppNameEncodeIsIndependentOfOptOut(string? legacyOptOut, string? productOptOut)
    {
        string? originalOptOut = Environment.GetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR);
        string? originalProductOptOut = Environment.GetEnvironmentVariable(ProductTelemetryPolicy.OPT_OUT_ENV_VAR);
        Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, legacyOptOut);
        Environment.SetEnvironmentVariable(ProductTelemetryPolicy.OPT_OUT_ENV_VAR, productOptOut);
        try
        {
            string configJson = @"{
                ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/vmajor.minor.patch/dab.draft.schema.json"",
                ""data-source"": { ""database-type"": ""mssql"", ""connection-string"": ""Server=localhost;Database=demo;User Id=sa;Password=Placeholder1;"" },
                ""runtime"": { ""rest"": { ""enabled"": true }, ""graphql"": { ""enabled"": true } },
                ""entities"": { }
            }";
            _fileSystem!.File.WriteAllText("appname-config.json", configJson);

            int code = Program.Execute(
                new[] { "appname", "--config", "appname-config.json", "--output", "appname-out.txt" },
                _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

            Assert.AreEqual(CliReturnCode.SUCCESS, code, "appname encode should succeed even when opted out.");
            string telemetry = _fileSystem.File.ReadAllText("appname-out.txt");
            Assert.IsTrue(
                telemetry.StartsWith("dab_oss_") && telemetry.EndsWith("+"),
                $"appname should show the full telemetry encoding regardless of opt-out, but was '{telemetry}'.");
            string[] sections = telemetry[(telemetry.IndexOf('+') + 1)..^1].Split('|');
            Assert.AreEqual(4, sections.Length);
            Assert.AreEqual(6, sections[1].Length);
            Assert.IsNull(_runtimeConfigLoader!.RuntimeConfig, "Offline inspection must not initialize engine collection.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ApplicationNameTelemetry.OPT_OUT_ENV_VAR, originalOptOut);
            Environment.SetEnvironmentVariable(ProductTelemetryPolicy.OPT_OUT_ENV_VAR, originalProductOptOut);
        }
    }

    /// <summary>
    /// Test to validate the usage of --graphql.multiple-mutations.create.enabled option of the init command for all database types.
    ///
    /// 1. Behavior for database types other than MsSQL:
    ///      - Irrespective of whether the --graphql.multiple-mutations.create.enabled option is used or not, fields related to multiple-create will NOT be written to the config file.
    ///      - As a result, after deserialization of such a config file, the Runtime.GraphQL.MultipleMutationOptions is expected to be null.
    /// 2. Behavior for MsSQL database type:
    ///
    ///      a. When --graphql.multiple-mutations.create.enabled option is used
    ///           - In this case, the fields related to multiple mutation and multiple create operations will be written to the config file.
    ///                "multiple-mutations": {
    ///                    "create": {
    ///                       "enabled": true/false
    ///                    }
    ///                }
    ///         After deserializing such a config file, the Runtime.GraphQL.MultipleMutationOptions is expected to be non-null and the value of the "enabled" field is expected to be the same as the value passed in the init command.
    ///
    ///      b. When --graphql.multiple-mutations.create.enabled option is not used
    ///           - In this case, fields related to multiple mutation and multiple create operations will NOT be written to the config file.
    ///           - As a result, after deserialization of such a config file, the Runtime.GraphQL.MultipleMutationOptions is expected to be null.
    ///
    /// </summary>
    /// <param name="isMultipleCreateEnabled">Value interpreted by the CLI for '--graphql.multiple-mutations.create.enabled' option of the init command.
    ///    When not used, CLI interprets the value for the option as CliBool.None
    ///    When used with true/false, CLI interprets the value as CliBool.True/CliBool.False respectively.
    /// </param>
    /// <param name="expectedValueForMultipleCreateEnabledFlag"> Expected value for the multiple create enabled flag in the config file.</param>
    [DataTestMethod]
    [DataRow(CliBool.True, "mssql", DatabaseType.MSSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled true' for MsSql database type")]
    [DataRow(CliBool.False, "mssql", DatabaseType.MSSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled false' for MsSql database type")]
    [DataRow(CliBool.None, "mssql", DatabaseType.MSSQL, DisplayName = "Init command without '--graphql.multiple-mutations.create.enabled' option for MsSql database type")]
    [DataRow(CliBool.True, "mysql", DatabaseType.MySQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled true' for MySql database type")]
    [DataRow(CliBool.False, "mysql", DatabaseType.MySQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled false' for MySql database type")]
    [DataRow(CliBool.None, "mysql", DatabaseType.MySQL, DisplayName = "Init command without '--graphql.multiple-mutations.create.enabled' option for MySql database type")]
    [DataRow(CliBool.True, "postgresql", DatabaseType.PostgreSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled true' for PostgreSql database type")]
    [DataRow(CliBool.False, "postgresql", DatabaseType.PostgreSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled false' for PostgreSql database type")]
    [DataRow(CliBool.None, "postgresql", DatabaseType.PostgreSQL, DisplayName = "Init command without '--graphql.multiple-mutations.create.enabled' option for PostgreSql database type")]
    [DataRow(CliBool.True, "dwsql", DatabaseType.DWSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled true' for dwsql database type")]
    [DataRow(CliBool.False, "dwsql", DatabaseType.DWSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled false' for dwsql database type")]
    [DataRow(CliBool.None, "dwsql", DatabaseType.DWSQL, DisplayName = "Init command without '--graphql.multiple-mutations.create.enabled' option for dwsql database type")]
    [DataRow(CliBool.True, "cosmosdb_nosql", DatabaseType.CosmosDB_NoSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled true' for cosmosdb_nosql database type")]
    [DataRow(CliBool.False, "cosmosdb_nosql", DatabaseType.CosmosDB_NoSQL, DisplayName = "Init command with '--graphql.multiple-mutations.create.enabled false' for cosmosdb_nosql database type")]
    [DataRow(CliBool.None, "cosmosdb_nosql", DatabaseType.CosmosDB_NoSQL, DisplayName = "Init command without '--graphql.multiple-mutations.create.enabled' option for cosmosdb_nosql database type")]
    public void TestEnablingMultipleCreateOperation(CliBool isMultipleCreateEnabled, string dbType, DatabaseType expectedDbType)
    {
        List<string> args = new() { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--connection-string", dbType == "postgresql" ? SAMPLE_TEST_PGSQL_CONN_STRING : SAMPLE_TEST_CONN_STRING, "--database-type", dbType };

        if (string.Equals("cosmosdb_nosql", dbType, StringComparison.OrdinalIgnoreCase))
        {
            List<string> cosmosNoSqlArgs = new() { "--cosmosdb_nosql-database",
                          "graphqldb", "--cosmosdb_nosql-container", "planet", "--graphql-schema", TEST_SCHEMA_FILE};
            args.AddRange(cosmosNoSqlArgs);
        }

        if (isMultipleCreateEnabled is not CliBool.None)
        {
            args.Add("--graphql.multiple-mutations.create.enabled");
            args.Add(isMultipleCreateEnabled.ToString()!);
        }

        Program.Execute(args.ToArray(), _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        DeserializationVariableReplacementSettings replacementSettings = new(azureKeyVaultOptions: null, doReplaceEnvVar: true, doReplaceAkvVar: true, envFailureMode: EnvironmentVariableReplacementFailureMode.Ignore);
        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(
            TEST_RUNTIME_CONFIG_FILE,
            out RuntimeConfig? runtimeConfig,
            replacementSettings: replacementSettings));

        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(expectedDbType, runtimeConfig.DataSource!.DatabaseType);
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.GraphQL);
        if (runtimeConfig.DataSource.DatabaseType is DatabaseType.MSSQL && isMultipleCreateEnabled is not CliBool.None)
        {
            Assert.IsNotNull(runtimeConfig.Runtime.GraphQL.MultipleMutationOptions);
            Assert.IsNotNull(runtimeConfig.Runtime.GraphQL.MultipleMutationOptions.MultipleCreateOptions);
            bool expectedValueForMultipleCreateEnabled = isMultipleCreateEnabled == CliBool.True;
            Assert.AreEqual(expectedValueForMultipleCreateEnabled, runtimeConfig.Runtime.GraphQL.MultipleMutationOptions.MultipleCreateOptions.Enabled);
        }
        else
        {
            Assert.IsNull(runtimeConfig.Runtime.GraphQL.MultipleMutationOptions, message: "MultipleMutationOptions is expected to be null because a) DB type is not MsSQL or b) Either --graphql.multiple-mutations.create.enabled option was not used or no value was provided.");
        }
    }

    /// <summary>
    /// Test to verify adding a new Entity.
    /// </summary>
    [TestMethod]
    public void TestAddEntity()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING, "--auth.provider", "AppService" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        // Perform assertions on various properties.
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        Assert.AreEqual(HostMode.Development, runtimeConfig.Runtime?.Host?.Mode);

        string[] addArgs = {"add", "todo", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.todo",
                            "--rest", "todo", "--graphql", "todo", "--permissions", "anonymous:*"};
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? addRuntimeConfig));
        Assert.IsNotNull(addRuntimeConfig);
        Assert.AreEqual(TEST_ENV_CONN_STRING, addRuntimeConfig.DataSource!.ConnectionString);
        Assert.AreEqual(1, addRuntimeConfig.Entities.Count()); // 1 new entity added
        Assert.IsTrue(addRuntimeConfig.Entities.ContainsKey("todo"));
        Entity entity = addRuntimeConfig.Entities["todo"];
        Assert.AreEqual("/todo", entity.Rest.Path);
        Assert.AreEqual("todo", entity.GraphQL.Singular);
        Assert.AreEqual("todos", entity.GraphQL.Plural);
        Assert.AreEqual(1, entity.Permissions.Length);
        Assert.AreEqual("anonymous", entity.Permissions[0].Role);
        Assert.AreEqual(1, entity.Permissions[0].Actions.Length);
        Assert.AreEqual(EntityActionOperation.All, entity.Permissions[0].Actions[0].Action);
    }

    /// <summary>
    /// Test to verify telemetry details are added to the config.
    /// </summary>
    [DataTestMethod]
    [DataRow("true", "InstrumentationKey=00000000", DisplayName = "Add Telemetry with connection string and enabled")]
    [DataRow("false", "InstrumentationKey=00000000", DisplayName = "Add Telemetry with connection string and disabled")]
    [DataRow(null, "InstrumentationKey=00000000", DisplayName = "Add Telemetry with connection string without enabled flag should default to enabled")]
    public void TestAddTelemetry(string? appInsightsEnabled, string appInsightsConnString)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        // Perform assertions on various properties.
        Assert.IsNotNull(runtimeConfig);
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.Telemetry);

        string[] addTelemetryArgs;
        if (appInsightsEnabled is null)
        {
            addTelemetryArgs = new string[] { "add-telemetry", "-c", TEST_RUNTIME_CONFIG_FILE, "--app-insights-conn-string", appInsightsConnString };
        }
        else
        {
            addTelemetryArgs = new string[] { "add-telemetry", "-c", TEST_RUNTIME_CONFIG_FILE, "--app-insights-conn-string", appInsightsConnString, "--app-insights-enabled", appInsightsEnabled, };
        }

        Program.Execute(addTelemetryArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedConfig));
        Assert.IsNotNull(updatedConfig);
        Assert.IsNotNull(updatedConfig.Runtime);
        Assert.IsNotNull(updatedConfig.Runtime.Telemetry);
        Assert.IsNotNull(updatedConfig.Runtime.Telemetry.ApplicationInsights);

        // if --app-insights-enabled is not provided, it will default to false
        Assert.AreEqual(appInsightsEnabled is null ? false : Boolean.Parse(appInsightsEnabled), updatedConfig.Runtime.Telemetry.ApplicationInsights.Enabled);
        Assert.AreEqual("InstrumentationKey=00000000", updatedConfig.Runtime.Telemetry.ApplicationInsights.ConnectionString);
    }

    /// <summary>
    /// This test checks behavior of executing `dab configure --runtime.graphql.depth-limit {value}`.
    /// Valid values are [1, INT32.MAX_VALUE], and -1 to remove depth limit.
    /// </summary>
    [DataTestMethod]
    [DataRow("8", true, DisplayName = "Successful update with a valid value for depth limit")]
    [DataRow("0", false, DisplayName = "Failure as depth limit cannot be set to 0.")]
    [DataRow("-1", true, DisplayName = "Successful update to to remove depth limit using -1.")]
    [DataRow("-15", false, DisplayName = "Failure as negative value other than -1 is invalid")]
    [DataRow("2147483647", true, DisplayName = "Successful update setting value to INT32_MAX")]
    [DataRow("2147483648", false, DisplayName = "Failure when using depth value greater than INT32_MAX")]
    [DataRow("seven", false, DisplayName = "Failure when using string value for depth limit")]
    public void TestUpdateDepthLimitInGraphQLRuntimeSettings(string depthLimit, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Update the depth limit in the config file.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--runtime.graphql.depth-limit", depthLimit };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Check if the depth limit was updated successfully.
        Assert.AreEqual(isSuccess, isError == 0);
    }

    /// <summary>
    /// This test checks behavior of executing `dab configure --runtime.graphql.path {value}`
    /// Validates that path values with permitted characters result in DAB engine starting successfully.
    /// Ensures that invalid characters provided for path result in failed engine startup 
    /// due to validation failure.
    /// </summary>
    [DataTestMethod]
    [DataRow("/updatedPath", true, DisplayName = "Success in updated GraphQL Path to /updatedPath.")]
    [DataRow("/updated-Path", true, DisplayName = "Success in updated GraphQL Path to /updated-Path.")]
    [DataRow("/updated_Path", true, DisplayName = "Success in updated GraphQL Path to /updated_Path.")]
    [DataRow("/api/v2", true, DisplayName = "Success in updated GraphQL Path to multi-segment path /api/v2.")]
    [DataRow("updatedPath", false, DisplayName = "Failure due to '/' missing.")]
    [DataRow("/updated Path", false, DisplayName = "Failure due to white spaces.")]
    [DataRow("/updated.Path", false, DisplayName = "Failure due to reserved char '.'.")]
    [DataRow("/updated@Path", false, DisplayName = "Failure due reserved chars '@'.")]
    [DataRow("/api//v2", false, DisplayName = "Failure due to empty path segment.")]
    public void TestUpdateGraphQLPathRuntimeSettings(string path, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Update the Path in the config file.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--runtime.graphql.path", path };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Check if the Path was updated successfully.
        Assert.AreEqual(isSuccess, isError == 0);
    }

    /// <summary>
    /// This test checks behavior of executing `dab configure --runtime.host.cors.origins {value}`
    /// Validates that links provided for cors.origins result in DAB engine starting successfully.
    /// Ensures that invalid links provided for Cors.Origins result in failed engine startup 
    /// due to validation failure.
    /// </summary>
    [Ignore]
    [DataTestMethod]
    [DataRow("http://locahost1 https://localhost2", true, DisplayName = "Success in updating Host.Cors.Origins.")]
    public void TestUpdateHostCorsOriginsRuntimeSettings(string path, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Update the Path in the config file.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--runtime.host.cors.origins", path };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Check if the Path was updated successfully.
        Assert.AreEqual(isSuccess, isError == 0);
        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreEqual(2, updatedRuntimeConfig.Runtime?.Host?.Cors?.Origins.Count());
    }

    /// <summary>
    /// This test checks behavior of executing `dab configure --runtime.rest.path {value}`
    /// Validates that path values with permitted characters result in DAB engine starting successfully.
    /// Ensures that invalid characters provided for path result in failed engine startup 
    /// due to validation failure.
    /// </summary>
    [DataTestMethod]
    [DataRow("/updatedPath", true, DisplayName = "Successfully updated Rest Path to /updatedPath.")]
    [DataRow("/updated-Path", true, DisplayName = "Successfully updated Rest Path to /updated-Path.")]
    [DataRow("/updated_Path", true, DisplayName = "Successfully updated Rest Path to /updated_Path.")]
    [DataRow("/api/v2", true, DisplayName = "Successfully updated Rest Path to multi-segment path /api/v2.")]
    [DataRow("updatedPath", false, DisplayName = "Failure due to '/' missing.")]
    [DataRow("/updated Path", false, DisplayName = "Failure due to white spaces.")]
    [DataRow("/updated.Path", false, DisplayName = "Failure due to reserved char '.'.")]
    [DataRow("/updated@Path", false, DisplayName = "Failure due reserved chars '@'.")]
    [DataRow("/api//v2", false, DisplayName = "Failure due to empty path segment.")]
    public void TestUpdateRestPathRuntimeSettings(string path, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Update the Path in the config file.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--runtime.rest.path", path };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Check if the Path was updated successfully.
        Assert.AreEqual(isSuccess, isError == 0);
    }

    /// <summary>
    /// This test checks behavior of executing `dab configure --runtime.cache.ttl-seconds {value}`
    /// Validates that path values with permitted characters result in DAB engine starting successfully.
    /// Ensures that invalid values provided for ttl-seconds result in failed engine startup 
    /// due to validation failure.
    /// Valid values are [1, INT32.MAX_VALUE] Integer values.
    /// </summary>
    [DataTestMethod]
    [DataRow("2", true, DisplayName = "Success in updating Cache TTL to 2.")]
    [DataRow("10", true, DisplayName = "Success in updating Cache TTL to 10.")]
    [DataRow("-2", false, DisplayName = "Failure to update cache ttl as value is negative.")]
    [DataRow("2147483647", true, DisplayName = "Successful update to cache ttl value to INT32_MAX")]
    [DataRow("2147483648", false, DisplayName = "Failure to update cache ttl as value greater than INT32_MAX")]
    [DataRow("0", false, DisplayName = "Failure to update cache ttl as value is zero.")]
    [DataRow("seven", false, DisplayName = "Failure to update cache ttl as a string value.")]
    public void TestUpdateCacheTtlRuntimeSettings(string ttl, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Update the Cache TTL in the config file.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--runtime.cache.ttl-seconds", ttl };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Check if the Cache TTL was updated successfully.
        Assert.AreEqual(isSuccess, isError == 0);
    }

    /// <summary>
    /// Test to verify authentication options with init command containing
    /// neither EasyAuth or Simulator as Authentication provider.
    /// It checks correct generation of config with provider, audience and issuer.
    /// </summary>
    [DataTestMethod]
    [DataRow("AzureAD")]
    [DataRow("EntraID")]
    public void TestVerifyAuthenticationOptions(string authenticationProvider)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql",
            "--auth.provider", authenticationProvider, "--auth.audience", "aud-xxx", "--auth.issuer", "issuer-xxx" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.Host);
        Assert.AreEqual(authenticationProvider, runtimeConfig.Runtime.Host.Authentication?.Provider);
        Assert.AreEqual("aud-xxx", runtimeConfig.Runtime.Host.Authentication?.Jwt?.Audience);
        Assert.AreEqual("issuer-xxx", runtimeConfig.Runtime.Host.Authentication?.Jwt?.Issuer);
    }

    /// <summary>
    /// Test to verify that --host-mode is case insensitive.
    /// Short forms are not supported.
    /// </summary>
    [DataTestMethod]
    [DataRow("production", HostMode.Production, true)]
    [DataRow("Production", HostMode.Production, true)]
    [DataRow("development", HostMode.Development, true)]
    [DataRow("Development", HostMode.Development, true)]
    [DataRow("developer", HostMode.Development, false)]
    [DataRow("prod", HostMode.Production, false)]
    public void EnsureHostModeEnumIsCaseInsensitive(string hostMode, HostMode hostModeEnumType, bool expectSuccess)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", hostMode, "--database-type", "mssql", "--connection-string", SAMPLE_TEST_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        _runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig);
        if (expectSuccess)
        {
            Assert.IsNotNull(runtimeConfig);
            Assert.AreEqual(hostModeEnumType, runtimeConfig.Runtime?.Host?.Mode);
        }
        else
        {
            Assert.IsNull(runtimeConfig);
        }
    }

    /// <summary>
    /// Test to verify adding a new Entity without IEnumerable options.
    /// </summary>
    [TestMethod]
    public void TestAddEntityWithoutIEnumerable()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql", "--connection-string", SAMPLE_TEST_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig), "Expected to parse the config file.");

        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        Assert.AreEqual(HostMode.Production, runtimeConfig.Runtime?.Host?.Mode);

        string[] addArgs = { "add", "book", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:*" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? addRuntimeConfig));
        Assert.IsNotNull(addRuntimeConfig);
        Assert.AreEqual(1, addRuntimeConfig.Entities.Count()); // 1 new entity added
        Assert.IsTrue(addRuntimeConfig.Entities.ContainsKey("book"));
        Entity entity = addRuntimeConfig.Entities["book"];
        Assert.IsTrue(entity.Rest.Enabled, "REST expected be to enabled");
        Assert.IsTrue(entity.GraphQL.Enabled, "GraphQL expected to be enabled");
        Assert.AreEqual(1, entity.Permissions.Length);
        Assert.AreEqual("anonymous", entity.Permissions[0].Role);
        Assert.AreEqual(1, entity.Permissions[0].Actions.Length);
        Assert.AreEqual(EntityActionOperation.All, entity.Permissions[0].Actions[0].Action);
        Assert.IsNull(entity.Mappings);
        Assert.IsNull(entity.Relationships);
    }

    /// <summary>
    /// Test the exact config json generated to verify adding a new Entity without IEnumerable options.
    /// </summary>
    [TestMethod]
    public Task TestConfigGeneratedAfterAddingEntityWithoutIEnumerables()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql", "--connection-string", SAMPLE_TEST_CONN_STRING,
            "--set-session-context", "true" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        string[] addArgs = { "add", "book", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:*" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);
        return Verify(updatedRuntimeConfig);
    }

    /// <summary>
    /// Test the exact config json generated to verify adding source as stored-procedure.
    /// </summary>
    [TestMethod]
    public Task TestConfigGeneratedAfterAddingEntityWithSourceAsStoredProcedure()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql",
            "--host-mode", "Development", "--connection-string", SAMPLE_TEST_CONN_STRING, "--set-session-context", "true" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        string[] addArgs = { "add", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:execute", "--source.type", "stored-procedure", "--source.params", "param1:123,param2:hello,param3:true" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);
        return Verify(updatedRuntimeConfig);
    }

    /// <summary>
    /// Validate update command for stored procedures by verifying the config json generated
    /// </summary>
    [TestMethod]
    public Task TestConfigGeneratedAfterUpdatingEntityWithSourceAsStoredProcedure()
    {
        string runtimeConfigJson = AddPropertiesToJson(INITIAL_CONFIG, SINGLE_ENTITY_WITH_STORED_PROCEDURE);

        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, runtimeConfigJson);

        // args for update command to update the source name from "s001.book" to "dbo.books"
        string[] updateArgs = { "update", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "dbo.books" };
        _ = Program.Execute(updateArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig), "Failed to load config.");
        Entity entity = runtimeConfig.Entities["MyEntity"];
        return Verify(entity);
    }

    /// <summary>
    /// Validates the config json generated when a stored procedure is added with both
    /// --rest.methods and --graphql.operation options.
    /// </summary>
    [TestMethod]
    public Task TestAddingStoredProcedureWithRestMethodsAndGraphQLOperations()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql",
            "--host-mode", "Development", "--connection-string", SAMPLE_TEST_CONN_STRING, "--set-session-context", "true" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        string[] addArgs = { "add", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:execute", "--source.type", "stored-procedure", "--source.params", "param1:123,param2:hello,param3:true", "--rest.methods", "post,put,patch", "--graphql.operation", "query" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);
        return Verify(updatedRuntimeConfig);
    }

    /// <summary>
    /// Validates that CLI execution of the add/update commands results in a stored procedure entity
    /// with explicit rest method GET and GraphQL endpoint disabled.
    /// </summary>
    [TestMethod]
    public Task TestUpdatingStoredProcedureWithRestMethodsAndGraphQLOperations()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql",
            "--host-mode", "Development", "--connection-string", SAMPLE_TEST_CONN_STRING, "--set-session-context", "true" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities

        string[] addArgs = { "add", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:execute", "--source.type", "stored-procedure", "--source.params", "param1:123,param2:hello,param3:true", "--rest.methods", "post,put,patch", "--graphql.operation", "query" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);

        string[] updateArgs = { "update", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--rest.methods", "get", "--graphql", "false" };
        Program.Execute(updateArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig2));
        Assert.AreNotSame(updatedRuntimeConfig, updatedRuntimeConfig2);
        return Verify(updatedRuntimeConfig2);
    }

    /// <summary>
    /// Test the exact config json generated to verify adding a new Entity with default source type and given key-fields.
    /// </summary>
    [TestMethod]
    public Task TestConfigGeneratedAfterAddingEntityWithSourceWithDefaultType()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql", "--host-mode", "Development",
            "--connection-string", SAMPLE_TEST_CONN_STRING, "--set-session-context", "true"  };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities
        string[] addArgs = { "add", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:*", "--source.key-fields", "id,name" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);
        return Verify(updatedRuntimeConfig);
    }

    /// <summary>
    /// Test to verify updating an existing Entity.
    /// It tests updating permissions as well as relationship
    /// </summary>
    [TestMethod]
    public void TestUpdateEntity()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type",
                              "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));

        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities

        string[] addArgs = {"add", "todo", "-c", TEST_RUNTIME_CONFIG_FILE,
                            "--source", "s001.todo", "--rest", "todo",
                            "--graphql", "todo", "--permissions", "anonymous:*"};
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? addRuntimeConfig));
        Assert.IsNotNull(addRuntimeConfig);
        Assert.AreEqual(1, addRuntimeConfig.Entities.Count()); // 1 new entity added

        // Adding another entity
        //
        string[] addArgs_2 = {"add", "books", "-c", TEST_RUNTIME_CONFIG_FILE,
                            "--source", "s001.books", "--rest", "books",
                            "--graphql", "books", "--permissions", "anonymous:*"};
        Program.Execute(addArgs_2, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? addRuntimeConfig2));
        Assert.IsNotNull(addRuntimeConfig2);
        Assert.AreEqual(2, addRuntimeConfig2.Entities.Count()); // 1 more entity added

        string[] updateArgs = {"update", "todo", "-c", TEST_RUNTIME_CONFIG_FILE,
                                "--source", "s001.todos","--graphql", "true",
                                "--permissions", "anonymous:create,delete",
                                "--fields.include", "id,content", "--fields.exclude", "rating,level",
                                "--relationship", "r1", "--cardinality", "one",
                                "--target.entity", "books", "--relationship.fields", "id:book_id",
                                "--linking.object", "todo_books",
                                "--linking.source.fields", "todo_id",
                                "--linking.target.fields", "id",
                                "--map", "id:identity,name:Company Name"};
        Program.Execute(updateArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updateRuntimeConfig));
        Assert.IsNotNull(updateRuntimeConfig);
        Assert.AreEqual(TEST_ENV_CONN_STRING, updateRuntimeConfig.DataSource!.ConnectionString);
        Assert.AreEqual(2, updateRuntimeConfig.Entities.Count()); // No new entity added

        Assert.IsTrue(updateRuntimeConfig.Entities.ContainsKey("todo"));
        Entity entity = updateRuntimeConfig.Entities["todo"];
        Assert.AreEqual("/todo", entity.Rest.Path);
        Assert.IsNotNull(entity.GraphQL);
        Assert.IsTrue(entity.GraphQL.Enabled);
        //The value in entity.GraphQL is true/false, we expect the serialization to be a string.
        Assert.AreEqual(true, entity.GraphQL.Enabled);
        Assert.AreEqual(1, entity.Permissions.Length);
        Assert.AreEqual("anonymous", entity.Permissions[0].Role);
        Assert.AreEqual(4, entity.Permissions[0].Actions.Length);
        //Only create and delete are updated.
        EntityAction action = entity.Permissions[0].Actions.First(a => a.Action == EntityActionOperation.Create);
        Assert.AreEqual(2, action.Fields?.Include?.Count);
        Assert.AreEqual(2, action.Fields?.Exclude?.Count);
        Assert.IsTrue(action.Fields?.Include?.Contains("id"));
        Assert.IsTrue(action.Fields?.Include?.Contains("content"));
        Assert.IsTrue(action.Fields?.Exclude?.Contains("rating"));
        Assert.IsTrue(action.Fields?.Exclude?.Contains("level"));

        action = entity.Permissions[0].Actions.First(a => a.Action == EntityActionOperation.Delete);
        Assert.AreEqual(2, action.Fields?.Include?.Count);
        Assert.AreEqual(2, action.Fields?.Exclude?.Count);
        Assert.IsTrue(action.Fields?.Include?.Contains("id"));
        Assert.IsTrue(action.Fields?.Include?.Contains("content"));
        Assert.IsTrue(action.Fields?.Exclude?.Contains("rating"));
        Assert.IsTrue(action.Fields?.Exclude?.Contains("level"));

        action = entity.Permissions[0].Actions.First(a => a.Action == EntityActionOperation.Read);
        Assert.IsNull(action.Fields?.Include);
        Assert.IsNull(action.Fields?.Exclude);

        action = entity.Permissions[0].Actions.First(a => a.Action == EntityActionOperation.Update);
        Assert.IsNull(action.Fields?.Include);
        Assert.IsNull(action.Fields?.Exclude);

        Assert.IsTrue(entity.Relationships!.ContainsKey("r1"));
        EntityRelationship relationship = entity.Relationships["r1"];
        Assert.AreEqual(1, entity.Relationships.Count);
        Assert.AreEqual(Cardinality.One, relationship.Cardinality);
        Assert.AreEqual("books", relationship.TargetEntity);
        Assert.AreEqual("todo_books", relationship.LinkingObject);
        CollectionAssert.AreEqual(new string[] { "id" }, relationship.SourceFields);
        CollectionAssert.AreEqual(new string[] { "book_id" }, relationship.TargetFields);
        CollectionAssert.AreEqual(new string[] { "todo_id" }, relationship.LinkingSourceFields);
        CollectionAssert.AreEqual(new string[] { "id" }, relationship.LinkingTargetFields);

        Assert.IsNotNull(entity.Fields);
        Assert.AreEqual(2, entity.Fields.Count);
        Assert.AreEqual(entity.Fields[0].Alias, "identity");
        Assert.AreEqual(entity.Fields[1].Alias, "Company Name");
        Assert.IsNull(entity.Mappings);
    }

    /// <summary>
    /// Validates the updation of REST Methods for a stored procedure entity
    /// </summary>
    [TestMethod]
    public Task TestUpdatingStoredProcedureWithRestMethods()
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql",
            "--host-mode", "Development", "--connection-string", SAMPLE_TEST_CONN_STRING, "--set-session-context", "true" };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);
        Assert.AreEqual(0, runtimeConfig.Entities.Count()); // No entities

        string[] addArgs = { "add", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--source", "s001.book", "--permissions", "anonymous:execute", "--source.type", "stored-procedure", "--source.params", "param1:123,param2:hello,param3:true", "--rest.methods", "post,put,patch", "--graphql.operation", "query" };
        Program.Execute(addArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig));
        Assert.AreNotSame(runtimeConfig, updatedRuntimeConfig);

        string[] updateArgs = { "update", "MyEntity", "-c", TEST_RUNTIME_CONFIG_FILE, "--rest.methods", "get" };
        Program.Execute(updateArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedRuntimeConfig2));
        Assert.AreNotSame(updatedRuntimeConfig, updatedRuntimeConfig2);
        return Verify(updatedRuntimeConfig2);
    }

    /// <summary>
    /// Test to validate that the engine starts successfully when --verbose and --log-level
    /// options are used with the start command
    /// This test does not validate whether the engine logs messages at the specified log level
    /// </summary>
    /// <param name="logLevelOption">Log level options</param>
    [DataTestMethod]
    [DataRow("", DisplayName = "No logging from command line.")]
    [DataRow("--verbose", DisplayName = "Verbose logging from command line.")]
    [DataRow("--log-level 0", DisplayName = "LogLevel 0 from command line.")]
    [DataRow("--log-level 1", DisplayName = "LogLevel 1 from command line.")]
    [DataRow("--log-level 2", DisplayName = "LogLevel 2 from command line.")]
    [DataRow("--log-level Trace", DisplayName = "LogLevel Trace from command line.")]
    [DataRow("--log-level Debug", DisplayName = "LogLevel Debug from command line.")]
    [DataRow("--log-level Information", DisplayName = "LogLevel Information from command line.")]
    [DataRow("--log-level tRace", DisplayName = "Case sensitivity: LogLevel Trace from command line.")]
    [DataRow("--log-level DebUG", DisplayName = "Case sensitivity: LogLevel Debug from command line.")]
    [DataRow("--log-level information", DisplayName = "Case sensitivity: LogLevel Information from command line.")]
    [DataRow("--LogLevel 0", DisplayName = "Case sensitivity: LogLevel 0 legacy from command line.")]
    [DataRow("--LogLevel information", DisplayName = "Case sensitivity: LogLevel Information legacy from command line.")]
    public void TestEngineStartUpWithVerboseAndLogLevelOptions(string logLevelOption)
    {
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        using Process process = ExecuteDabCommand(
            command: $"start --config {TEST_RUNTIME_CONFIG_FILE}",
            logLevelOption
        );

        string? output = process.StandardOutput.ReadLine();
        Assert.IsNotNull(output);
        StringAssert.Contains(output, $"{Program.PRODUCT_NAME} {ProductInfo.GetProductVersion()}", StringComparison.Ordinal);
        output = process.StandardOutput.ReadLine();
        process.Kill();
        Assert.IsNotNull(output);
        StringAssert.Contains(output, $"User provided config file: {TEST_RUNTIME_CONFIG_FILE}", StringComparison.Ordinal);
    }

    /// <summary>
    /// Test to validate that the engine starts successfully when --log-level is set to Warning
    /// or above. At these levels, CLI phase messages (logged at Information) are suppressed,
    /// so no stdout output with message 'info' is expected during the CLI phase.
    /// </summary>
    /// <param name="logLevelOption">Log level options</param>
    [DataTestMethod]
    [DataRow("3", DisplayName = "LogLevel 3 from command line.")]
    [DataRow("4", DisplayName = "LogLevel 4 from command line.")]
    [DataRow("5", DisplayName = "LogLevel 5 from command line.")]
    [DataRow("Warning", DisplayName = "LogLevel Warning from command line.")]
    [DataRow("Error", DisplayName = "LogLevel Error from command line.")]
    [DataRow("Critical", DisplayName = "LogLevel Critical from command line.")]
    [DataRow("waRNing", DisplayName = "Case sensitivity: LogLevel Warning from command line.")]
    [DataRow("eRROR", DisplayName = "Case sensitivity: LogLevel Error from command line.")]
    [DataRow("CrItIcal", DisplayName = "Case sensitivity: LogLevel Critical from command line.")]
    public async Task TestEngineStartUpWithHighLogLevelOptions(string logLevelOption)
    {
        StringLogger logger = new();
        StringWriter consoleOutput = new();
        Console.SetOut(consoleOutput);

        string[] args = { "start", "--config", TEST_RUNTIME_CONFIG_FILE, "--log-level", logLevelOption };
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        // Run Program.Execute on a background task because StartEngine blocks until the host shuts down.
        Task engineTask = Task.Run(() => Program.Execute(args, logger, _fileSystem!, _runtimeConfigLoader!));

        // Wait for the CLI to set up the proper LogLevel.
        await Task.Delay(TimeSpan.FromSeconds(5));

        string engineStdOut = consoleOutput.ToString();
        Assert.IsNotNull(engineStdOut);
        Assert.IsFalse(engineStdOut.Contains("info"), $"Expected no 'info' outputs at LogLevel {logLevelOption}, but got: {engineStdOut}");
    }

    /// <summary>
    /// Test to validate that the engine starts successfully when --log-level is set to None.
    /// At these levels, CLI phase messages (logged at Information) are suppressed,
    /// so no stdout output is expected during the CLI phase.
    /// </summary>
    /// <param name="logLevelOption">Log level options</param>
    [DataTestMethod]
    [DataRow("6", DisplayName = "LogLevel 6 from command line.")]
    [DataRow("None", DisplayName = "LogLevel None from command line.")]
    [DataRow("NONE", DisplayName = "Case sensitivity: LogLevel None from command line.")]
    public async Task TestEngineStartUpWithLogLevelNone(string logLevelOption)
    {
        StringLogger logger = new();
        StringWriter consoleOutput = new();
        Console.SetOut(consoleOutput);

        string[] args = { "start", "--config", TEST_RUNTIME_CONFIG_FILE, "--log-level", logLevelOption };
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        // Run Program.Execute on a background task because StartEngine blocks until the host shuts down.
        Task engineTask = Task.Run(() => Program.Execute(args, logger, _fileSystem!, _runtimeConfigLoader!));

        // Wait for the CLI to set up the proper LogLevel.
        await Task.Delay(TimeSpan.FromSeconds(5));

        string engineStdOut = consoleOutput.ToString();
        Assert.IsTrue(string.IsNullOrEmpty(engineStdOut), $"Expected no output at LogLevel {logLevelOption}, but got: {engineStdOut}");
    }

    /// <summary>
    /// Validates that `dab start` correctly sets <see cref="Startup.IsCliOverriding"/>
    /// based on whether the --log-level CLI flag is provided.
    ///
    /// When the --log-level flag is provided, IsCliOverriding should be true.
    /// When the --log-level flag is omitted (log level comes from the config file), IsCliOverriding should be false.
    /// </summary>
    /// <param name="cliLogLevel">The --log-level CLI flag value, or null to omit the flag.</param>
    /// <param name="expectedIsOverridden">Expected value of Startup.IsCliOverriding.</param>
    [DataTestMethod]
    [DataRow(null, false, DisplayName = "IsCliOverriding is false")]
    [DataRow(LogLevel.Error, true, DisplayName = "IsCliOverriding is true")]
    public void TestStartCommandResolvesLogLevelFromConfigOrFlag(
        LogLevel? cliLogLevel,
        bool expectedIsOverridden)
    {
        string baseConfig = @"
        {
            ""$schema"": """ + DAB_DRAFT_SCHEMA_TEST_PATH + @""",
            ""data-source"": {
                ""database-type"": ""mssql"",
                ""connection-string"": """ + SAMPLE_TEST_CONN_STRING + @"""
            },
            ""runtime"": {
                ""rest"": {
                    ""path"": ""/api"",
                    ""enabled"": true
                },
                ""graphql"": {
                    ""path"": ""/graphql"",
                    ""enabled"": true,
                    ""allow-introspection"": true
                },
                ""host"": {
                    ""mode"": ""development"",
                    ""cors"": {
                        ""origins"": [],
                        ""allow-credentials"": false
                    },
                    ""authentication"": {
                        ""provider"": ""Unauthenticated""
                    }
                },
                ""telemetry"": {
                    ""log-level"": {
                        ""Azure.DataApiBuilder.Core.Services.ISqlMetadataProvider"": ""Information"",
                        ""Azure.DataApiBuilder.Core"": ""Debug"",
                        ""Azure.DataApiBuilder.Service.Controllers.RestController"": ""Error"",
                        ""default"": ""Warning""
                    }
                }
            },
            ""entities"": {}
        }";

        // Merge in an entity so the config is not rejected for having an empty entities section.
        string configWithLogLevel = AddPropertiesToJson(baseConfig, BASIC_ENTITY_WITH_ANONYMOUS_ROLE);
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, configWithLogLevel);

        // Mirrors the args `dab start` passes to the engine: --log-level only when given on the CLI.
        List<string> engineArgs = new() { "--ConfigFileName", TEST_RUNTIME_CONFIG_FILE };
        if (cliLogLevel is not null)
        {
            engineArgs.Add("--log-level");
            engineArgs.Add(cliLogLevel.Value.ToString());
        }

        // Seed the opposite value so a stale static from another test cannot satisfy the assertion.
        Startup.IsCliOverriding = !expectedIsOverridden;
        Azure.DataApiBuilder.Service.Program.InitializeLogLevel(engineArgs.ToArray(), runMcpStdio: false);

        Assert.AreEqual(expectedIsOverridden, Startup.IsCliOverriding);
    }

    /// <summary>
    /// Runs the production `dab start` path (<see cref="TryStartEngineWithOptions"/>) against a config that sets
    /// its own log level, and validates the engine only treats the level as a CLI override when --log-level was
    /// passed on the command line. Guards against the CLI forwarding the configured level as --log-level.
    /// </summary>
    /// <param name="cliLogLevel">The --log-level CLI flag value, or null to omit the flag.</param>
    /// <param name="expectedIsCliOverriding">Expected value of Startup.IsCliOverriding.</param>
    [DataTestMethod]
    [DataRow(null, false, DisplayName = "Config-only log level is not forwarded as a CLI override")]
    [DataRow(LogLevel.Error, true, DisplayName = "--log-level flag is forwarded as a CLI override")]
    public void TestStartCommandForwardsLogLevelOnlyWhenProvidedOnCli(
        LogLevel? cliLogLevel,
        bool expectedIsCliOverriding)
    {
        string configWithEntity = AddPropertiesToJson(INITIAL_CONFIG, BASIC_ENTITY_WITH_ANONYMOUS_ROLE);
        string configWithLogLevel = AddPropertiesToJson(configWithEntity, @"{ ""runtime"": { ""telemetry"": { ""log-level"": { ""default"": ""Warning"" } } } }");
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, configWithLogLevel);

        StartOptions options = new(
            verbose: false,
            logLevel: cliLogLevel,
            isHttpsRedirectionDisabled: false,
            mcpStdio: false,
            mcpRole: null,
            logLevelLegacy: null,
            config: TEST_RUNTIME_CONFIG_FILE);

        // Seed the opposite value so the assertion can only pass once the engine has parsed the CLI-built args.
        Startup.IsCliOverriding = !expectedIsCliOverriding;

        // Resolve the log level from the args the CLI built, as StartEngine does first, without launching a host.
        string[]? engineArgs = null;
        bool reachedEngineStart = TryStartEngineWithOptions(options, _runtimeConfigLoader!, _fileSystem!, startEngine: args =>
        {
            engineArgs = args;
            Azure.DataApiBuilder.Service.Program.InitializeLogLevel(args, runMcpStdio: false);
            return true;
        });

        Assert.IsTrue(reachedEngineStart, "The CLI should have reached the engine-start step.");
        Assert.AreEqual(expectedIsCliOverriding, engineArgs!.Contains("--log-level"), $"Unexpected engine args: {string.Join(' ', engineArgs!)}");

        // The CLI tracks a config-driven level separately; it must not also be reported as a CLI override.
        Assert.AreEqual(!expectedIsCliOverriding, Utils.IsConfigOverriding, "Config-driven log level tracking is incorrect.");
        Assert.AreEqual(expectedIsCliOverriding, Startup.IsCliOverriding, "The engine resolved an unexpected CLI override state from the args built by `dab start`.");
    }

    /// <summary>
    /// Validates that valid usage of verbs and associated options produce exit code 0 (CliReturnCode.SUCCESS).
    /// Verifies that explicitly implemented verbs (add, update, init, start) and appropriately
    /// supplied options produce exit code 0.
    /// Verifies that non-explicitly implemented DAB CLI options `--help` and `--version` produce exit code 0.
    /// init --config "dab-config.MsSql.json" --database-type mssql --connection-string "InvalidConnectionString"
    /// </summary>
    [DataTestMethod]
    [DataRow(new string[] { "--version" }, DisplayName = "Checking version.")]
    [DataRow(new string[] { "--help" }, DisplayName = "Valid verbs with help.")]
    [DataRow(new string[] { "add", "--help" }, DisplayName = "Valid options with help.")]
    [DataRow(new string[] { "init", "--database-type", "mssql", "-c", TEST_RUNTIME_CONFIG_FILE }, DisplayName = "Valid verb with supported option.")]
    public void ValidVerbsAndOptionsReturnZero(string[] cliArguments)
    {
        Assert.AreEqual(expected: CliReturnCode.SUCCESS, actual: Program.Execute(cliArguments, _cliLogger!, _fileSystem!, _runtimeConfigLoader!));
    }

    /// <summary>
    /// Validates that invalid verbs and options produce exit code -1 (CliReturnCode.GENERAL_ERROR).
    /// </summary>
    /// <param name="cliArguments">cli verbs, options, and option values</param>
    [DataTestMethod]
    [DataRow(new string[] { "--remove-telemetry" }, DisplayName = "Usage of non-existent verb remove-telemetry")]
    [DataRow(new string[] { "--initialize" }, DisplayName = "Usage of invalid verb (longform of init not supported) initialize")]
    [DataRow(new string[] { "init", "--database-name", "mssql" }, DisplayName = "Invalid init options database-name")]
    public void InvalidVerbsAndOptionsReturnNonZeroExitCode(string[] cliArguments)
    {
        Assert.AreEqual(expected: CliReturnCode.GENERAL_ERROR, actual: Program.Execute(cliArguments, _cliLogger!, _fileSystem!, _runtimeConfigLoader!));
    }

    /// <summary>
    /// Usage of valid verbs and options with values triggering exceptions should produce a non-zero exit code.
    /// - File read/write issues when reading/writing to the config file.
    /// - DAB engine failure.
    /// </summary>
    /// <param name="cliArguments">cli verbs, options, and option values</param>
    [DataTestMethod]
    [DataRow(new string[] { "init", "--config", "dab-config-empty.json", "--database-type", "mssql", "--connection-string", "SampleValue" },
 DisplayName = "Config file value used already exists on the file system and results in init failure.")]
    [DataRow(new string[] { "start", "--config", "dab-config-empty.json" }, DisplayName = "Config file value used is empty and engine startup fails")]
    public void CliAndEngineFailuresReturnNonZeroExitCode(string[] cliArguments)
    {
        Assert.AreEqual(expected: CliReturnCode.GENERAL_ERROR, actual: Program.Execute(cliArguments, _cliLogger!, _fileSystem!, _runtimeConfigLoader!));
    }

    /// <summary>
    /// Test to verify that if entity is not specified in the add/update
    /// command, a custom (more user friendly) message is displayed.
    /// NOTE: Below order of execution is important, changing the order for DataRow might result in test failures.
    /// The below order makes sure entity is added before update.
    /// </summary>
    [DataRow("add", "", "-s my_entity --permissions anonymous:create", false)]
    [DataRow("add", "MyEntity", "-s my_entity --permissions anonymous:create", true)]
    [DataRow("update", "", "-s my_entity --permissions authenticate:*", false)]
    [DataRow("update", "MyEntity", "-s my_entity --permissions authenticate:*", true)]
    [DataTestMethod]
    public void TestMissingEntityFromCommand(
        string command,
        string entityName,
        string flags,
        bool expectSuccess)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql" };
        StringLogger logger = new();
        Program.Execute(initArgs, logger, _fileSystem!, _runtimeConfigLoader!);

        logger = new();
        string[] args = $"{command} {entityName} -c {TEST_RUNTIME_CONFIG_FILE} {flags}".Split(' ');
        Program.Execute(args, logger, _fileSystem!, _runtimeConfigLoader!);

        if (!expectSuccess)
        {
            string output = logger.GetLog();
            StringAssert.Contains(output, $"Entity name is missing. Usage: dab {command} [entity-name] [{command}-options]", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Test to verify that help writer window generates output on the console.
    /// Every test here validates that the first line of the output contains the product name and version.
    /// </summary>
    [DataTestMethod]
    [DataRow("", "", new string[] { "ERROR" }, DisplayName = "No flags provided.")]
    [DataRow("initialize", "", new string[] { "ERROR", "Verb 'initialize' is not recognized." }, DisplayName = "Wrong Command provided.")]
    [DataRow("", "--help", new string[] { "init", "add", "update", "start" }, DisplayName = "Checking output for --help.")]
    public void TestHelpWriterOutput(string command, string flags, string[] expectedOutputArray)
    {
        using Process process = ExecuteDabCommand(command, flags);

        string? output = process.StandardOutput.ReadToEnd();
        Assert.IsNotNull(output);
        StringAssert.Contains(output, $"{Program.PRODUCT_NAME} {ProductInfo.GetProductVersion(includeCommitHash: true)}", StringComparison.Ordinal);

        foreach (string expectedOutput in expectedOutputArray)
        {
            StringAssert.Contains(output, expectedOutput, StringComparison.Ordinal);
        }

        process.Kill();
    }

    /// <summary>
    /// When CLI is started via: dab --version, it should print the version number
    /// which includes the commit hash. For example:
    /// Microsoft.DataApiBuilder 0.12+2d181463e5dd46cf77fea31b7295c4e02e8ef031
    /// </summary>
    [TestMethod]
    public void TestVersionHasBuildHash()
    {
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        using Process process = ExecuteDabCommand(
            command: string.Empty,
            flags: $"--config {TEST_RUNTIME_CONFIG_FILE} --version"
        );

        string? output = process.StandardOutput.ReadLine();
        Assert.IsNotNull(output);

        // Check that the build hash is returned as part of the version number.
        string[] versionParts = output.Split('+');
        Assert.AreEqual(2, versionParts.Length, "Build hash not returned as part of version number.");
        Assert.AreEqual(40, versionParts[1].Length, "Build hash is not of expected length.");

        process.Kill();
    }

    /// <summary>
    /// For valid CLI commands (Valid verbs and options) validate that the correct
    /// version is logged (without commit hash) and that the config file name is printed to console.
    /// </summary>
    [DataRow("init", "--database-type mssql", DisplayName = "Version printed with valid command init.")]
    [DataRow("add", "MyEntity -s my_entity --permissions \"anonymous:*\"", DisplayName = "Version printed with valid command add.")]
    [DataRow("update", "MyEntity -s my_entity", DisplayName = "Version printed with valid command update.")]
    [DataRow("start", "", DisplayName = "Version printed with valid command start.")]
    [DataTestMethod]
    public void ValidCliVerbsAndOptions_DisplayVersionAndConfigFileName(
        string command,
        string options)
    {
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        using Process process = ExecuteDabCommand(
            command: $"{command} ",
            flags: $"--config {TEST_RUNTIME_CONFIG_FILE} {options}"
        );

        string? output = process.StandardOutput.ReadLine();
        Assert.IsNotNull(output);

        // Version Info logged by dab irrespective of commands being parsed correctly.
        // When DAB CLI (CommandLineParser) detects that usage of parsable verbs and options, CommandLineParser
        // uses the options.Handler() method to display relevant info and process the command.
        // All options.Handler() methods print the version without commit hash.
        StringAssert.Contains(output, $"{Program.PRODUCT_NAME} {ProductInfo.GetProductVersion()}", StringComparison.Ordinal);
        output = process.StandardOutput.ReadLine();
        StringAssert.Contains(output, TEST_RUNTIME_CONFIG_FILE, StringComparison.Ordinal);

        process.Kill();
    }

    /// <summary>
    /// Validate that the DAB CLI logs the correct version (with commit hash) to the console
    /// when invalid verbs, '--version', or '--help' are used.
    /// Console Output:
    /// Microsoft.DataApiBuilder 0.12+5009b8720409ab321fd8cd19c716835528c8385b
    /// </summary>
    [DataRow("", "--version", DisplayName = "Checking dab version with --version.")]
    [DataRow("", "--help", DisplayName = "Checking version through --help option.")]
    [DataRow("edit", "--new-option", DisplayName = "Version printed with invalid command edit.")]
    [DataTestMethod]
    public void InvalidCliVerbsAndOptions_DisplayVersionWithCommitHashAndConfigFileName(
        string command,
        string options)
    {
        _fileSystem!.File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, INITIAL_CONFIG);

        using Process process = ExecuteDabCommand(
            command: $"{command} ",
            flags: $"--config {TEST_RUNTIME_CONFIG_FILE} {options}"
        );

        string? output = process.StandardOutput.ReadLine();
        Assert.IsNotNull(output);

        // Version Info logged by dab irrespective of commands being parsed correctly.
        // When DAB CLI (CommandLineParser) detects that usage includes --version, --help, or invalid verbs/options,
        // CommandLineParser's default HelpWriter is used to display the version and help information.
        // Because the HelpWriter uses fileVersionInfo.ProductVersion, the version includes the commit hash.
        StringAssert.Contains(output, $"{Program.PRODUCT_NAME} {ProductInfo.GetProductVersion(includeCommitHash: true)}", StringComparison.Ordinal);

        process.Kill();
    }

    /// <summary>
    /// Test to verify that any parsing errors in the config
    /// are caught before starting the engine.
    /// Ignoring due to deadlocks when attempting to read Standard.Output
    /// and Standard.Error. A fix will come in a follow-up PR.
    /// </summary>
    [DataRow(INITIAL_CONFIG, BASIC_ENTITY_WITH_ANONYMOUS_ROLE, true, DisplayName = "Correct Config")]
    [DataRow(INITIAL_CONFIG, SINGLE_ENTITY_WITH_INVALID_GRAPHQL_TYPE, false, DisplayName = "Invalid GraphQL type for entity")]
    [DataTestMethod, Ignore]
    public async Task TestExitOfRuntimeEngineWithInvalidConfig(
        string initialConfig,
        string entityDetails,
        bool expectSuccess)
    {
        string runtimeConfigJson = AddPropertiesToJson(initialConfig, entityDetails);
        File.WriteAllText(TEST_RUNTIME_CONFIG_FILE, runtimeConfigJson);
        using Process process = ExecuteDabCommand(
            command: "start",
            flags: $"--config {TEST_RUNTIME_CONFIG_FILE}"
        );
        string? output = await process.StandardOutput.ReadLineAsync();
        Assert.IsNotNull(output);
        StringAssert.Contains(output, $"{Program.PRODUCT_NAME} {ProductInfo.GetProductVersion(includeCommitHash: true)}", StringComparison.Ordinal);

        output = await process.StandardOutput.ReadLineAsync();
        Assert.IsNotNull(output);
        StringAssert.Contains(output, $"User provided config file: {TEST_RUNTIME_CONFIG_FILE}", StringComparison.Ordinal);

        if (expectSuccess)
        {
            output = await process.StandardOutput.ReadLineAsync();
            Assert.IsNotNull(output);
            StringAssert.Contains(output, $"Found config file: {TEST_RUNTIME_CONFIG_FILE}", StringComparison.Ordinal);

            output = await process.StandardOutput.ReadLineAsync();
            Assert.IsNotNull(output);
            StringAssert.Contains(output, $"Setting default minimum LogLevel:", StringComparison.Ordinal);
        }
        else
        {
            output = await process.StandardError.ReadLineAsync();
            Assert.IsNotNull(output);
            StringAssert.Contains(output, $"Deserialization of the configuration file failed.", StringComparison.Ordinal);

            output = await process.StandardOutput.ReadLineAsync();
            Assert.IsNotNull(output);
            StringAssert.Contains(output, $"Failed to start the engine.", StringComparison.Ordinal);
        }

        process.Kill();
    }

    /// <summary>
    /// Test to verify that when base-route is configured, the runtime config is only successfully generated when the
    /// authentication provider is Static Web Apps.
    /// </summary>
    /// <param name="authProvider">Authentication provider specified for the runtime.</param>
    /// <param name="isExceptionExpected">Whether an exception is expected as a result of test run.</param>
    [DataTestMethod]
    [DataRow("StaticWebApps", false)]
    [DataRow("AppService", true)]
    [DataRow("AzureAD", true)]
    [DataRow("EntraID", true)]
    [DataRow("Unauthenticated", true)]
    public void TestBaseRouteIsConfigurableForSWA(string authProvider, bool isExceptionExpected)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type", "mssql",
            "--connection-string", SAMPLE_TEST_CONN_STRING, "--auth.provider", authProvider, "--runtime.base-route", "base-route" };

        if (!Enum.TryParse(authProvider, ignoreCase: true, out EasyAuthType _) &&
            !authProvider.Equals("Unauthenticated", StringComparison.OrdinalIgnoreCase) &&
            !authProvider.Equals("Simulator", StringComparison.OrdinalIgnoreCase))
        {
            string[] audIssuers = { "--auth.audience", "aud-xxx", "--auth.issuer", "issuer-xxx" };
            initArgs = initArgs.Concat(audIssuers).ToArray();
        }

        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        if (isExceptionExpected)
        {
            Assert.IsFalse(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
            Assert.IsNull(runtimeConfig);
        }
        else
        {
            Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
            Assert.IsNotNull(runtimeConfig);
            Assert.IsNotNull(runtimeConfig.Runtime);
            Assert.AreEqual("/base-route", runtimeConfig.Runtime.BaseRoute);
        }
    }

    [DataTestMethod]
    [DataRow(ApiType.REST, false, false, true, true, DisplayName = "Validate that REST endpoint is enabled when both enabled and disabled options are omitted from the init command.")]
    [DataRow(ApiType.REST, false, true, true, true, DisplayName = "Validate that REST endpoint is enabled when enabled option is set to true and disabled option is omitted from the init command.")]
    [DataRow(ApiType.REST, true, false, true, false, DisplayName = "Validate that REST endpoint is disabled when enabled option is omitted and disabled option is included in the init command.")]
    [DataRow(ApiType.REST, true, true, false, false, DisplayName = "Validate that REST endpoint is disabled when enabled option is set to false and disabled option is included in the init command.")]
    [DataRow(ApiType.REST, true, true, true, true, true, DisplayName = "Validate that config generation fails when enabled and disabled options provide conflicting values for REST endpoint.")]
    [DataRow(ApiType.GraphQL, false, false, true, true, DisplayName = "Validate that GraphQL endpoint is enabled when both enabled and disabled options are omitted from the init command.")]
    [DataRow(ApiType.GraphQL, false, true, true, true, DisplayName = "Validate that GraphQL endpoint is enabled when enabled option is set to true and disabled option is omitted from the init command.")]
    [DataRow(ApiType.GraphQL, true, false, true, false, DisplayName = "Validate that GraphQL endpoint is disabled when enabled option is omitted and disabled option is included in the init command.")]
    [DataRow(ApiType.GraphQL, true, true, false, false, DisplayName = "Validate that GraphQL endpoint is disabled when enabled option is set to false and disabled option is included in the init command.")]
    [DataRow(ApiType.GraphQL, true, true, true, true, true, DisplayName = "Validate that config generation fails when enabled and disabled options provide conflicting values for GraphQL endpoint.")]
    [DataRow(ApiType.MCP, false, false, true, true, DisplayName = "Validate that MCP endpoint is enabled when both enabled and disabled options are omitted from the init command.")]
    [DataRow(ApiType.MCP, false, true, true, true, DisplayName = "Validate that MCP endpoint is enabled when enabled option is set to true and disabled option is omitted from the init command.")]
    [DataRow(ApiType.MCP, true, false, true, false, DisplayName = "Validate that MCP endpoint is disabled when enabled option is omitted and disabled option is included in the init command.")]
    [DataRow(ApiType.MCP, true, true, false, false, DisplayName = "Validate that MCP endpoint is disabled when enabled option is set to false and disabled option is included in the init command.")]
    [DataRow(ApiType.MCP, true, true, true, true, true, DisplayName = "Validate that config generation fails when enabled and disabled options provide conflicting values for MCP endpoint.")]
    public void TestEnabledDisabledFlagsForApis(
        ApiType apiType,
        bool includeDisabledFlag,
        bool includeEnabledFlag,
        bool enabledFlagValue,
        bool expectedEnabledFlagValueInConfig,
        bool isExceptionExpected = false)
    {
        string apiName = apiType.ToString().ToLower();
        string disabledFlag = $"--{apiName}.disabled";
        string enabledFlag = $"--{apiName}.enabled";

        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--database-type", "mssql", "--connection-string", SAMPLE_TEST_CONN_STRING };

        string[] enabledDisabledArgs = { };

        if (includeDisabledFlag)
        {
            enabledDisabledArgs = enabledDisabledArgs.Append(disabledFlag).ToArray();
        }

        if (includeEnabledFlag)
        {
            enabledDisabledArgs = enabledDisabledArgs.Append(enabledFlag).ToArray();
            enabledDisabledArgs = enabledDisabledArgs.Append(enabledFlagValue.ToString()).ToArray();
        }

        initArgs = initArgs.Concat(enabledDisabledArgs).ToArray();
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);
        if (isExceptionExpected)
        {
            Assert.IsFalse(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
            Assert.IsNull(runtimeConfig);
        }
        else
        {
            Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
            Assert.IsNotNull(runtimeConfig);

            if (apiType is ApiType.REST)
            {
                Assert.IsNotNull(runtimeConfig.Runtime);
                Assert.IsNotNull(runtimeConfig.Runtime.Rest);
                Assert.AreEqual(expectedEnabledFlagValueInConfig, runtimeConfig.Runtime.Rest.Enabled);
            }
            else if (apiType is ApiType.GraphQL)
            {
                Assert.IsNotNull(runtimeConfig.Runtime);
                Assert.IsNotNull(runtimeConfig.Runtime.GraphQL);
                Assert.AreEqual(expectedEnabledFlagValueInConfig, runtimeConfig.Runtime.GraphQL.Enabled);
            }
            else if (apiType is ApiType.MCP)
            {
                Assert.IsNotNull(runtimeConfig.Runtime);
                Assert.IsNotNull(runtimeConfig.Runtime.Mcp);
                Assert.AreEqual(expectedEnabledFlagValueInConfig, runtimeConfig.Runtime.Mcp.Enabled);
            }
            else
            {
                Assert.Fail($"Unexpected ApiType value '{apiType}' in test.");
            }
        }
    }

    /// <summary>
    /// Test to validate that whenever the option rest.request-body-strict is included in the init command,
    /// the runtimeconfig is initialized with the appropriate value of the above option in the rest runtime section, as it is assigned in the init command.
    /// When the above mentioned option is not included in the init command, the default behavior - that of not allowing any extraneous fields in request body, is observed.
    /// </summary>
    /// <param name="includeRestRequestBodyStrictFlag">Whether or not to include --rest.request-body-strict option in the init command.</param>
    /// <param name="isRequestBodyStrict">Value of the rest.request-body-strict option in the init command.</param>
    [DataTestMethod]
    [DataRow(true, false, DisplayName = "dab init command specifies --rest.request-body-strict as false - REST request body allows extraneous fields.")]
    [DataRow(true, true, DisplayName = "dab init command specifies --rest.request-body-strict as true - REST request body doesn't allow extraneous fields.")]
    [DataRow(false, false, DisplayName = "dab init command does not include --rest.request-body-strict flag. The default behavior is followed - REST request body allows extraneous fields.")]
    public void TestRestRequestBodyStrictMode(bool includeRestRequestBodyStrictFlag, bool isRequestBodyStrict)
    {
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type", "mssql",
            "--connection-string", SAMPLE_TEST_CONN_STRING};

        if (includeRestRequestBodyStrictFlag)
        {
            string[] restRequestBodyArgs = { "--rest.request-body-strict", isRequestBodyStrict.ToString() };
            initArgs = initArgs.Concat(restRequestBodyArgs).ToArray();
        }

        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig.Runtime);
        Assert.IsNotNull(runtimeConfig.Runtime.Rest);
        Assert.AreEqual(isRequestBodyStrict, runtimeConfig.Runtime.Rest.RequestBodyStrict);
    }

    /// <summary>
    /// Tests that the CLI can update the database type in the configuration file and is case insensitive.
    /// Command: dab configure --data-source.database-type {dbType}
    /// </summary>
    /// <param name="dbType">The database type to be set in the configuration.</param>
    /// <param name="isSuccess">Expected success or failure of the operation.</param>
    [DataTestMethod]
    [DataRow("mysql", true, DisplayName = "Successful update with a valid value for database type")]
    [DataRow("msql", false, DisplayName = "Failure as invalid value for database type")]
    [DataRow("postgres", false, DisplayName = "Failure as invalid value for database type for PostgreSQL")]
    [DataRow("POSTgreSQL", true, DisplayName = "Successful update with a valid value for database type for PostgreSQL with varying case")]
    public void TestUpdateDatabaseType(string dbType, bool isSuccess)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, "--data-source.database-type", dbType };
        int isError = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert
        Assert.AreEqual(isSuccess, isError == 0);
    }

    /// <summary>
    /// End-to-end test verifying that the corrected CLI option names for individual
    /// MCP DML tools (without the .enabled suffix) are correctly parsed by
    /// CommandLineParser and produce the expected config output.
    /// </summary>
    [DataTestMethod]
    [DataRow("--runtime.mcp.dml-tools.describe-entities", "true", DisplayName = "E2E: configure describe-entities via CLI")]
    [DataRow("--runtime.mcp.dml-tools.create-record", "false", DisplayName = "E2E: configure create-record via CLI")]
    [DataRow("--runtime.mcp.dml-tools.read-records", "true", DisplayName = "E2E: configure read-records via CLI")]
    [DataRow("--runtime.mcp.dml-tools.update-record", "true", DisplayName = "E2E: configure update-record via CLI")]
    [DataRow("--runtime.mcp.dml-tools.delete-record", "false", DisplayName = "E2E: configure delete-record via CLI")]
    [DataRow("--runtime.mcp.dml-tools.execute-entity", "true", DisplayName = "E2E: configure execute-entity via CLI")]
    [DataRow("--runtime.mcp.dml-tools.aggregate-records", "false", DisplayName = "E2E: configure aggregate-records via CLI")]
    public void TestConfigureIndividualDmlToolViaCli(string optionName, string value)
    {
        // Initialize the config file.
        string[] initArgs = { "init", "-c", TEST_RUNTIME_CONFIG_FILE, "--host-mode", "development", "--database-type",
            "mssql", "--connection-string", TEST_ENV_CONN_STRING };
        Program.Execute(initArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? runtimeConfig));
        Assert.IsNotNull(runtimeConfig);

        // Act: Run configure with the individual DML tool option through the full CLI parsing path.
        string[] runtimeArgs = { "configure", "-c", TEST_RUNTIME_CONFIG_FILE, optionName, value };
        int exitCode = Program.Execute(runtimeArgs, _cliLogger!, _fileSystem!, _runtimeConfigLoader!);

        // Assert: Command succeeds and the config contains MCP DML tools section.
        Assert.AreEqual(0, exitCode);
        Assert.IsTrue(_runtimeConfigLoader!.TryLoadConfig(TEST_RUNTIME_CONFIG_FILE, out RuntimeConfig? updatedConfig));
        Assert.IsNotNull(updatedConfig?.Runtime?.Mcp?.DmlTools);

        // Assert: Verify the correct property was set to the expected value.
        bool expectedValue = bool.Parse(value);
        DmlToolsConfig dmlTools = updatedConfig!.Runtime!.Mcp!.DmlTools!;
        bool? actualValue = optionName switch
        {
            "--runtime.mcp.dml-tools.describe-entities" => dmlTools.DescribeEntities,
            "--runtime.mcp.dml-tools.create-record" => dmlTools.CreateRecord,
            "--runtime.mcp.dml-tools.read-records" => dmlTools.ReadRecords,
            "--runtime.mcp.dml-tools.update-record" => dmlTools.UpdateRecord,
            "--runtime.mcp.dml-tools.delete-record" => dmlTools.DeleteRecord,
            "--runtime.mcp.dml-tools.execute-entity" => dmlTools.ExecuteEntity,
            "--runtime.mcp.dml-tools.aggregate-records" => dmlTools.AggregateRecords,
            _ => throw new ArgumentException($"Unknown option: {optionName}")
        };

        Assert.AreEqual(expectedValue, actualValue, $"Expected {optionName} to be {expectedValue} but was {actualValue}.");
    }
}
