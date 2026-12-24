// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Net;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.GraphQLBuilder;
using HotChocolate.Configuration;
using HotChocolate.Language;
using HotChocolate.Types.Descriptors.Configurations;

namespace Azure.DataApiBuilder.Core.Authorization;

// Cosmos supplies its own SDL; its output fields still need the grants from the runtime config.
internal sealed class CosmosReadFieldAuthorizationInterceptor(DocumentNode cosmosObjects, IAuthorizationResolver permissions) : TypeInterceptor
{
    private readonly Dictionary<string, string> _entitiesByType = cosmosObjects.Definitions.OfType<ObjectTypeDefinitionNode>()
        .ToDictionary(type => type.Name.Value, GraphQLNaming.ObjectTypeToEntityName, StringComparer.Ordinal);

    public override void OnBeforeCompleteType(ITypeCompletionContext completionContext, TypeSystemConfiguration? definition)
    {
        if (definition is not ObjectTypeConfiguration type || !_entitiesByType.TryGetValue(type.Name, out string? entity))
        {
            return;
        }

        foreach (ObjectFieldConfiguration field in type.Fields)
        {
            if (field.IsIntrospectionField)
            {
                continue;
            }

            string[] columns = [field.Name];
            field.MiddlewareConfigurations.Add(new(next => context =>
            {
                if (context.Operation.Kind is OperationType.Query or OperationType.Mutation &&
                    !permissions.AreColumnsAllowedForOperation(entity, AuthorizationResolver.GetRoleOfGraphQLRequest(context), EntityActionOperation.Read, columns))
                {
                    string message = context.Operation.Kind == OperationType.Mutation
                        ? "The mutation operation was successful but the current user is unauthorized to view this field."
                        : DataApiBuilderException.AUTHORIZATION_FAILURE;
                    throw new DataApiBuilderException(message, HttpStatusCode.Forbidden,
                        DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed);
                }

                return next(context);
            }));
        }
    }
}
