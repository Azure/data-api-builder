// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Service.Telemetry;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using static Azure.DataApiBuilder.Service.Tests.Configuration.ConfigurationTests;

namespace Azure.DataApiBuilder.Service.Tests.Configuration.Telemetry;

/// <summary>
/// Contains tests for OpenTelemetry functionality.
/// </summary>
[TestClass, TestCategory(TestCategory.MSSQL)]
public class OpenTelemetryTests
{
    public TestContext TestContext { get; set; }

    private const string CONFIG_WITH_TELEMETRY = "dab-open-telemetry-test-config.json";
    private const string CONFIG_WITHOUT_TELEMETRY = "dab-no-open-telemetry-test-config.json";
    private const string ASPNETCORE_ACTIVITY_SOURCE_NAME = "Microsoft.AspNetCore";
    private static RuntimeConfig _configuration;

    /// <summary>
    /// This is a helper function that creates runtime config file with specified telemetry options.
    /// </summary>
    /// <param name="configFileName">Name of the config file to be created.</param>
    /// <param name="isTelemetryEnabled">Whether telemetry is enabled or not.</param>
    /// <param name="telemetryConnectionString">Telemetry connection string.</param>
    public static void SetUpTelemetryInConfig(string configFileName, bool isOtelEnabled, string otelEndpoint, string otelHeaders, OtlpExportProtocol? otlpExportProtocol)
    {
        DataSource dataSource = new(DatabaseType.MSSQL,
            GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL), Options: null);

        _configuration = InitMinimalRuntimeConfig(dataSource, graphqlOptions: new(), restOptions: new(), mcpOptions: new());

        TelemetryOptions _testTelemetryOptions = new(OpenTelemetry: new OpenTelemetryOptions(isOtelEnabled, otelEndpoint, otelHeaders, otlpExportProtocol, "TestServiceName"));
        _configuration = _configuration with { Runtime = _configuration.Runtime with { Telemetry = _testTelemetryOptions } };

