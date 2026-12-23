// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Azure.DataApiBuilder.Config.Telemetry;

namespace Azure.DataApiBuilder.Core.Telemetry.Product.Export
{
    /// <summary>Shared, read-only preflight. Never initializes an SDK sender or contacts a destination.</summary>
    internal static class ProductTelemetryBootstrap
    {
        internal const string TEST_MODE_VARIABLE = ProductTelemetryPolicy.TEST_MODE_ENV_VAR;
        internal const string OPT_OUT_VARIABLE = ProductTelemetryPolicy.OPT_OUT_ENV_VAR;
        internal const string CONNECTION_STRING_VARIABLE = "DAB_PRODUCT_TELEMETRY_CONNECTION_STRING";

        /// <summary>Assembly metadata key the release pipeline sets on the CLI and engine assemblies.</summary>
        internal const string RELEASE_CONNECTION_STRING_METADATA = "DabProductTelemetryConnectionString";

        /// <summary>
        /// On by default when the release pipeline embedded a destination in the host's assembly.
        /// Builds from source have none and send nothing; DAB_TELEMETRY_OPT_OUT always wins.
        /// </summary>
        internal static bool TryGetDestination(Assembly productAssembly, [NotNullWhen(true)] out ApplicationInsightsTelemetryDestination? destination)
            => TryGetDestination(Environment.GetEnvironmentVariable, () => GetReleaseConnectionString(productAssembly), out destination);

        /// <summary>Test seam for optional environment failures and short-circuiting, without changing process settings.</summary>
        internal static bool TryGetDestination(
            Func<string, string?> readEnvironmentVariable,
            Func<string?> readReleaseConnectionString,
            [NotNullWhen(true)] out ApplicationInsightsTelemetryDestination? destination)
        {
            destination = null;
            try
            {
                ArgumentNullException.ThrowIfNull(readEnvironmentVariable);
                ArgumentNullException.ThrowIfNull(readReleaseConnectionString);
                string? optOut = readEnvironmentVariable(OPT_OUT_VARIABLE);
                if (ProductTelemetryPolicy.IsOptedOut(optOut))
                {
                    return false;
                }

                // Test mode routes only to its explicit destination, never falling back to the release
                // destination. Customer Application Insights configuration is never a fallback either.
                string? connectionString = ProductTelemetryPolicy.IsSyntheticCollectionEnabled(readEnvironmentVariable(TEST_MODE_VARIABLE), optOut)
                    ? readEnvironmentVariable(CONNECTION_STRING_VARIABLE)
                    : readReleaseConnectionString();
                return ApplicationInsightsTelemetryDestination.TryParse(connectionString, out destination);
            }
            catch (Exception)
            {
                // Optional telemetry must not prevent either the CLI or the engine from starting.
                destination = null;
                return false;
            }
        }

        internal static string? GetReleaseConnectionString(Assembly productAssembly) => productAssembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == RELEASE_CONNECTION_STRING_METADATA)?.Value;
    }
}
