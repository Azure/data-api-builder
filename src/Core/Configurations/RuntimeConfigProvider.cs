// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO.Abstractions;
using System.Net;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.NamingPolicies;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Config.Telemetry;
using Azure.DataApiBuilder.Core.Telemetry.Product;
using Azure.DataApiBuilder.Product;
using Azure.DataApiBuilder.Service.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Azure.DataApiBuilder.Core.Configurations;

/// <summary>
/// This class is responsible for exposing the runtime config to the rest of the service.
/// The <c>RuntimeConfigProvider</c> won't directly load the config, but will instead rely on the <see cref="FileSystemRuntimeConfigLoader"/> to do so.
/// </summary>
/// <remarks>
/// The <c>RuntimeConfigProvider</c> will maintain internal state of the config, and will only load it once.
///
/// This class should be treated as the owner of the config that is available within the service, and other classes
/// should not load the config directly, or maintain a reference to it, so that we can do hot-reloading by replacing
/// the config that is available from this type.
/// </remarks>
public class RuntimeConfigProvider : IDisposable
{
    public delegate Task<bool> RuntimeConfigLoadedHandler(RuntimeConfigProvider sender, RuntimeConfig config);

    public List<RuntimeConfigLoadedHandler> RuntimeConfigLoadedHandlers { get; } = new List<RuntimeConfigLoadedHandler>();

    // One engine-owned instance; never a process-global or customer telemetry provider.
    internal EngineTelemetrySession? ProductTelemetry
    {
        get;
        set
        {
            field = value;
            _configLoader.TelemetryCaptureEnabled = () => value?.IsEnabled == true;
        }
    }

    /// <summary>
    /// Indicates whether the config was loaded after the runtime was initialized.
    /// </summary>
    /// <remarks>This is most commonly used when DAB's config is provided via the <c>ConfigurationController</c>, such as when it's a hosted service.</remarks>
    public bool IsLateConfigured { get; set; }

    /// <summary>
    /// The access tokens representing a Managed Identity to connect to the database.
    /// The key is the unique datasource name and the value is the access token.
    /// </summary>
    public Dictionary<string, string?> ManagedIdentityAccessToken { get; private set; } = new Dictionary<string, string?>();

    private RuntimeConfigLoader _configLoader;
    private DabChangeToken _changeToken = new();
    private readonly IDisposable _changeTokenRegistration;
    private bool _disposed;

    public RuntimeConfigProvider(RuntimeConfigLoader runtimeConfigLoader)
    {
        _configLoader = runtimeConfigLoader;
        _changeTokenRegistration = ChangeToken.OnChange(_configLoader.GetChangeToken, RaiseChanged);
    }

    /// <summary>
    /// Swaps out the old change token with a new change token and
    /// signals that a change has occurred.
    /// </summary>
    /// <seealso cref="https://github.com/dotnet/runtime/blob/main/src/libraries/Microsoft.Extensions.Configuration/src/ConfigurationProvider.cs">
    /// Example usage of Interlocked.Exchange(...) to refresh change token.</seealso>
    /// <seealso cref="https://learn.microsoft.com/en-us/dotnet/api/system.threading.interlocked.exchange">
    /// Sets a variable to a specified value as an atomic operation.
    /// </seealso>
    private void RaiseChanged()
    {
        //First use of GetConfig during hot reload, in order to do validation of
        //config file before any changes are made for hot reload.
        //In case validation fails, an exception will be thrown and hot reload will be canceled.
        ValidateConfig();

        DabChangeToken previousToken = Interlocked.Exchange(ref _changeToken, new DabChangeToken());
        previousToken.SignalChange();
    }

    /// <summary>
    /// Change token producer which returns an uncancelled/unsignalled change token.
    /// </summary>
    /// <returns>DabChangeToken</returns>
#pragma warning disable CA1024 // Use properties where appropriate
    public IChangeToken GetChangeToken()
#pragma warning restore CA1024 // Use properties where appropriate
    {
        return _changeToken;
    }

