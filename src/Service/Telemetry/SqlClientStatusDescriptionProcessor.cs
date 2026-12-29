// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics;
using OpenTelemetry;

namespace Azure.DataApiBuilder.Service.Telemetry
{
    /// <summary>
    /// Removes the status description from failed SqlClient spans. The instrumentation copies SqlException.Message
    /// into it, and SQL Server can echo customer values in that message (e.g. duplicate key violations).
    /// The error status and the db.response.status_code tag (SQL error number) are kept.
    /// Must be registered before any exporter.
    /// </summary>
    internal sealed class SqlClientStatusDescriptionProcessor : BaseProcessor<Activity>
    {
        internal const string SQLCLIENT_ACTIVITY_SOURCE_NAME = "OpenTelemetry.Instrumentation.SqlClient";

        public override void OnEnd(Activity activity)
        {
            if (activity.Source.Name == SQLCLIENT_ACTIVITY_SOURCE_NAME && activity.StatusDescription is not null)
            {
                activity.SetStatus(activity.Status);
            }
        }
    }
}
