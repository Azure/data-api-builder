// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Mcp.Model;
using Azure.DataApiBuilder.Mcp.Utils;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Azure.DataApiBuilder.Mcp.Core
{
    /// <summary>
    /// Configuration for MCP server capabilities and handlers
    /// </summary>
    internal static class McpServerConfiguration
    {
        /// <summary>
        /// Configures the MCP server with tool capabilities.
        /// </summary>
        internal static IServiceCollection ConfigureMcpServer(this IServiceCollection services, string? instructions)
        {
            services.AddMcpServer()
            .WithListToolsHandler((RequestContext<ListToolsRequestParams> request, CancellationToken ct) =>
            {
                McpToolRegistry? toolRegistry = request.Services?.GetRequiredService<McpToolRegistry>();
                if (toolRegistry == null)
                {
                    throw new InvalidOperationException("Tool registry is not available.");
                }

                HttpContext? httpContext = request.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
                IAuthorizationResolver? authorizationResolver = request.Services?.GetService<IAuthorizationResolver>();
                RuntimeConfig? config = null;
                request.Services?.GetService<RuntimeConfigProvider>()?.TryGetLoadedConfig(out config);

                return ValueTask.FromResult(new ListToolsResult
                {
                    Tools = toolRegistry
                        .GetAdvertisedTools(tool => McpAuthorizationHelper.IsToolListable(tool, httpContext, authorizationResolver, config))
                        .ToList()
                });
            })
            .WithCallToolHandler(async (RequestContext<CallToolRequestParams> request, CancellationToken ct) =>
            {
                McpToolRegistry? toolRegistry = request.Services?.GetRequiredService<McpToolRegistry>();
                if (toolRegistry == null)
                {
                    throw new InvalidOperationException("Tool registry is not available.");
                }

                string? toolName = request.Params?.Name;
                if (string.IsNullOrEmpty(toolName))
                {
                    throw new McpException("Tool name is required.");
                }

                if (!toolRegistry.TryGetTool(toolName, out IMcpTool? tool))
                {
                    throw new McpException($"Unknown tool: '{toolName}'");
                }

                if (tool is null || request.Services is null)
                {
                    throw new InvalidOperationException("Tool or service provider unexpectedly null.");
                }

                JsonDocument? arguments = null;
                try
                {
                    if (request.Params?.Arguments != null)
                    {
                        // Convert IReadOnlyDictionary<string, JsonElement> to JsonDocument
                        Dictionary<string, object?> jsonObject = new();
                        foreach (KeyValuePair<string, JsonElement> kvp in request.Params.Arguments)
                        {
                            jsonObject[kvp.Key] = kvp.Value;
                        }

                        string json = JsonSerializer.Serialize(jsonObject);
                        arguments = JsonDocument.Parse(json);
                    }

                    return await McpTelemetryHelper.ExecuteWithTelemetryAsync(
                        tool, toolName, arguments, request.Services, ct, sdkResponseItems: request.Items);
                }
                finally
                {
                    arguments?.Dispose();
                }
            })
            .WithMessageFilters(filters => filters.AddOutgoingFilter(McpProductResponseCompletion.Filter))
            .WithHttpTransport();

            // Configure underlying MCP server options
            services.PostConfigure<McpServerOptions>(options =>
            {
                options.ServerInfo = new() { Name = McpProtocolDefaults.MCP_SERVER_NAME, Version = McpProtocolDefaults.MCP_SERVER_VERSION };
                options.Capabilities ??= new();
                options.Capabilities.Tools ??= new();
                // WithListToolsHandler enables tool discovery, but HTTP session broadcast is not
                // implemented. Do not promise list-change notifications to HTTP clients. Stdio
                // advertises and implements this capability in its separate initialize handler.
                options.Capabilities.Tools.ListChanged = false;
                options.ServerInstructions = !string.IsNullOrWhiteSpace(instructions) ? instructions : null;
            });

            return services;
        }
    }
}
