// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Azure.DataApiBuilder.Core.Telemetry.Product
{
    /// <summary>
    /// Immutable CLI delivery envelope, independent of engine configuration epochs.
    /// </summary>
    internal sealed record CliTelemetryEvent(
        Guid EventId,
        Guid SessionId,
        long Sequence,
        DateTimeOffset OccurredAt,
        string Name,
        ImmutableDictionary<string, string> Properties) : IProductTelemetryEvent
    {
        // Real usage. The field remains so events from the rollout validation stay distinguishable.
        public bool IsSynthetic => false;
    }
}
