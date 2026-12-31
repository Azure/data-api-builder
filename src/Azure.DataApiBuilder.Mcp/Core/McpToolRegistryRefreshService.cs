// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Config.Telemetry;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Mcp.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static Azure.DataApiBuilder.Config.DabConfigEvents;
using static Azure.DataApiBuilder.Mcp.Model.McpEnums;

namespace Azure.DataApiBuilder.Mcp.Core
{
    /// <summary>
    /// Shared initialization contract used by hosted HTTP startup and the manually started stdio host.
    /// </summary>
    public interface IMcpToolRegistryRefreshService
    {
        /// <summary>
        /// Initializes the registry for the current runtime configuration. Repeated calls for the
        /// same successfully applied configuration are no-ops.
        /// </summary>
        void EnsureInitialized();

        /// <summary>
        /// Initializes the registry with cooperative cancellation. Implementations that do not
        /// override this member retain their existing initialization behavior.
        /// </summary>
        void EnsureInitialized(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureInitialized();
        }
    }

    /// <summary>
    /// Builds complete MCP tool-registry generations at startup and after ordered config reloads.
    /// </summary>
    public sealed class McpToolRegistryRefreshService :
        IMcpToolRegistryRefreshService,
        IHostedService
    {
        private readonly RuntimeConfigProvider _runtimeConfigProvider;
        private readonly IReadOnlyList<IMcpTool> _registeredTools;
        private readonly McpToolRegistry _toolRegistry;
        private readonly IMetadataProviderFactory _metadataProviderFactory;
        private readonly IReadOnlyList<IMcpToolListChangedNotifier> _notifiers;
        private readonly ILogger<McpToolRegistryRefreshService> _logger;
        private readonly object _refreshLock = new();
        // RuntimeConfigLoader publishes a new object for every parsed generation. Reference
        // identity is therefore the generation token used by both idempotency and stale guards.
        private RuntimeConfig? _lastAppliedConfig;
        // Listing also depends on live authorization, so a rejected refresh can change what clients
        // see. The recovering generation must then notify even if its discovery metadata is unchanged.
        private bool _notifyOnNextPublish;

        public McpToolRegistryRefreshService(
            RuntimeConfigProvider runtimeConfigProvider,
            IEnumerable<IMcpTool> tools,
            McpToolRegistry toolRegistry,
            IMetadataProviderFactory metadataProviderFactory,
            IEnumerable<IMcpToolListChangedNotifier> notifiers,
            ILogger<McpToolRegistryRefreshService> logger,
            HotReloadEventHandler<HotReloadEventArgs>? hotReloadEventHandler = null)
        {
            _runtimeConfigProvider = runtimeConfigProvider;
            // Configuration-generated DynamicCustomTool instances are created separately for each
            // generation. Every tool explicitly registered in DI remains an independent extension
            // and must be retained regardless of its declared ToolType.
            _registeredTools = tools.ToArray();
            _toolRegistry = toolRegistry;
            _metadataProviderFactory = metadataProviderFactory;
            _notifiers = notifiers.ToArray();
            _logger = logger;

            hotReloadEventHandler?.Subscribe(
                MCP_TOOL_REGISTRY_ON_CONFIG_CHANGED,
                OnConfigChanged);
        }

        /// <inheritdoc />
        public void EnsureInitialized()
        {
            EnsureInitialized(CancellationToken.None);
        }

        /// <inheritdoc />
        public void EnsureInitialized(CancellationToken cancellationToken)
        {
            if (RefreshRegistry(
                    forceRebuildForCurrentConfig: false,
                    cancellationToken))
            {
                NotifyToolsListChanged();
            }
        }

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Startup.Configure initializes database metadata after hosted services start.
            // The HTTP startup orchestrator calls EnsureInitialized once that dependency is
            // ready. Keeping this hosted-service registration ensures this singleton is created
            // early enough to subscribe to ordered hot-reload events without publishing a
            // config-only schema first.
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        private void OnConfigChanged(object? sender, HotReloadEventArgs args)
        {
            try
            {
                args.CancellationToken.ThrowIfCancellationRequested();
                // The runtime config becomes current before its ordered dependency events run.
                // An out-of-band EnsureInitialized call can therefore observe this config while
                // the metadata provider still represents the previous generation. Always rebuild
                // at the ordered MCP event, after metadata and authorization have been refreshed.
                if (RefreshRegistry(
                    forceRebuildForCurrentConfig: true,
                    args.CancellationToken))
                {
                    // Transport notification is deliberately outside _refreshLock. Implementations
                    // must enqueue any potentially blocking I/O so the ordered reload pipeline can
                    // continue to GraphQL and logging handlers.
                    NotifyToolsListChanged();
                }
            }
            catch (OperationCanceledException) when (args.CancellationToken.IsCancellationRequested)
            {
                // Host shutdown canceled this generation before publication.
            }
            catch (Exception ex)
            {
                // Keep serving the previous registry, while preserving the failed attempt's
                // telemetry epoch rather than accepting a partially refreshed generation.
                TelemetryFailureContext.Current?.RecordFailure(TelemetryFailureStage.Serving);
                _logger.LogError(
                    ex,
                    "Failed to refresh the MCP tool registry after a runtime configuration change. " +
                    "The previous registry snapshot remains active.");

                // Listing also checks live authorization, so clients may need to re-list even
                // though the rejected generation was not published.
                bool notify;
                lock (_refreshLock)
                {
                    // A pending flag means visibility already changed and may be changing back.
                    notify = _lastAppliedConfig is not null &&
                        (_notifyOnNextPublish || ExecutePermissionsChanged(_lastAppliedConfig));
                    _notifyOnNextPublish |= notify;
                }

                if (notify)
                {
                    NotifyToolsListChanged();
                }
            }
        }

        // Only tools from the applied generation can be listed, so additions don't matter.
        private bool ExecutePermissionsChanged(RuntimeConfig appliedConfig)
        {
            try
            {
                return GetExecutePermissionSignatures(appliedConfig)
                    .Except(GetExecutePermissionSignatures(_runtimeConfigProvider.GetConfig()))
                    .Any();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to compare custom MCP tool permissions.");
                return true;
            }

            static IEnumerable<string> GetExecutePermissionSignatures(RuntimeConfig config) =>
                CustomMcpToolFactory.CreateCustomTools(config)
                    .Select(tool => tool.GetExecutePermissionSignature());
        }

        /// <returns>
        /// <see langword="true"/> when an initialized client should be notified after the writer
        /// lock is released; otherwise <see langword="false"/>.
        /// </returns>
        private bool RefreshRegistry(
            bool forceRebuildForCurrentConfig,
            CancellationToken cancellationToken)
        {
            lock (_refreshLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RuntimeConfig config = _runtimeConfigProvider.GetConfig();
                if (!forceRebuildForCurrentConfig && ReferenceEquals(config, _lastAppliedConfig))
                {
                    return false;
                }

                List<DynamicCustomTool> customTools = CustomMcpToolFactory
                    .CreateCustomTools(config, _logger)
                    .ToList();

                foreach (DynamicCustomTool customTool in customTools)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool initializedFromDatabase = customTool.InitializeMetadata(
                        config,
                        _metadataProviderFactory,
                        out string fallbackReason);
                    if (!initializedFromDatabase)
                    {
                        _logger.LogWarning(
                            "Using configuration-derived input schema for custom MCP tool " +
                            "'{ToolName}' on entity '{EntityName}'. Reason: {FallbackReason}",
                            customTool.ToolName,
                            customTool.EntityName,
                            fallbackReason);
                    }
                }

                McpToolRegistryCandidate candidate = McpToolRegistry.CreateCandidate(
                    _registeredTools.Concat(customTools),
                    config,
                    cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(config, _runtimeConfigProvider.GetConfig()))
                {
                    _logger.LogWarning(
                        "Discarded a stale MCP tool registry candidate because a newer runtime " +
                        "configuration became active during the rebuild.");
                    return false;
                }

                bool isInitialGeneration = _lastAppliedConfig is null;
                McpToolRegistryUpdateResult result = _toolRegistry.PublishCandidate(candidate);
                _lastAppliedConfig = config;

                _logger.LogInformation(
                    "Published MCP tool registry version {Version} with {BuiltInToolCount} " +
                    "built-in tools, {RegisteredCustomToolCount} DI-registered custom tools, " +
                    "{GeneratedCustomToolCount} configuration-generated custom tools, {RegisteredToolCount} " +
                    "registered tools, and {AdvertisedToolCount} advertised tools. " +
                    "Discovery changed: {DiscoveryChanged}.",
                    result.Version,
                    _registeredTools.Count(tool => tool.ToolType == ToolType.BuiltIn),
                    _registeredTools.Count(tool => tool.ToolType != ToolType.BuiltIn),
                    customTools.Count,
                    result.RegisteredToolCount,
                    result.AdvertisedToolCount,
                    result.DiscoveryChanged);

                bool notify = !isInitialGeneration && (result.DiscoveryChanged || _notifyOnNextPublish);
                _notifyOnNextPublish = false;
                return notify;
            }
        }

        private void NotifyToolsListChanged()
        {
            foreach (IMcpToolListChangedNotifier notifier in _notifiers)
            {
                try
                {
                    notifier.NotifyToolsListChanged();
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Failed to notify an MCP client that the advertised tool list changed.");
                }
            }
        }
    }

    /// <summary>
    /// Transport-specific notification sink for MCP tool discovery changes.
    /// </summary>
    public interface IMcpToolListChangedNotifier
    {
        /// <summary>
        /// Enqueues notification of a connected, initialized client that it should refresh
        /// <c>tools/list</c>. Implementations must not block on transport I/O.
        /// </summary>
        void NotifyToolsListChanged();
    }
}
