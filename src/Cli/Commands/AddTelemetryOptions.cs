// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.IO.Abstractions;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Product;
using Cli.Constants;
using CommandLine;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using static Cli.Utils;

namespace Cli.Commands
{
    /// <summary>
    /// Telemetry command options
    /// </summary>
    [Verb("add-telemetry", isDefault: false, HelpText = "Add telemetry for Data Api builder Application", Hidden = false)]
    public class AddTelemetryOptions : Options
    {
        public AddTelemetryOptions(
            string? appInsightsConnString = null,
            CliBool? appInsightsEnabled = null,
            string? openTelemetryEndpoint = null,
            CliBool? openTelemetryEnabled = null,
            string? openTelemetryHeaders = null,
            OtlpExportProtocol? openTelemetryExportProtocol = null,
            string? openTelemetryServiceName = null,
            string? config = null) : base(config)
        {
            AppInsightsConnString = appInsightsConnString;
            AppInsightsEnabled = appInsightsEnabled;
            OpenTelemetryEndpoint = openTelemetryEndpoint;
            OpenTelemetryEnabled = openTelemetryEnabled;
            OpenTelemetryHeaders = openTelemetryHeaders;
            OpenTelemetryExportProtocol = openTelemetryExportProtocol;
            OpenTelemetryServiceName = openTelemetryServiceName;
        }

        // Connection string for the Application Insights resource to which telemetry data should be sent.
        // This option is required and must be provided with a valid connection string when using app insights.
        [Option("app-insights-conn-string", Required = false, HelpText = "Connection string for the Application Insights resource for telemetry data")]
        public string? AppInsightsConnString { get; }

        // To specify whether Application Insights telemetry should be enabled. This flag is optional. If omitted, the value in the config is kept, else it is false.
        [Option("app-insights-enabled", Required = false, HelpText = "Enable/Disable Application Insights. Default: keep the value in the config, else false.")]
        public CliBool? AppInsightsEnabled { get; }

        // Connection string for the Open Telemetry resource to which telemetry data should be sent.
        // This option is required and must be provided with a valid connection string when using open telemetry.
        [Option("otel-endpoint", Required = false, HelpText = "Endpoint for Open Telemetry for telemetry data")]
        public string? OpenTelemetryEndpoint { get; }

        // To specify whether Open Telemetry telemetry should be enabled. This flag is optional. If omitted, the value in the config is kept, else it is false.
        [Option("otel-enabled", Required = false, HelpText = "Enable/Disable OTEL. Default: keep the value in the config, else false.")]
        public CliBool? OpenTelemetryEnabled { get; }

        // Headers for the Open Telemetry resource to which telemetry data should be sent.
        [Option("otel-headers", Required = false, HelpText = "Headers for Open Telemetry for telemetry data")]
        public string? OpenTelemetryHeaders { get; }

        // Specify the Open Telemetry protocol. This flag is optional. If omitted, the value in the config is kept, else it is grpc.
        [Option("otel-protocol", Required = false, HelpText = "Accepted: grpc, httpprotobuf. Default: keep the value in the config, else grpc.")]
        public OtlpExportProtocol? OpenTelemetryExportProtocol { get; }

        // Service Name for the Open Telemetry resource to which telemetry data should be sent. This flag is optional. If omitted, the value in the config is kept, else it is dab.
        [Option("otel-service-name", Required = false, HelpText = "Service name for Open Telemetry. Default: keep the value in the config, else dab.")]
        public string? OpenTelemetryServiceName { get; }

        public int Handler(ILogger logger, FileSystemRuntimeConfigLoader loader, IFileSystem fileSystem)
        {
            logger.LogInformation("{productName} {version}", PRODUCT_NAME, ProductInfo.GetProductVersion());

            bool isSuccess = ConfigGenerator.TryAddTelemetry(this, loader, fileSystem);

            if (isSuccess)
            {
                logger.LogInformation("Successfully added telemetry to the configuration file.");
            }
            else
            {
                logger.LogError("Failed to add telemetry to the configuration file.");
            }

            return isSuccess ? CliReturnCode.SUCCESS : CliReturnCode.GENERAL_ERROR;
        }
    }
}
