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
        // Every event is labeled synthetic until the initial release rollout is validated.
        public bool IsSynthetic { get; } = true;
    }
}
