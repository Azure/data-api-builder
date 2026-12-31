// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Mcp.Core;
using Azure.DataApiBuilder.Mcp.Model;
using Azure.DataApiBuilder.Mcp.Utils;
using Azure.DataApiBuilder.Service.Tests.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Azure.DataApiBuilder.Mcp.Model.McpEnums;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class McpServerConfigurationTests
    {
        [TestMethod]
        public void ConfigureMcpServer_HttpDoesNotAdvertiseToolListChanges()
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.ConfigureMcpServer(instructions: null);

            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            McpServerOptions options = serviceProvider
                .GetRequiredService<IOptions<McpServerOptions>>()
                .Value;

            Assert.IsNotNull(options.Capabilities);
            Assert.IsNotNull(options.Capabilities.Tools);
            Assert.IsFalse(
                options.Capabilities.Tools.ListChanged,
                "HTTP must not promise tool-list notifications until session broadcast is implemented.");
        }

        [TestMethod]
        public async Task ListToolsHandler_RegistrySnapshot_OmitsDisabledTool()
        {
            McpToolRegistry registry = new();
            RuntimeConfig config = CreateRuntimeConfig();
            registry.ReplaceAll(new[] { new DisabledMcpTool() }, config);

#pragma warning disable ASPDEPR004 // TestServer uses the legacy in-memory web-host builder.
            IWebHostBuilder hostBuilder = new WebHostBuilder()
#pragma warning restore ASPDEPR004
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddLogging();
                    services.AddSingleton(registry);
                    services.ConfigureMcpServer(instructions: null);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapMcp("/mcp"));
                });
            using TestServer server = new(hostBuilder);
            using HttpClient client = server.CreateClient();

            using HttpRequestMessage initializeRequest = CreateRequest(
                sessionId: null,
                new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = "2025-11-25",
                        capabilities = new { },
                        clientInfo = new { name = "registration-test", version = "1.0" }
                    }
                });
            using HttpResponseMessage initializeResponse = await client.SendAsync(initializeRequest);
            Assert.AreEqual(HttpStatusCode.OK, initializeResponse.StatusCode);
            string sessionId = initializeResponse.Headers
                .GetValues("Mcp-Session-Id")
                .Single();

            using HttpRequestMessage initializedRequest = CreateRequest(
                sessionId,
                new
                {
                    jsonrpc = "2.0",
                    method = "notifications/initialized",
                    @params = new { }
                });
            using HttpResponseMessage initializedResponse = await client.SendAsync(initializedRequest);
            Assert.AreEqual(HttpStatusCode.Accepted, initializedResponse.StatusCode);

            using HttpRequestMessage listRequest = CreateRequest(
                sessionId,
                new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/list",
                    @params = new { }
                });
            using HttpResponseMessage listResponse = await client.SendAsync(listRequest);
            string responseBody = await listResponse.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, listResponse.StatusCode, responseBody);
            using JsonDocument payload = JsonDocument.Parse(GetJsonPayload(responseBody));

            Assert.AreEqual(
                0,
                payload.RootElement
                    .GetProperty("result")
                    .GetProperty("tools")
                    .GetArrayLength(),
                "The HTTP handler must serve the configuration-aware advertised snapshot.");
            Assert.IsTrue(
                registry.TryGetTool("disabled_tool", out _),
                "Disabled tools remain registered for structured execution-time errors.");
        }

        [DataTestMethod]
        [DataRow("anonymous", "public_proc", DisplayName = "Anonymous sees only its own custom tool")]
        [DataRow("admin", "admin_proc,public_proc", DisplayName = "Named role sees explicit and inherited custom tools")]
        [DataRow("reader", "public_proc", DisplayName = "Unlisted role sees inherited custom tools only")]
        [DataRow(null, "", DisplayName = "No role context sees no custom tools")]
        public async Task ListToolsHandler_ListsOnlyCustomToolsExecutableByRole(string? role, string expectedCustomTools)
        {
            (RuntimeConfig config, McpToolRegistry registry) = CreateCustomToolRegistry();

#pragma warning disable ASPDEPR004 // TestServer uses the legacy in-memory web-host builder.
            IWebHostBuilder hostBuilder = new WebHostBuilder()
#pragma warning restore ASPDEPR004
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddLogging();
                    services.AddHttpContextAccessor();
                    services.AddSingleton<IAuthorizationResolver>(AuthorizationHelpers.InitAuthorizationResolver(config));
                    services.AddSingleton(CreateConfigProvider(config));
                    services.AddSingleton(registry);
                    services.ConfigureMcpServer(instructions: null);
                })
                .Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        string requestRole = context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER].ToString();
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            new[] { new Claim(ClaimTypes.Role, requestRole) }, "test"));
                        return next(context);
                    });
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapMcp("/mcp"));
                });
            using TestServer server = new(hostBuilder);
            using HttpClient client = server.CreateClient();
            if (role is not null)
            {
                client.DefaultRequestHeaders.Add(AuthorizationResolver.CLIENT_ROLE_HEADER, role);
            }

            using HttpRequestMessage initializeRequest = CreateRequest(
                sessionId: null,
                new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method = "initialize",
                    @params = new
                    {
                        protocolVersion = "2025-11-25",
                        capabilities = new { },
                        clientInfo = new { name = "role-test", version = "1.0" }
                    }
                });
            using HttpResponseMessage initializeResponse = await client.SendAsync(initializeRequest);
            string sessionId = initializeResponse.Headers.GetValues("Mcp-Session-Id").Single();

            using HttpRequestMessage listRequest = CreateRequest(
                sessionId,
                new { jsonrpc = "2.0", id = 2, method = "tools/list", @params = new { } });
            using HttpResponseMessage listResponse = await client.SendAsync(listRequest);
            using JsonDocument payload = JsonDocument.Parse(GetJsonPayload(await listResponse.Content.ReadAsStringAsync()));

            string[] names = payload.RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString()!)
                .ToArray();
            Assert.AreEqual(expectedCustomTools, string.Join(',', names));
        }

        [TestMethod]
        public void ReplaceAll_ExecutePermissionChangeAlone_ReportsDiscoveryChanged()
        {
            (RuntimeConfig config, McpToolRegistry registry) = CreateCustomToolRegistry();
            Dictionary<string, Entity> entities = config.Entities.ToDictionary(e => e.Key, e => e.Value);

            McpToolRegistryUpdateResult unchanged = registry.ReplaceAll(
                entities.Select(e => new DynamicCustomTool(e.Key, e.Value)), config);
            entities["AdminProc"] = CreateProcedure("AdminProc", role: "anonymous");
            McpToolRegistryUpdateResult regranted = registry.ReplaceAll(
                entities.Select(e => new DynamicCustomTool(e.Key, e.Value)), config);

            Assert.IsFalse(unchanged.DiscoveryChanged);
            Assert.IsTrue(regranted.DiscoveryChanged);
        }

        [TestMethod]
        public void IsToolListable_ToolFromAnotherConfigGeneration_IsNotListed()
        {
            (RuntimeConfig config, _) = CreateCustomToolRegistry();
            DynamicCustomTool staleTool = new("PublicProc", CreateProcedure("PublicProc", role: "anonymous"));
            DefaultHttpContext httpContext = new()
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "anonymous") }, "test"))
            };
            httpContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = "anonymous";
            IAuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(config);

            Assert.IsTrue(McpAuthorizationHelper.IsToolListable(
                new DynamicCustomTool("PublicProc", config.Entities["PublicProc"]), httpContext, resolver, config));
            Assert.IsFalse(McpAuthorizationHelper.IsToolListable(staleTool, httpContext, resolver, config));
        }

        internal static RuntimeConfigProvider CreateConfigProvider(RuntimeConfig config)
        {
            Mock<RuntimeConfigLoader> loader = new(null!, null!);
            loader.Object.RuntimeConfig = config;
            return new RuntimeConfigProvider(loader.Object);
        }

        internal static (RuntimeConfig Config, McpToolRegistry Registry) CreateCustomToolRegistry()
        {
            Dictionary<string, Entity> entities = new()
            {
                ["AdminProc"] = CreateProcedure("AdminProc", role: "admin"),
                ["PublicProc"] = CreateProcedure("PublicProc", role: "anonymous")
            };
            RuntimeConfig config = CreateRuntimeConfig() with { Entities = new(entities) };
            McpToolRegistry registry = new();
            registry.ReplaceAll(config.Entities.Select(e => new DynamicCustomTool(e.Key, e.Value)), config);
            return (config, registry);
        }

        private static Entity CreateProcedure(string name, string role)
        {
            return new Entity(
                Source: new(name, EntitySourceType.StoredProcedure, Parameters: null, KeyFields: null),
                GraphQL: new(name, name),
                Fields: null,
                Rest: new(Enabled: false),
                Permissions: new[]
                {
                    new EntityPermission(role, new[] { new EntityAction(EntityActionOperation.Execute, null, null) })
                },
                Mappings: null,
                Relationships: null,
                Mcp: new EntityMcpOptions(customToolEnabled: true, dmlToolsEnabled: false));
        }

        private static HttpRequestMessage CreateRequest(string? sessionId, object payload)
        {
            HttpRequestMessage request = new(HttpMethod.Post, "/mcp")
            {
                Content = JsonContent.Create(payload)
            };
            request.Headers.Add("Accept", "application/json, text/event-stream");
            if (sessionId is not null)
            {
                request.Headers.Add("Mcp-Session-Id", sessionId);
            }

            return request;
        }

        private static string GetJsonPayload(string responseBody)
        {
            return responseBody.TrimStart().StartsWith('{')
                ? responseBody
                : responseBody
                    .Split('\n')
                    .Select(line => line.TrimEnd('\r'))
                    .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                    .Select(line => line["data:".Length..].TrimStart())
                    .First(payload => payload.StartsWith('{'));
        }

        private static RuntimeConfig CreateRuntimeConfig()
        {
            return new RuntimeConfig(
                Schema: "test-schema",
                DataSource: new DataSource(DatabaseType.MSSQL, string.Empty, Options: null),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(Enabled: true),
                    Host: new(Cors: null, Authentication: null, Mode: HostMode.Development)),
                Entities: new(new Dictionary<string, Entity>()));
        }

        private sealed class DisabledMcpTool : IMcpTool
        {
            public ToolType ToolType => ToolType.Custom;

            public Tool GetToolMetadata()
            {
                return new Tool
                {
                    Name = "disabled_tool",
                    Description = "Disabled test tool",
                    InputSchema = JsonSerializer.Deserialize<JsonElement>("{\"type\":\"object\"}")
                };
            }

            public bool IsEnabled(RuntimeConfig config) => false;

            public Task<CallToolResult> ExecuteAsync(
                JsonDocument? arguments,
                IServiceProvider serviceProvider,
                CancellationToken cancellationToken = default)
            {
                throw new NotImplementedException();
            }
        }
    }
}
