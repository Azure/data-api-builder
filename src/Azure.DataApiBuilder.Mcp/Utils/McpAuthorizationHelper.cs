// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Mcp.Core;
using Azure.DataApiBuilder.Mcp.Model;
using Microsoft.AspNetCore.Http;

namespace Azure.DataApiBuilder.Mcp.Utils
{
    /// <summary>
    /// Helper class for MCP tool authorization operations.
    /// </summary>
    public static class McpAuthorizationHelper
    {
        /// <summary>
        /// Validates if the current request has a valid role context.
        /// </summary>
        public static bool ValidateRoleContext(
            HttpContext? httpContext,
            IAuthorizationResolver authResolver,
            out string error)
        {
            error = string.Empty;

            if (httpContext is null || !authResolver.IsValidRoleContext(httpContext))
            {
                error = "Unable to resolve a valid role context";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Tries to resolve an authorized role for the given entity and operation.
        /// Uses DAB's single-role request model: the value of the
        /// <see cref="AuthorizationResolver.CLIENT_ROLE_HEADER"/> header is treated as one atomic role
        /// (already validated by <see cref="IAuthorizationResolver.IsValidRoleContext"/> against
        /// <see cref="System.Security.Claims.ClaimsPrincipal.IsInRole"/>), matching REST, GraphQL, and the other MCP tools.
        /// </summary>
        public static bool TryResolveAuthorizedRole(
            HttpContext httpContext,
            IAuthorizationResolver authorizationResolver,
            string entityName,
            EntityActionOperation operation,
            out string? effectiveRole,
            out string error)
        {
            effectiveRole = null;
            error = string.Empty;

            string roleHeader = httpContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER].ToString();

            if (string.IsNullOrWhiteSpace(roleHeader))
            {
                error = "Client role header is missing or empty.";
                return false;
            }

            if (!authorizationResolver.AreRoleAndOperationDefinedForEntity(entityName, roleHeader, operation))
            {
                error = $"You do not have permission to perform {operation} operation for this entity.";
                return false;
            }

            effectiveRole = roleHeader;
            return true;
        }

        /// <summary>
        /// Determines whether a tool is included in <c>tools/list</c> for the current role.
        /// Stored-procedure custom tools require the same Execute permission as their invocation,
        /// both currently and in the configuration the tool was built from, so that a list request
        /// overlapping a reload never pairs metadata with permissions it wasn't published with.
        /// Other tools are always listed.
        /// </summary>
        internal static bool IsToolListable(
            IMcpTool tool,
            HttpContext? httpContext,
            IAuthorizationResolver? authorizationResolver)
        {
            if (tool is not DynamicCustomTool customTool)
            {
                return true;
            }

            return authorizationResolver is not null
                && ValidateRoleContext(httpContext, authorizationResolver, out _)
                && TryResolveAuthorizedRole(
                    httpContext!, authorizationResolver, customTool.EntityName, EntityActionOperation.Execute, out string? role, out _)
                && customTool.AllowsExecute(role!);
        }

        /// <summary>
        /// Validates that the resolved role is authorized to write/access the specific set of columns
        /// for the given operation. This is the column-level counterpart to
        /// <see cref="TryResolveAuthorizedRole"/>, which only performs entity/operation-level authorization.
        /// Mutation tools (create_record, update_record) must call this after resolving the effective role
        /// and before forwarding the payload to the mutation engine, mirroring the column-level checks
        /// already enforced by REST (ColumnsPermissionsRequirement) and the read-side MCP tools.
        /// </summary>
        public static bool AreColumnsAuthorizedForOperation(
            IAuthorizationResolver authorizationResolver,
            string entityName,
            string role,
            EntityActionOperation operation,
            IEnumerable<string> columns,
            out string error)
        {
            error = string.Empty;

            List<string> requestedColumns = columns?.ToList() ?? new List<string>();

            // No columns supplied means nothing is written, so there is nothing to restrict.
            if (requestedColumns.Count == 0)
            {
                return true;
            }

            if (!authorizationResolver.AreColumnsAllowedForOperation(entityName, role, operation, requestedColumns))
            {
                error = $"You do not have permission to access one or more of the specified columns for the {operation} operation on this entity.";
                return false;
            }

            return true;
        }
    }
}
