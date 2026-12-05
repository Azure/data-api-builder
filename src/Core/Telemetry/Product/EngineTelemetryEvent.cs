// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Azure.DataApiBuilder.Core.Telemetry.Product
{
    /// <summary>
    /// Immutable delivery envelope. Retries retain this instance, including its event identity
    /// and occurrence time; they do not represent additional observations.
    /// </summary>
    internal sealed record EngineTelemetryEvent(
        Guid EventId,
        Guid SessionId,
        long Sequence,
        DateTimeOffset OccurredAt,
        long ConfigurationEpoch,
        string Name,
        ImmutableDictionary<string, string> Properties) : IProductTelemetryEvent
    {
        // Real usage. The field remains so events from the rollout validation stay distinguishable.
        public bool IsSynthetic => false;
    }
}