    /// <summary>
    /// Removes all change registration subscriptions.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _changeTokenRegistration.Dispose();
    }

    /// <summary>
    /// Accessor for the ConfigFilePath to avoid exposing the loader. If we are not
    /// loading from the file system, we return empty string.
    /// </summary>
    public string ConfigFilePath
    {
        get
        {
            if (_configLoader is FileSystemRuntimeConfigLoader)
            {
                return ((FileSystemRuntimeConfigLoader)_configLoader).ConfigFilePath;
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Return the previous loaded config, or it will attempt to load the config that
    /// is known by the loader.
    /// </summary>
    /// <returns>The RuntimeConfig instance.</returns>
    /// <remark>Dont use this method if environment variable references need to be retained.</remark>
    /// <exception cref="DataApiBuilderException">Thrown when the loader is unable to load an instance of the config from its known location.</exception>
    public virtual RuntimeConfig GetConfig()
    {
        if (_configLoader.RuntimeConfig is not null)
        {
            return _configLoader.RuntimeConfig;
        }

        // While loading the config file, replace all the environment variables with their values.
        if (!_configLoader.TryLoadKnownConfig(out RuntimeConfig? runtimeConfig, replaceEnvVar: true))
        {
            throw new DataApiBuilderException(
                message: "Runtime config isn't setup.",
                statusCode: HttpStatusCode.ServiceUnavailable,
                subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
        }

        return runtimeConfig;
    }

    /// <summary>
    /// Attempt to acquire runtime configuration metadata.
    /// </summary>
    /// <param name="runtimeConfig">Populated runtime configuration, if present.</param>
    /// <returns>True when runtime config is provided, otherwise false.</returns>
    public bool TryGetConfig([NotNullWhen(true)] out RuntimeConfig? runtimeConfig)
    {
        RuntimeConfig? config = _configLoader.RuntimeConfig;
        if (config is null)
        {
            _configLoader.TryLoadKnownConfig(out config, replaceEnvVar: true);
        }

        runtimeConfig = config;
        return config is not null;
    }

    /// <summary>
    /// Attempt to acquire runtime configuration metadata from a previously loaded one.
    /// This method will not load the config if it hasn't been loaded yet.
    /// </summary>
    /// <param name="runtimeConfig">Populated runtime configuration, if present.</param>
    /// <returns>True when runtime config is provided, otherwise false.</returns>
    public bool TryGetLoadedConfig([NotNullWhen(true)] out RuntimeConfig? runtimeConfig)
    {
        runtimeConfig = _configLoader.RuntimeConfig;
        return _configLoader.RuntimeConfig is not null;
    }

    /// <summary>
    /// Initialize the runtime configuration provider with the specified configurations.
    /// This initialization method is used when the configuration is sent to the ConfigurationController
    /// in the form of a string instead of reading the configuration from a configuration file.
    /// This method assumes the connection string is provided as part of the configuration.
    /// Initialize the first database within the datasource list.
    /// </summary>
    /// <param name="configuration">The engine configuration.</param>
    /// <param name="schema">The GraphQL Schema. Can be left null for SQL configurations.</param>
    /// <param name="accessToken">The string representation of a managed identity access token</param>
    /// <returns>true if the initialization succeeded, false otherwise.</returns>
    public Task<bool> Initialize(
        string configuration,
        string? schema,
        string? accessToken)
    {
        if (ProductTelemetry?.IsEnabled == true)
        {
            return ObserveInitializationAsync(() => InitializeCoreAsync(configuration, schema, accessToken));
        }

        // Disabled nested providers must not annotate the caller's enabled attempt. The
        // async core captures this masked context, while its caller is restored immediately.
        using IDisposable? failureScope = TelemetryFailureContext.Enter(null);
        return InitializeCoreAsync(configuration, schema, accessToken);
    }

    private async Task<bool> InitializeCoreAsync(string configuration, string? schema, string? accessToken)
    {
        using IDisposable? capture = TelemetryConfigurationPresence.BeginCapture(_configLoader.TelemetryCaptureEnabled);
        TelemetryFailureStage stage = TelemetryFailureStage.Parsing;
        try
        {
            if (string.IsNullOrEmpty(configuration))
            {
                throw new ArgumentException($"'{nameof(configuration)}' cannot be null or empty.", nameof(configuration));
            }

            if (RuntimeConfigLoader.TryParseConfig(
                    configuration,
                    out RuntimeConfig? runtimeConfig,
                    out _,
                    replacementSettings: null))
            {
                stage = TelemetryFailureStage.Validation;
                _configLoader.RuntimeConfig = runtimeConfig;

                if (string.IsNullOrEmpty(runtimeConfig.DataSource?.ConnectionString))
                {
                    throw new ArgumentException($"'{nameof(runtimeConfig.DataSource.ConnectionString)}' cannot be null or empty.", nameof(runtimeConfig.DataSource.ConnectionString));
                }

                if (runtimeConfig.DataSource.DatabaseType == DatabaseType.CosmosDB_NoSQL)
                {
                    _configLoader.RuntimeConfig = HandleCosmosNoSqlConfiguration(schema, runtimeConfig, runtimeConfig.DataSource.ConnectionString);
                }

                // Hosted / late-config (V2) parses with telemetry injection skipped; embed it into every
                // data source's connection string so hosted connection pools carry the usage snapshot.
                _configLoader.RuntimeConfig = EmbedTelemetryInDataSourceConnectionStrings(_configLoader.RuntimeConfig, skipDataSourceName: null);

                // Flush the telemetry Debug log(s) buffered during embedding. The startup-time flush has
                // already run by the time this late-config path executes, so without flushing here the
                // buffered telemetry logs would never be emitted.
                _configLoader.FlushLogBuffer();

                ManagedIdentityAccessToken[_configLoader.RuntimeConfig.DefaultDataSourceName] = accessToken;
            }
            else
            {
                TelemetryFailureContext.Current?.RecordFailure(TelemetryFailureStage.Parsing);
            }

            stage = TelemetryFailureStage.Initialization;
            bool configLoadSucceeded = await InvokeConfigLoadedHandlersAsync();

            IsLateConfigured = true;

            return configLoadSucceeded;
        }
        catch (Exception)
        {
            TelemetryFailureContext.Current?.RecordFailure(stage);
            throw;
        }
    }

    /// <summary>
    /// Set the runtime configuration provider with the specified accessToken for the specified datasource.
    /// This initialization method is used to set the access token for the current runtimeConfig.
    /// As opposed to using a json input and regenerating the runtimconfig, it sets the access token for the current runtimeConfig on the provider.
    /// </summary>
    /// <param name="accessToken">The string representation of a managed identity access token</param>
    /// <param name="dataSourceName">Name of the datasource for which to assign the token.</param>
    /// <returns>true if the initialization succeeded, false otherwise.</returns>
    public bool TrySetAccesstoken(
        string? accessToken,
        string dataSourceName)
    {
        if (_configLoader.RuntimeConfig is null)
        {
            // if runtimeConfig is not set up, throw as cannot initialize.
            throw new DataApiBuilderException($"{nameof(RuntimeConfig)} has not been loaded.", HttpStatusCode.BadRequest, DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
        }

        // Validate that the datasource exists in the runtimeConfig and then add or update access token.
        if (_configLoader.RuntimeConfig.CheckDataSourceExists(dataSourceName))
        {
            ManagedIdentityAccessToken[dataSourceName] = accessToken;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Initialize the runtime configuration provider with the specified configurations.
    /// This initialization method is used when the configuration is sent to the ConfigurationController
    /// in the form of a string instead of reading the configuration from a configuration file.
    /// </summary>
    /// <param name="configuration">The engine configuration.</param>
    /// <param name="schema">The GraphQL Schema. Can be left null for SQL configurations.</param>
    /// <param name="connectionString">The connection string to the database.</param>
    /// <param name="accessToken">The string representation of a managed identity access token</param>
    /// <returns>true if the initialization succeeded, false otherwise.</returns>
    public Task<bool> Initialize(
        string jsonConfig,
        string? graphQLSchema,
        string connectionString,
        string? accessToken,
        DeserializationVariableReplacementSettings? replacementSettings)
    {
        if (ProductTelemetry?.IsEnabled == true)
        {
            return ObserveInitializationAsync(() => InitializeCoreAsync(jsonConfig, graphQLSchema, connectionString, accessToken, replacementSettings));
        }

        using IDisposable? failureScope = TelemetryFailureContext.Enter(null);
        return InitializeCoreAsync(jsonConfig, graphQLSchema, connectionString, accessToken, replacementSettings);
    }

    private async Task<bool> InitializeCoreAsync(string jsonConfig, string? graphQLSchema, string connectionString,
        string? accessToken, DeserializationVariableReplacementSettings? replacementSettings)
    {
        using IDisposable? capture = TelemetryConfigurationPresence.BeginCapture(_configLoader.TelemetryCaptureEnabled);
        TelemetryFailureStage stage = TelemetryFailureStage.Validation;
        try
        {
            if (string.IsNullOrEmpty(connectionString))
            {
                throw new ArgumentException($"'{nameof(connectionString)}' cannot be null or empty.", nameof(connectionString));
            }

            stage = TelemetryFailureStage.Parsing;
            if (string.IsNullOrEmpty(jsonConfig))
            {
                throw new ArgumentException($"'{nameof(jsonConfig)}' cannot be null or empty.", nameof(jsonConfig));
            }

            IsLateConfigured = true;

            if (RuntimeConfigLoader.TryParseConfig(jsonConfig, out RuntimeConfig? runtimeConfig, out _, replacementSettings))
            {
                stage = TelemetryFailureStage.Validation;
                // Late configuration injects a connection string into the parsed config's data source.
                // A config with no data source (e.g. a root config that delegates to data-source-files)
                // is not meaningful here. Return false to preserve pre-existing behavior — on main, the
                // RuntimeConfig constructor threw when DataSource was null and TryParseConfig converted
                // that into a 'false' return. Since DataSource is now nullable, we make the same
                // determination explicitly rather than NRE'ing in the 'with' expression below.
                if (runtimeConfig.DataSource is null)
                {
                    TelemetryFailureContext.Current?.RecordFailure(stage);
                    return false;
                }

                _configLoader.RuntimeConfig = runtimeConfig.DataSource.DatabaseType switch
                {
                    DatabaseType.CosmosDB_NoSQL => HandleCosmosNoSqlConfiguration(graphQLSchema, runtimeConfig, connectionString),
                    // Embed anonymous usage telemetry into the hosted / late-config connection string's
                    // Application Name (honoring the opt-out switch and the DAB_APP_NAME_ENV host label).
                    // Hosted deployments take this path, so it is exactly where the dab_hosted label matters.
                    _ => runtimeConfig with { DataSource = runtimeConfig.DataSource with { ConnectionString = RuntimeConfigLoader.GetConnectionStringWithApplicationName(connectionString, runtimeConfig, runtimeConfig.DataSource) } }
                };
                ManagedIdentityAccessToken[_configLoader.RuntimeConfig.DefaultDataSourceName] = accessToken;
                _configLoader.RuntimeConfig.UpdateDataSourceNameToDataSource(_configLoader.RuntimeConfig.DefaultDataSourceName, _configLoader.RuntimeConfig.DataSource!);

                // The default data source was supplemented with the separately-supplied connection string
                // above. Embed telemetry into any additional (child / multi-database) data sources too, so
                // every hosted connection pool carries the usage snapshot.
                _configLoader.RuntimeConfig = EmbedTelemetryInDataSourceConnectionStrings(_configLoader.RuntimeConfig, skipDataSourceName: _configLoader.RuntimeConfig.DefaultDataSourceName);

                // Flush the telemetry Debug log(s) buffered during embedding. The startup-time flush has
                // already run by the time this late-config path executes, so without flushing here the
                // buffered telemetry logs would never be emitted.
                _configLoader.FlushLogBuffer();

                stage = TelemetryFailureStage.Initialization;
                return await InvokeConfigLoadedHandlersAsync();
            }

            TelemetryFailureContext.Current?.RecordFailure(TelemetryFailureStage.Parsing);
            return false;
        }
        catch (Exception)
        {
            TelemetryFailureContext.Current?.RecordFailure(stage);
            throw;
        }
    }

    private async Task<bool> ObserveInitializationAsync(Func<Task<bool>> initialize)
    {
        TelemetryFailureContext failure = new();
        using IDisposable? failureScope = TelemetryFailureContext.Enter(failure);
        bool accepted = false;
        try
        {
            bool initialized = await initialize();
            // The existing V2 API can report true with no parsed model (no handlers ran).
            // Match the controller's acceptance condition without changing that public API.
            if (initialized && !failure.HasFailure && TryGetLoadedConfig(out RuntimeConfig? acceptedConfig))
            {
                // Publish telemetry only after every loaded-config handler has accepted it.
                // Startup's own success is not sufficient while another handler is pending.
                accepted = true;
                ProductTelemetry?.AcceptConfiguration(acceptedConfig, "late_configuration", ConfigFilePath);
            }

            return initialized;
        }
        finally
        {
            if (!accepted)
            {
                // Nested boundaries annotate failures before they are converted to false;
                // unclassified/custom initialization failures use the closed fallback.
                failure.RecordFailure(TelemetryFailureStage.Initialization);
                ProductTelemetry?.ConfigurationChangeFailed(failure.FailureStage);
            }
        }
    }

    /// <summary>
    /// Embeds anonymous usage telemetry into the <c>Application Name</c> of each data source's
    /// connection string. Hosted / late-config initialization parses with env-var replacement disabled,
    /// so the loader's telemetry injection is skipped; this re-applies it so every hosted connection
    /// pool — single- or multi-database — carries the usage snapshot. Engines without telemetry support
    /// (e.g. MySQL, Cosmos) are left unchanged by the underlying dispatcher.
    /// </summary>
    /// <param name="config">The runtime config whose data-source connection strings are updated.</param>
    /// <param name="skipDataSourceName">An optional data source to skip (e.g. the default, already
    /// supplemented with a separately-supplied connection string); pass <c>null</c> to process all.</param>
    /// <returns>The config with telemetry embedded (and its default data source kept in sync).</returns>
    private static RuntimeConfig EmbedTelemetryInDataSourceConnectionStrings(RuntimeConfig config, string? skipDataSourceName)
    {
        foreach ((string dataSourceName, DataSource dataSource) in config.GetDataSourceNamesToDataSourcesIterator().ToList())
        {
            if (skipDataSourceName is not null && string.Equals(dataSourceName, skipDataSourceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DataSource updatedDataSource = dataSource with
            {
                ConnectionString = RuntimeConfigLoader.GetConnectionStringWithApplicationName(dataSource.ConnectionString, config, dataSource)
            };
            config.UpdateDataSourceNameToDataSource(dataSourceName, updatedDataSource);

            if (string.Equals(dataSourceName, config.DefaultDataSourceName, StringComparison.OrdinalIgnoreCase))
            {
                config = config with { DataSource = updatedDataSource };
            }
        }

        return config;
    }

    /// <summary>
    /// Runtimeconfig is hot-reloadable when the configuration is not in production mode and not late configured.
    /// </summary>
    /// <returns>True when config is hot-reloadable.</returns>
    public bool IsConfigHotReloadable()
    {
        return !IsLateConfigured || !(_configLoader.RuntimeConfig?.Runtime?.Host?.Mode == HostMode.Production);
    }

    /// <summary>
    /// This function checks if there is a new config that needs to be validated
    /// and validates the configuration file as well as the schema file, in the
    /// case that it is not able to validate both then it will return an error.
    /// </summary>
    /// <returns></returns>
    public void ValidateConfig()
    {
        // Only used in hot reload to validate the configuration file
        if (_configLoader.DoesConfigNeedValidation())
        {
            BootstrapLogger.Instance.LogInformation("Validating hot-reloaded configuration file.");
            IFileSystem fileSystem = new FileSystem();
            ILoggerFactory loggerFactory = new LoggerFactory();
            ILogger<RuntimeConfigValidator> logger = loggerFactory.CreateLogger<RuntimeConfigValidator>();
            RuntimeConfigValidator runtimeConfigValidator = new(this, fileSystem, logger, true);

            // Check the candidate before production reload discards all but log-level changes.
            try
            {
                RuntimeConfigValidator.ValidateCosmosWritePolicies(GetConfig());
            }
            catch (DataApiBuilderException)
            {
                _configLoader.RestoreLkgConfig();
                throw;
            }

            // This function only works if DAB is started in Production Mode
            _configLoader.InsertWantedChangesInProductionMode();

            // Checks if the new config is valid or invalid
            _configLoader.IsNewConfigValidated = runtimeConfigValidator.TryValidateConfig(ConfigFilePath, loggerFactory).Result;

            // Saves the lastValidRuntimeConfig as the new RuntimeConfig if it is validated for hot reload
            if (_configLoader.IsNewConfigValidated)
            {
                _configLoader.SetLkgConfig();
            }
            else
            {
                _configLoader.RestoreLkgConfig();

                throw new DataApiBuilderException(
                    message: "Failed validation of configuration file.",
                    statusCode: HttpStatusCode.ServiceUnavailable,
                    subStatusCode: DataApiBuilderException.SubStatusCodes.ErrorInInitialization);
            }

            BootstrapLogger.Instance.LogInformation("Validated hot-reloaded configuration file.");
        }
    }

    private async Task<bool> InvokeConfigLoadedHandlersAsync()
    {
        TelemetryFailureContext? failure = TelemetryFailureContext.Current;
        List<Task<bool>> configLoadedTasks = new();
        List<Task>? failureObservers = failure is null ? null : new();
        if (_configLoader.RuntimeConfig is not null)
        {
            foreach (RuntimeConfigLoadedHandler configLoadedHandler in RuntimeConfigLoadedHandlers)
            {
                // Invoke in the existing order before observing the returned task, preserving
                // synchronous throws and concurrency between already-started handlers.
                Task<bool> task;
                try
                {
                    task = configLoadedHandler(this, _configLoader.RuntimeConfig);
                }
                catch (Exception)
                {
                    failure?.RecordFailure(TelemetryFailureStage.Initialization);
                    throw;
                }

                configLoadedTasks.Add(task);
                if (failure is not null && task is not null)
                {
                    failureObservers!.Add(task.ContinueWith(static (completed, state) =>
                    {
                        if (!completed.IsCompletedSuccessfully || !completed.Result)
                        {
                            ((TelemetryFailureContext)state!).RecordFailure(TelemetryFailureStage.Initialization);
                        }
                    }, failure, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
                }
            }
        }

        // Preserve eager WhenAll argument validation (including invalid null handler tasks)
        // before entering the observer-drain path.
        Task<bool[]> joinedHandlers = Task.WhenAll(configLoadedTasks);
        try
        {
            // Join the original tasks: async wrappers can turn faulted cancellation exceptions
            // into canceled tasks and change which exception WhenAll exposes to callers.
            bool[] results = await joinedHandlers;
            return results.All(x => x);
        }
        finally
        {
            if (failureObservers is not null)
            {
                await Task.WhenAll(failureObservers);
            }
        }
    }

    private static RuntimeConfig HandleCosmosNoSqlConfiguration(string? schema, RuntimeConfig runtimeConfig, string connectionString, string dataSourceName = "")
    {
        if (string.IsNullOrEmpty(dataSourceName))
        {
            dataSourceName = runtimeConfig.DefaultDataSourceName;
        }

        DbConnectionStringBuilder dbConnectionStringBuilder = new()
        {
            ConnectionString = connectionString
        };

        if (string.IsNullOrEmpty(schema))
        {
            throw new ArgumentException($"'{nameof(schema)}' cannot be null or empty.", nameof(schema));
        }

        HyphenatedNamingPolicy namingPolicy = new();

        DataSource dataSource = runtimeConfig.GetDataSourceFromDataSourceName(dataSourceName);

        Dictionary<string, object?> options;
        if (dataSource.Options is not null)
        {
            options = new(dataSource.Options)
            {
                // push the "raw" GraphQL schema into the options to pull out later when requested
                { namingPolicy.ConvertName(nameof(CosmosDbNoSQLDataSourceOptions.GraphQLSchema)), schema }
            };
        }
        else
        {
            throw new ArgumentException($"'{nameof(CosmosDbNoSQLDataSourceOptions)}' cannot be null or empty.", nameof(CosmosDbNoSQLDataSourceOptions));
        }

        // SWA may provide CosmosDB database name in connectionString
        string? database = dbConnectionStringBuilder.ContainsKey("Database") ? (string)dbConnectionStringBuilder["Database"] : null;

        if (database is not null)
        {
            // Add or update the options to contain the parsed database
            options[namingPolicy.ConvertName(nameof(CosmosDbNoSQLDataSourceOptions.Database))] = database;
        }

        // Update the connection string in the datasource with the one that was provided to the controller
        dataSource = dataSource with { Options = options, ConnectionString = connectionString };

        if (dataSourceName == runtimeConfig.DefaultDataSourceName)
        {
            // update default db.
            runtimeConfig = runtimeConfig with { DataSource = dataSource };
        }

        // update dictionary
        runtimeConfig.UpdateDataSourceNameToDataSource(dataSourceName, dataSource);

        return runtimeConfig;
    }

    public void AddMergedEntitiesToConfig(Dictionary<string, Entity> newEntities)
    {
        Dictionary<string, Entity> entities = new(_configLoader.RuntimeConfig!.Entities);
        foreach ((string name, Entity entity) in newEntities)
        {
            entities.Add(name, entity);
        }

        RuntimeConfig newRuntimeConfig = _configLoader.RuntimeConfig! with
        {
            Entities = new(entities)
        };
        _configLoader.EditRuntimeConfig(newRuntimeConfig);
    }

    public void RemoveGeneratedAutoentitiesFromConfig()
    {
        Dictionary<string, Entity> entities = new(_configLoader.RuntimeConfig!.Entities);
        List<string> removingEntities = new();

        // Add entities that will be removed to a list first to avoid modifying the collection while iterating over it.
        foreach ((string name, Entity entity) in entities)
        {
            if (entity.IsAutoentity)
            {
                removingEntities.Add(name);
            }
        }

        // Remove all autoentities from the config.
        foreach (string name in removingEntities)
        {
            entities.Remove(name);
            _configLoader.RuntimeConfig!.RemoveGeneratedAutoentityNameFromDataSourceName(name);
        }

        RuntimeConfig newRuntimeConfig = _configLoader.RuntimeConfig! with
        {
            Entities = new(entities)
        };
        _configLoader.EditRuntimeConfig(newRuntimeConfig);
    }
}