        File.WriteAllText(configFileName, _configuration.ToJson());
    }

    /// <summary>
    /// Cleans up the test environment by deleting the runtime config with telemetry options.
    /// </summary>
    [TestCleanup]
    public void CleanUpTelemetryConfig()
    {
        if (File.Exists(CONFIG_WITH_TELEMETRY))
        {
            File.Delete(CONFIG_WITH_TELEMETRY);
        }

        if (File.Exists(CONFIG_WITHOUT_TELEMETRY))
        {
            File.Delete(CONFIG_WITHOUT_TELEMETRY);
        }

    }

    /// <summary>
    /// Tests if the services are correctly enabled for Open Telemetry.
    /// </summary>
    [TestMethod]
    public void TestOpenTelemetryServicesEnabled()
    {
        // Arrange
        SetUpTelemetryInConfig(CONFIG_WITH_TELEMETRY, true, "http://localhost:4317", "key=key", OtlpExportProtocol.Grpc);

        string[] args = new[]
        {
            $"--ConfigFileName={CONFIG_WITH_TELEMETRY}"
        };
        using TestServer server = new(Program.CreateWebHostBuilder(args));

        // Additional assertions to check if OpenTelemetry is enabled correctly in services
        IServiceProvider serviceProvider = server.Services;
        TracerProvider tracerProvider = serviceProvider.GetService<TracerProvider>();
        MeterProvider meterProvider = serviceProvider.GetService<MeterProvider>();

        // If tracerProvider and meterProvider are not null, OTEL is enabled
        Assert.IsNotNull(tracerProvider, "TracerProvider should be registered.");
        Assert.IsNotNull(meterProvider, "MeterProvider should be registered.");
    }

    /// <summary>
    /// Tests that an inbound HTTP request produces a recorded server span when Open Telemetry is enabled,
    /// and that this span continues the trace context received in the W3C traceparent header.
    /// The listener below never samples by itself, so the span can only be recorded because
    /// the OpenTelemetry TracerProvider subscribes to the ASP.NET Core activity source.
    /// </summary>
    [TestMethod]
    public async Task TestOpenTelemetryRecordsInboundHttpRequestSpan()
    {
        // Arrange
        SetUpTelemetryInConfig(CONFIG_WITH_TELEMETRY, true, "http://localhost:4317", "key=key", OtlpExportProtocol.Grpc);

        ActivityTraceId incomingTraceId = ActivityTraceId.CreateRandom();
        ActivitySpanId incomingParentSpanId = ActivitySpanId.CreateRandom();
        TaskCompletionSource<Activity> recordedServerActivity = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == ASPNETCORE_ACTIVITY_SOURCE_NAME,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == incomingTraceId)
                {
                    recordedServerActivity.TrySetResult(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        string[] args = new[]
        {
            $"--ConfigFileName={CONFIG_WITH_TELEMETRY}"
        };
        using TestServer server = new(Program.CreateWebHostBuilder(args));
        Assert.IsNotNull(server.Services.GetService<TracerProvider>(), "TracerProvider should be registered.");
        using HttpClient client = server.CreateClient();

        using HttpRequestMessage request = new(HttpMethod.Get, "/");
        request.Headers.Add("traceparent", $"00-{incomingTraceId.ToHexString()}-{incomingParentSpanId.ToHexString()}-01");

        // Act
        using HttpResponseMessage response = await client.SendAsync(request);

        // Assert
        // The server activity is stopped once the request pipeline completes, which can happen after the response is returned.
        Task completedTask = await Task.WhenAny(recordedServerActivity.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.AreSame(recordedServerActivity.Task, completedTask, "An inbound HTTP request should produce a server span.");

        Activity serverActivity = await recordedServerActivity.Task;
        Assert.IsTrue(serverActivity.Recorded, "The server span should be recorded.");
        Assert.AreEqual(ActivityKind.Server, serverActivity.Kind, "The span should be a server span.");
        Assert.AreEqual(incomingTraceId, serverActivity.TraceId, "The server span should continue the incoming trace.");
        Assert.AreEqual(incomingParentSpanId, serverActivity.ParentSpanId, "The server span should be parented to the incoming span.");
    }

    /// <summary>
    /// Tests if the services are correctly disabled for Open Telemetry.
    /// </summary>
    [TestMethod]
    public void TestOpenTelemetryServicesDisabled()
    {
        // Arrange
        SetUpTelemetryInConfig(CONFIG_WITHOUT_TELEMETRY, false, null, null, null);

        string[] args = new[]
        {
            $"--ConfigFileName={CONFIG_WITHOUT_TELEMETRY}"
        };
        using TestServer server = new(Program.CreateWebHostBuilder(args));

        // Additional assertions to check if OpenTelemetry is disabled correctly in services
        IServiceProvider serviceProvider = server.Services;
        TracerProvider tracerProvider = serviceProvider.GetService<TracerProvider>();
        MeterProvider meterProvider = serviceProvider.GetService<MeterProvider>();

        // If tracerProvider and meterProvider are null, OTEL is disabled
        Assert.IsNull(tracerProvider, "TracerProvider should not be registered.");
        Assert.IsNull(meterProvider, "MeterProvider should not be registered.");
    }

    /// <summary>
    /// Tests that a request reading from SQL Server produces a recorded SQL client span when Open Telemetry is enabled,
    /// and that this span belongs to the trace received in the W3C traceparent header.
    /// The listener below never samples by itself, so the span can only be recorded because
    /// the OpenTelemetry TracerProvider subscribes to the SqlClient instrumentation activity source.
    /// </summary>
    [TestMethod]
    public async Task TestOpenTelemetryRecordsSqlClientSpan()
    {
        // Arrange
        SetUpTelemetryInConfig(CONFIG_WITH_TELEMETRY, true, "http://localhost:4317", "key=key", OtlpExportProtocol.Grpc);

        ActivityTraceId incomingTraceId = ActivityTraceId.CreateRandom();
        ActivitySpanId incomingParentSpanId = ActivitySpanId.CreateRandom();
        TaskCompletionSource<Activity> recordedSqlActivity = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == SqlClientStatusDescriptionProcessor.SQLCLIENT_ACTIVITY_SOURCE_NAME,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == incomingTraceId)
                {
                    recordedSqlActivity.TrySetResult(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        string[] args = new[]
        {
            $"--ConfigFileName={CONFIG_WITH_TELEMETRY}"
        };
        using TestServer server = new(Program.CreateWebHostBuilder(args));
        Assert.IsNotNull(server.Services.GetService<TracerProvider>(), "TracerProvider should be registered.");
        using HttpClient client = server.CreateClient();

        using HttpRequestMessage request = new(HttpMethod.Get, "/api/Book");
        request.Headers.Add("traceparent", $"00-{incomingTraceId.ToHexString()}-{incomingParentSpanId.ToHexString()}-01");

        // Act
        using HttpResponseMessage response = await client.SendAsync(request);

        // Assert
        Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Task completedTask = await Task.WhenAny(recordedSqlActivity.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.AreSame(recordedSqlActivity.Task, completedTask, "A request reading from SQL Server should produce a SQL client span in the request's trace.");

        Activity sqlActivity = await recordedSqlActivity.Task;
        Assert.IsTrue(sqlActivity.Recorded, "The SQL span should be recorded.");
        Assert.AreEqual(ActivityKind.Client, sqlActivity.Kind, "The span should be a client span.");
    }

    /// <summary>
    /// Tests that a failed SQL command is exported with its error status and SQL error number,
    /// but without the raw SQL Server message, which can contain customer values.
    /// </summary>
    [TestMethod]
    public void TestOpenTelemetryOmitsRawSqlErrorMessageFromSqlClientSpan()
    {
        // Arrange
        const string SENSITIVE_VALUE = "customer-value";
        SetUpTelemetryInConfig(CONFIG_WITH_TELEMETRY, true, "http://localhost:4317", "key=key", OtlpExportProtocol.Grpc);

        // Registered after Startup's processors, so it sees each span as an exporter would.
        ConcurrentQueue<Activity> endedActivities = new();
        string[] args = new[]
        {
            $"--ConfigFileName={CONFIG_WITH_TELEMETRY}"
        };
        using TestServer server = new(Program.CreateWebHostBuilder(args).ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(new CapturingProcessor(endedActivities)))));
        Assert.IsNotNull(server.Services.GetService<TracerProvider>(), "TracerProvider should be registered.");

        using SqlConnection connection = new(GetConnectionStringFromEnvironmentConfig(environment: TestCategory.MSSQL));
        connection.Open();
        using SqlCommand command = new($"SELECT CAST('{SENSITIVE_VALUE}' AS INT)", connection);

        using Activity parent = new("test-parent");
        parent.SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        parent.Start();

        // Act
        SqlException exception = Assert.ThrowsException<SqlException>(() => command.ExecuteNonQuery());

        // Assert
        StringAssert.Contains(exception.Message, SENSITIVE_VALUE, "The raw SQL error should echo the value for this test to be meaningful.");
        Activity sqlActivity = endedActivities.Single(activity =>
            activity.TraceId == parent.TraceId
            && activity.Source.Name == SqlClientStatusDescriptionProcessor.SQLCLIENT_ACTIVITY_SOURCE_NAME);
        Assert.AreEqual(ActivityStatusCode.Error, sqlActivity.Status, "The error status should be kept.");
        Assert.AreEqual(exception.Number.ToString(), sqlActivity.GetTagItem("db.response.status_code"), "The SQL error number should be kept.");
        Assert.IsNull(sqlActivity.StatusDescription, "The raw SQL error message should be removed.");
        Assert.IsFalse(sqlActivity.TagObjects.Any(tag => tag.Value?.ToString().Contains(SENSITIVE_VALUE) == true), "No tag should contain the raw value.");
        Assert.IsFalse(sqlActivity.Events.Any(), "No exception event should be recorded.");
    }

    private sealed class CapturingProcessor(ConcurrentQueue<Activity> activities) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity) => activities.Enqueue(activity);
    }
}
