// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.GraphQLBuilder;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Directives;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Mutations;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Sql;
using Azure.DataApiBuilder.Service.Services;
using Azure.DataApiBuilder.Service.Tests.GraphQLBuilder.Helpers;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Types;
using Humanizer;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.GraphQLBuilder
{
    [TestClass]
    public class MutationBuilderTests
    {
        private Dictionary<string, EntityMetadata> _entityPermissions;

        /// <summary>
        /// Create stub entityPermissions to enable MutationBuilder to create
        /// mutations in GraphQL schema. Without permissions present
        /// (i.e. no roles defined for action on entity), then mutation
        /// will not be created in schema since it is inaccessible
        /// as stated by permissions configuration.
        /// </summary>
        [TestInitialize]
        public void SetupEntityPermissionsMap()
        {
            _entityPermissions = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                    new string[] { "Foo", "Baz", "Bar" },
                    new EntityActionOperation[] { EntityActionOperation.Create, EntityActionOperation.Update, EntityActionOperation.Delete },
                    new string[] { "anonymous", "authenticated" }
                    );
        }

        private static Entity GenerateEmptyEntity()
        {
            return new Entity(
                Source: new("dbo.entity", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: false),
                GraphQL: new("Foo", "Foos", Enabled: true),
                Permissions: Array.Empty<EntityPermission>(),
                Relationships: new(),
                Mappings: new());
        }

        [DataTestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Simple Type")]
        [DataRow(new string[] { "authenticated" }, true,
            DisplayName = "Validates @authorize directive is added.")]
        [DataRow(new string[] { "anonymous" }, false,
            DisplayName = "Validates @authorize directive is NOT added.")]
        [DataRow(new string[] { "anonymous", "authenticated" }, false,
            DisplayName = "Validates @authorize directive is NOT added - multiple roles")]
        public void CanGenerateCreateMutationWith_SimpleType(
            IEnumerable<string> roles,
            bool isAuthorizeDirectiveExpected)
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, EntityMetadata> entityPermissionsMap
                = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                    new string[] { "Foo" },
                    new EntityActionOperation[] { EntityActionOperation.Create },
                    roles);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: entityPermissionsMap
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            Assert.AreEqual(1, query.Fields.Count(f => f.Name.Value == $"createFoo"));
            FieldDefinitionNode createField =
                query.Fields.Where(f => f.Name.Value == $"createFoo").First();
            Assert.AreEqual(expected: isAuthorizeDirectiveExpected ? 1 : 0,
                actual: createField.Directives.Where(x => x.Name.Value is GraphQLUtils.AUTHORIZE_DIRECTIVE).Count());
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        public void WillFailToCreateMutationWhenUnrecognisedTypeProvided()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: Date!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DataApiBuilderException ex = Assert.ThrowsException<DataApiBuilderException>(
                () => MutationBuilder.Build(root,
                    entityNameToDatabasetype,
                    new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                    entityPermissionsMap: _entityPermissions
                    ),
                "The type Date is not a known GraphQL type, and cannot be used in this schema."
            );
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ErrorInInitialization, ex.SubStatusCode);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        public void CreateMutationInputName()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            Assert.AreEqual("CreateFooInput", field.Arguments[0].Type.NamedType().Name.Value);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Simple Type")]
        public void CreateMutationExcludeIdFromSqlInput_SimpleType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID! @autoGenerated
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.MSSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            Assert.AreEqual(1, field.Arguments.Count);

            InputObjectTypeDefinitionNode argType = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is INamedSyntaxNode node && node.Name == field.Arguments[0].Type.NamedType().Name);
            Assert.AreEqual(1, argType.Fields.Count);
            Assert.AreEqual("bar", argType.Fields[0].Name.Value);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Mutation Builder - Update")]
        [TestCategory("Mutation Builder - Delete")]
        public void MutationExcludedForAllAutogeneratedFields()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID! @autoGenerated
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.MSSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions);

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            List<String> fieldNames = query.Fields.Select(f => f.Name.Value).ToList();

            // Assert that "createFoo" and "updateFoo" are not present
            Assert.IsFalse(fieldNames.Contains("createFoo"), "createFoo should not be present");
            Assert.IsFalse(fieldNames.Contains("updateFoo"), "updateFoo should not be present");
            Assert.IsTrue(fieldNames.Contains("deleteFoo"), "deleteFoo should be present");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Simple Type")]
        public void CreateMutationIncludeIdCosmosInput_SimpleType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            Assert.AreEqual(1, field.Arguments.Count);

            InputObjectTypeDefinitionNode argType = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is INamedSyntaxNode node && node.Name == field.Arguments[0].Type.NamedType().Name);
            Assert.AreEqual(2, argType.Fields.Count);
            Assert.AreEqual("id", argType.Fields[0].Name.Value);
            Assert.AreEqual("bar", argType.Fields[1].Name.Value);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Complex Type")]
        public void CanGenerateCreateMutationWith_ComplexType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            Assert.AreEqual(1, query.Fields.Count(f => f.Name.Value == $"createFoo"));
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Complex Type")]
        public void CreateMutationIncludeIdFromInput_ComplexType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(3, inputObj.Fields.Count);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CanGenerateCreateMutationWith_NestedType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: Bar!
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabasetype = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabasetype,
                new(new Dictionary<string, Entity> {
                    { "Foo", GenerateEmptyEntity() with { GraphQL = new("Foo", "Foos") } },
                    { "Bar", GenerateEmptyEntity() with { GraphQL = new("Bar", "Bars") } }
                }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            Assert.AreEqual(1, query.Fields.Count(f => f.Name.Value == $"createFoo"));
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CreateMutationExcludeIdFromInput_NestedTypeNonNullable()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: Bar!
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("CreateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[1].Type.IsNonNullType(), "bar field shouldn't be null");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CreateMutationExcludeIdFromInput_NestedTypeNullable()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: Bar
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("CreateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsFalse(inputObj.Fields[1].Type.IsNonNullType(), "bar field should be null");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CreateMutationExcludeIdFromInput_NestedListTypeNonNullable()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: [Bar!]!
}

type Bar @model(name:""Bar"") {
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("CreateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[1].Type.IsNonNullType(), "bar field shouldn't be null");
            Assert.IsTrue(inputObj.Fields[1].Type.InnerType().IsListType(), "bar field should be a list");
            Assert.IsTrue(inputObj.Fields[1].Type.InnerType().InnerType().IsNonNullType(), "list fields aren't nullable");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CreateMutationExcludeIdFromInput_NullableListTypeNonNullableItems()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: [Bar!]
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("CreateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsFalse(inputObj.Fields[1].Type.IsNonNullType(), "bar field should be null");
            Assert.IsTrue(inputObj.Fields[1].Type.IsListType(), "bar field should be a list");
            Assert.IsTrue(inputObj.Fields[1].Type.InnerType().IsNonNullType(), "list fields aren't nullable");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("Schema Builder - Nested Type")]
        public void CreateMutationExcludeIdFromInput_NestedListTypeNullable()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: [Bar]
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("CreateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsFalse(inputObj.Fields[1].Type.IsNonNullType(), "bar field should be null");
            Assert.IsTrue(inputObj.Fields[1].Type.IsListType(), "bar field should be a list");
            Assert.IsFalse(inputObj.Fields[1].Type.InnerType().IsNonNullType(), "list fields are nullable");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        public void CreateMutationExcludeAutoGeneratedFieldFromInput()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    primaryKey: ID! @primaryKey @autoGenerated
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.MSSQL },
            };

            Entity entity = GenerateEmptyEntity();
            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);

            Assert.AreEqual(1, inputObj.Fields.Count);
            Assert.AreEqual("bar", inputObj.Fields[0].Name.Value);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        public void CreateMutationIncludePrimaryKeyOnInputIfNotAutoGenerated()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    primaryKey: ID! @primaryKey
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };
            Entity entity = GenerateEmptyEntity();
            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            InputValueDefinitionNode inputArg = field.Arguments[0];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);

            Assert.AreEqual(2, inputObj.Fields.Count);
            Assert.AreEqual("primaryKey", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Delete")]
        [TestCategory("Schema Builder - Simple Type")]
        public void CanGenerateDeleteMutationWith_SimpleType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            Assert.AreEqual(1, query.Fields.Count(f => f.Name.Value == $"deleteFoo"));
        }

        [DataTestMethod]
        [TestCategory("Mutation Builder - Delete")]
        [TestCategory("Schema Builder - Simple Type")]
        [DataRow(new string[] { "authenticated" }, true,
            DisplayName = "Validates @authorize directive is added.")]
        [DataRow(new string[] { "anonymous" }, false,
            DisplayName = "Validates @authorize directive is NOT added.")]
        [DataRow(new string[] { "anonymous", "authenticated" }, false,
            DisplayName = "Validates @authorize directive is NOT added - multiple roles")]
        public void DeleteMutationIdAsInput_SimpleType(
            IEnumerable<string> roles,
            bool isAuthorizeDirectiveExpected)
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, EntityMetadata> entityPermissionsMap
                = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                    new string[] { "Foo" },
                    new EntityActionOperation[] { EntityActionOperation.Delete },
                    roles);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: entityPermissionsMap
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"deleteFoo");
            Assert.AreEqual(2, field.Arguments.Count);
            Assert.AreEqual("id", field.Arguments[0].Name.Value);
            Assert.AreEqual("ID", field.Arguments[0].Type.NamedType().Name.Value);
            Assert.IsTrue(field.Arguments[0].Type.IsNonNullType());
            Assert.AreEqual("_partitionKeyValue", field.Arguments[1].Name.Value);
            Assert.AreEqual("String", field.Arguments[1].Type.NamedType().Name.Value);
            Assert.IsTrue(field.Arguments[1].Type.IsNonNullType());

            FieldDefinitionNode deleteField =
                query.Fields.Where(f => f.Name.Value == $"deleteFoo").First();
            Assert.AreEqual(expected: isAuthorizeDirectiveExpected ? 1 : 0,
                actual: deleteField.Directives.Where(x => x.Name.Value is "authorize").Count());
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Update")]
        [TestCategory("Schema Builder - Simple Type")]
        public void CanGenerateUpdateMutationWith_SimpleType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            Assert.AreEqual(1, query.Fields.Count(f => f.Name.Value == $"updateFoo"));
        }

        [DataTestMethod]
        [DataRow("item", DatabaseType.MSSQL)]
        [DataRow("id,item", DatabaseType.PostgreSQL)]
        [DataRow("item,id", DatabaseType.MySQL)]
        [DataRow("id,item,otherId", DatabaseType.DWSQL)]
        [TestCategory("Mutation Builder - Update")]
        public void UpdateMutationRejectsReservedPrimaryKeyName(string primaryKeys, DatabaseType databaseType)
        {
            string[] keys = primaryKeys.Split(',');
            string fields = string.Join(" ", keys.Select(key => $"{key}: Int! @primaryKey"));
            DocumentNode root = Utf8GraphQLParser.Parse(
                $"type Foo @model(name: \"Foo\") {{ {fields} value: String }}");

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                MutationBuilder.Build(
                    root,
                    new Dictionary<string, DatabaseType> { ["Foo"] = databaseType },
                    new(new Dictionary<string, Entity> { ["Foo"] = GenerateEmptyEntity() }),
                    entityPermissionsMap: _entityPermissions));

            Assert.AreEqual(HttpStatusCode.BadRequest, exception.StatusCode);
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ConfigValidationError, exception.SubStatusCode);
            StringAssert.Contains(exception.Message, "Foo");
            StringAssert.Contains(exception.Message, "'item'");
            StringAssert.Contains(exception.Message, "field mappings");
            StringAssert.Contains(exception.Message, "'itemId'");
        }

        [DataTestMethod]
        [DataRow("id")]
        [DataRow("Item")]
        [DataRow("item1")]
        [TestCategory("Mutation Builder - Update")]
        public void UpdateMutationPreservesItemPayloadForAllowedPrimaryKeys(string primaryKey)
        {
            DocumentNode root = Utf8GraphQLParser.Parse(
                $"type Foo @model(name: \"Foo\") {{ {primaryKey}: Int! @primaryKey item: String }}");
            DocumentNode mutations = MutationBuilder.Build(
                root,
                new Dictionary<string, DatabaseType> { ["Foo"] = DatabaseType.MSSQL },
                new(new Dictionary<string, Entity> { ["Foo"] = GenerateEmptyEntity() }),
                entityPermissionsMap: _entityPermissions);

            FieldDefinitionNode update = GetMutationNode(mutations).Fields.Single(field => field.Name.Value == "updateFoo");
            CollectionAssert.AreEqual(
                new[] { primaryKey, "item" }, update.Arguments.Select(argument => argument.Name.Value).ToArray());
            CreateSchemaBuilderForCreateInputs(mutations, "updateFoo")
                .AddResolver("Query", "inspect", _ => true)
                .Create();
        }

        [DataTestMethod]
        [DataRow(EntityActionOperation.Read)]
        [DataRow(EntityActionOperation.Create)]
        [DataRow(EntityActionOperation.Delete)]
        [TestCategory("Mutation Builder - Update")]
        public void ReservedPrimaryKeyNameIsAllowedWithoutUpdateMutation(EntityActionOperation operation)
        {
            DocumentNode root = Utf8GraphQLParser.Parse(
                "type Foo @model(name: \"Foo\") { item: Int! @primaryKey value: String }");
            Dictionary<string, EntityMetadata> permissions = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                new[] { "Foo" }, new[] { operation }, new[] { "anonymous" });

            DocumentNode mutations = MutationBuilder.Build(
                root,
                new Dictionary<string, DatabaseType> { ["Foo"] = DatabaseType.MSSQL },
                new(new Dictionary<string, Entity> { ["Foo"] = GenerateEmptyEntity() }),
                entityPermissionsMap: permissions);

            if (operation is EntityActionOperation.Read)
            {
                Assert.AreEqual(0, mutations.Definitions.Count);
            }
            else
            {
                FieldDefinitionNode mutation = GetMutationNode(mutations).Fields.Single();
                Assert.AreEqual($"{operation.ToString().ToLowerInvariant()}Foo", mutation.Name.Value);
                Assert.AreEqual("item", mutation.Arguments.Single().Name.Value);
            }
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Update")]
        [TestCategory("Schema Builder - Simple Type")]
        public void UpdateMutationInputAllFieldsOptionable_SimpleType()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"updateFoo");
            Assert.AreEqual(3, field.Arguments.Count);

            InputObjectTypeDefinitionNode argType = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is INamedSyntaxNode node && node.Name == field.Arguments[2].Type.NamedType().Name);
            Assert.AreEqual(2, argType.Fields.Count);
            Assert.AreEqual("id", argType.Fields[0].Name.Value);
            Assert.AreEqual("bar", argType.Fields[1].Name.Value);
        }

        [DataTestMethod]
        [TestCategory("Mutation Builder - Update")]
        [TestCategory("Schema Builder - Simple Type")]
        [DataRow(new string[] { "authenticated" }, true,
            DisplayName = "Validates @authorize directive is added.")]
        [DataRow(new string[] { "anonymous" }, false,
            DisplayName = "Validates @authorize directive is NOT added.")]
        [DataRow(new string[] { "anonymous", "authenticated" }, false,
            DisplayName = "Validates @authorize directive is NOT added - multiple roles")]
        public void UpdateMutationIdFieldAsArgument_SimpleType(
            IEnumerable<string> roles,
            bool isAuthorizeDirectiveExpected)
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, EntityMetadata> entityPermissionsMap
                = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                    new string[] { "Foo" },
                    new EntityActionOperation[] { EntityActionOperation.Update },
                    roles);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: entityPermissionsMap
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"updateFoo");
            Assert.AreEqual(3, field.Arguments.Count);
            Assert.AreEqual("id", field.Arguments[0].Name.Value);
            Assert.AreEqual("ID", field.Arguments[0].Type.NamedType().Name.Value);
            Assert.IsTrue(field.Arguments[0].Type.IsNonNullType());
            Assert.AreEqual("_partitionKeyValue", field.Arguments[1].Name.Value);
            Assert.AreEqual("String", field.Arguments[1].Type.NamedType().Name.Value);
            Assert.IsTrue(field.Arguments[1].Type.IsNonNullType());

            FieldDefinitionNode collectionField =
                query.Fields.Where(f => f.Name.Value == $"updateFoo").First();
            Assert.AreEqual(expected: isAuthorizeDirectiveExpected ? 1 : 0,
                actual: field.Directives.Where(x => x.Name.Value is "authorize").Count());
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Updated")]
        [TestCategory("Schema Builder - Nested Type")]
        public void UpdateMutationWithNestedInnerObject_NonNullableListTypeNonNullableItems()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    bar: [Bar!]!
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            (DocumentNode mutationRoot, FieldDefinitionNode field) = GenerateTestMutationFieldNodes(gql);
            InputValueDefinitionNode inputArg = field.Arguments[2];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[0].Type.IsNonNullType(), "id field shouldn't be null");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("UpdateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsTrue(inputObj.Fields[1].Type.IsNonNullType(), "bar field shouldn't be null");
            Assert.IsTrue(inputObj.Fields[1].Type.InnerType().IsListType(), "bar field should be a list");
            Assert.IsTrue(inputObj.Fields[1].Type.InnerType().InnerType().IsNonNullType(), "list fields aren't nullable");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Updated")]
        [TestCategory("Schema Builder - Nested Type")]
        public void UpdateMutationWithNestedInnerObject_NullableListTypeNullableItems()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID
    bar: [Bar]
}

type Bar @model(name:""Bar""){
    baz: Int
}
                ";

            (DocumentNode mutationRoot, FieldDefinitionNode field) = GenerateTestMutationFieldNodes(gql);
            InputValueDefinitionNode inputArg = field.Arguments[2];
            InputObjectTypeDefinitionNode inputObj = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name == inputArg.Type.NamedType().Name);
            Assert.AreEqual(2, inputObj.Fields.Count);

            Assert.AreEqual("id", inputObj.Fields[0].Name.Value);
            Assert.AreEqual("ID", inputObj.Fields[0].Type.NamedType().Name.Value);
            Assert.IsFalse(inputObj.Fields[0].Type.IsNonNullType(), "id field should allow null for schema validation");

            Assert.AreEqual("bar", inputObj.Fields[1].Name.Value);
            Assert.AreEqual("UpdateBarInput", inputObj.Fields[1].Type.NamedType().Name.Value);
            Assert.IsFalse(inputObj.Fields[1].Type.IsNonNullType(), "bar field shouldn't be null");
            Assert.IsTrue(inputObj.Fields[1].Type.IsListType(), "bar field should be a list");
            Assert.IsFalse(inputObj.Fields[1].Type.InnerType().IsNonNullType(), "list fields should be nullable");
        }

        [TestMethod]
        [TestCategory("Mutation Builder - Create")]
        public void CreateMutationWillCreateNestedModelsOnInputForCosmos()
        {
            string gql =
                @"
type Foo @model(name:""Foo"") {
    id: ID!
    baz: Baz!
}

type Baz @model(name:""Baz""){
    id: ID!
    x: String!
}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Baz", DatabaseType.CosmosDB_NoSQL }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(
                    root,
                    entityNameToDatabaseType,
                    new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Baz", GenerateEmptyEntity() } }),
                    entityPermissionsMap: _entityPermissions
                    );
            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"createFoo");
            Assert.AreEqual(1, field.Arguments.Count);

            InputObjectTypeDefinitionNode argType = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is INamedSyntaxNode node && node.Name == field.Arguments[0].Type.NamedType().Name);
            Assert.AreEqual(2, argType.Fields.Count);
            Assert.AreEqual("id", argType.Fields[0].Name.Value);
            Assert.AreEqual("baz", argType.Fields[1].Name.Value);
        }

        [DataTestMethod]
        [DataRow(1, "int", "Int")]
        [DataRow("test", "string", "String")]
        [DataRow(true, "boolean", "Boolean")]
        [DataRow(1.2f, "float", "Float")]
        [TestCategory("Mutation Builder - Create")]
        public async Task CreateMutationWillHonorDefaultValue(object defaultValue, string fieldName, string fieldType)
        {
            string defaultLiteral = JsonSerializer.Serialize(defaultValue);
            string gql =
                @$"
type Foo @model(name:""Foo"") {{
    id: {fieldType}! @defaultValue(value: {{ {fieldName}: {defaultLiteral} }})
}}
                ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            InputObjectTypeDefinitionNode createFooInput = (InputObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is InputObjectTypeDefinitionNode node && node.Name.Value == "CreateFooInput");

            Assert.AreEqual(defaultLiteral, createFooInput.Fields[0].DefaultValue.ToString());

            Dictionary<string, object?> capturedInput = null;
            IRequestExecutor executor = CreateSchemaBuilderForCreateInputs(mutationRoot)
                .AddResolver("Query", "inspect", context =>
                {
                    capturedInput = context.ArgumentValue<Dictionary<string, object?>>("item");
                    return true;
                })
                .Create()
                .MakeExecutable();

            OperationResult result = (await executor.ExecuteAsync("{ inspect(item: {}) }")).ExpectOperationResult();
            Assert.AreEqual(0, result.Errors.Count, string.Join(" | ", result.Errors.Select(error => error.ToString())));
            Assert.IsNotNull(capturedInput);
            Assert.AreEqual(defaultLiteral, JsonSerializer.Serialize(capturedInput["id"]),
                "A typed Cosmos default must still be supplied when the input field is omitted.");
        }

        [DataTestMethod]
        [DataRow(DatabaseType.MSSQL, typeof(int), "((1))", "7", false)]
        [DataRow(DatabaseType.MSSQL, typeof(int), "((42))", "7", false)]
        [DataRow(DatabaseType.MSSQL, typeof(int), "(rand())", "7", false)]
        [DataRow(DatabaseType.MSSQL, typeof(double), "((0))", "1.25", false)]
        [DataRow(DatabaseType.MSSQL, typeof(decimal), "((1.5))", "1.25", false)]
        [DataRow(DatabaseType.MSSQL, typeof(string), "('Placeholder')", "\"provided\"", false)]
        [DataRow(DatabaseType.MSSQL, typeof(string), "(suser_sname())", "\"provided\"", true)]
        [DataRow(DatabaseType.MSSQL, typeof(bool), "((1))", "false", false)]
        [DataRow(DatabaseType.MSSQL, typeof(DateTime), "(getdate())", "\"2026-01-01T00:00:00Z\"", false)]
        [DataRow(DatabaseType.MSSQL, typeof(DateTime), "(dateadd(day,(1),getdate()))", "\"2026-01-01T00:00:00Z\"", false)]
        [DataRow(DatabaseType.MSSQL, typeof(DateTimeOffset), "(sysdatetimeoffset())", "\"2026-01-01T00:00:00Z\"", false)]
        [DataRow(DatabaseType.MSSQL, typeof(Guid), "(newid())", "\"de305d54-75b4-431b-adb2-eb6b9e546014\"", false)]
        [DataRow(DatabaseType.MySQL, typeof(int), "42", "7", false)]
        [DataRow(DatabaseType.PostgreSQL, typeof(int), "nextval('counter_seq'::regclass)", "7", false)]
        [DataRow(DatabaseType.DWSQL, typeof(int), "((42))", "7", false)]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("GraphQL Schema Builder")]
        public async Task SqlDefaultExpressionsCreateValidInputSchema(
            DatabaseType databaseType,
            Type systemType,
            string defaultExpression,
            string suppliedLiteral,
            bool isNullable)
        {
            ObjectTypeDefinitionNode objectType = GenerateSqlObjectTypeWithDefault(
                systemType, defaultExpression, isNullable, databaseType);
            DocumentNode mutationRoot = MutationBuilder.Build(
                new DocumentNode(new[] { objectType }),
                new() { { "Foo", databaseType } },
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions);

            Dictionary<string, object?> capturedInput = null;
            IRequestExecutor executor = CreateSchemaBuilderForCreateInputs(mutationRoot)
                .AddResolver("Query", "inspect", context =>
                {
                    // Use DAB's extraction path; HC's dictionary coercion fills omitted nullable fields with null.
                    IDictionary<string, object?> parameters = ExecutionHelper.GetParametersFromSchemaAndQueryFields(
                        context.Selection.Field, context.Selection.RequireFieldNode(), context.Variables);
                    Assert.IsInstanceOfType<IEnumerable<ObjectFieldNode>>(parameters["item"]);
                    IEnumerable<ObjectFieldNode> fields = (IEnumerable<ObjectFieldNode>)parameters["item"];
                    InputObjectType inputType = ExecutionHelper.InputObjectTypeFromIInputField(context.Selection.Field.Arguments["item"]);
                    capturedInput = ExtractInputFields(fields, inputType, context.Variables);
                    return true;
                })
                .Create()
                .MakeExecutable();

            foreach (bool useVariables in new[] { false, true })
            {
                capturedInput = null;
                OperationResult omitted = await ExecuteCreateInputAsync(
                    executor, "item", "{ id: 1 }", """{ "id": 1 }""", useVariables);
                Assert.AreEqual(0, omitted.Errors.Count, string.Join(" | ", omitted.Errors.Select(error => error.ToString())));
                Assert.IsNotNull(capturedInput);
                Assert.IsFalse(capturedInput.ContainsKey("defaulted"),
                    "An omitted SQL column must remain absent so the database, not GraphQL, evaluates its default.");

                capturedInput = null;
                OperationResult explicitNull = await ExecuteCreateInputAsync(
                    executor, "item", "{ id: 1, defaulted: null }", """{ "id": 1, "defaulted": null }""", useVariables);
                Assert.AreEqual(0, explicitNull.Errors.Count, string.Join(" | ", explicitNull.Errors.Select(error => error.ToString())));
                Assert.IsNotNull(capturedInput);
                Assert.IsTrue(capturedInput.ContainsKey("defaulted"), "Explicit null must remain distinct from omission.");
                Assert.IsNull(capturedInput["defaulted"], "A SQL default must not replace an explicitly supplied null.");

                capturedInput = null;
                OperationResult supplied = await ExecuteCreateInputAsync(
                    executor, "item", $"{{ id: 1, defaulted: {suppliedLiteral} }}",
                    $$"""{ "id": 1, "defaulted": {{suppliedLiteral}} }""", useVariables);
                Assert.AreEqual(0, supplied.Errors.Count, string.Join(" | ", supplied.Errors.Select(error => error.ToString())));
                Assert.IsNotNull(capturedInput);
                Assert.IsTrue(capturedInput.ContainsKey("defaulted"));
                Assert.AreEqual(suppliedLiteral, JsonSerializer.Serialize(capturedInput["defaulted"]),
                    "An explicitly supplied value must survive input coercion unchanged.");

                capturedInput = null;
                OperationResult missingRequired = await ExecuteCreateInputAsync(executor, "item", "{}", "{}", useVariables);
                Assert.IsTrue(missingRequired.Errors.Count > 0, "A non-null column without a default must still be required.");
                Assert.IsNull(capturedInput, "Invalid input must be rejected before invoking a resolver.");
            }

            InputObjectTypeDefinitionNode input = mutationRoot.Definitions.OfType<InputObjectTypeDefinitionNode>()
                .Single(node => node.Name.Value == "CreateFooInput");
            Assert.IsNull(input.Fields.Single(field => field.Name.Value == "defaulted").DefaultValue);
            Assert.IsFalse(input.Fields.Single(field => field.Name.Value == "defaulted").Type.IsNonNullType());
            Assert.IsTrue(input.Fields.Single(field => field.Name.Value == "id").Type.IsNonNullType());
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        [TestCategory("Mutation Builder - Create")]
        [TestCategory("GraphQL Schema Builder")]
        public async Task SqlDefaultsRemainOptionalForMultipleAndLinkingCreate(bool createMultiple, bool useVariables)
        {
            DocumentNode relationshipTypes = Utf8GraphQLParser.Parse("""
                type Foo @model(name: "Foo") {
                    bars: [Bar!]! @relationship(target: "Bar", cardinality: "many")
                }
                type Bar @model(name: "Bar") {
                    id: Int! @primaryKey
                }
                """);
            ObjectTypeDefinitionNode source = GenerateSqlObjectTypeWithDefault(typeof(int), "((42))", false, DatabaseType.MSSQL);
            source = source.WithFields(source.Fields.Concat(relationshipTypes.Definitions.OfType<ObjectTypeDefinitionNode>().First().Fields).ToArray());
            ObjectTypeDefinitionNode target = relationshipTypes.Definitions.OfType<ObjectTypeDefinitionNode>().Last();
            string linkingTypeName = GraphQLNaming.GenerateLinkingNodeName("Foo", "Bar");
            ObjectTypeDefinitionNode linking = GenerateSqlObjectTypeWithDefault(
                typeof(double), "((0.5))", false, DatabaseType.MSSQL, linkingTypeName, "royalty_percentage")
                .WithDirectives(Array.Empty<DirectiveNode>());

            Entity sourceEntity = GenerateEmptyEntity() with
            {
                Relationships = new()
                {
                    { "bars", new EntityRelationship(Cardinality.Many, "Bar", new[] { "id" }, new[] { "id" },
                        "dbo.foo_bar", new[] { "foo_id" }, new[] { "bar_id" }) }
                }
            };
            DocumentNode mutationRoot = MutationBuilder.Build(
                new DocumentNode(new[] { source, target, linking }),
                new() { { "Foo", DatabaseType.MSSQL }, { "Bar", DatabaseType.MSSQL } },
                new(new Dictionary<string, Entity>
                {
                    { "Foo", sourceEntity },
                    { "Bar", GraphQLTestHelpers.GenerateEntityWithSingularPlural("Bar", "Bars") }
                }),
                entityPermissionsMap: _entityPermissions,
                IsMultipleCreateOperationEnabled: true);

            string mutationName = createMultiple ? "createFoos" : "createFoo";
            string argumentName = createMultiple ? MutationBuilder.ARRAY_INPUT_ARGUMENT_NAME : MutationBuilder.ITEM_INPUT_ARGUMENT_NAME;
            Dictionary<string, object?> capturedInput = null;
            Dictionary<string, object?> capturedLinkingInput = null;
            IRequestExecutor executor = CreateSchemaBuilderForCreateInputs(mutationRoot, mutationName)
                .AddResolver("Query", "inspect", context =>
                {
                    IDictionary<string, object?> parameters = ExecutionHelper.GetParametersFromSchemaAndQueryFields(
                        context.Selection.Field, context.Selection.RequireFieldNode(), context.Variables);
                    IEnumerable<ObjectFieldNode> fields;
                    if (createMultiple)
                    {
                        Assert.IsInstanceOfType<IEnumerable<IValueNode>>(parameters[argumentName]);
                        IValueNode inputItem = ((IEnumerable<IValueNode>)parameters[argumentName]).Single();
                        Assert.IsInstanceOfType<ObjectValueNode>(inputItem);
                        fields = ((ObjectValueNode)inputItem).Fields;
                    }
                    else
                    {
                        Assert.IsInstanceOfType<IEnumerable<ObjectFieldNode>>(parameters[argumentName]);
                        fields = (IEnumerable<ObjectFieldNode>)parameters[argumentName];
                    }

                    InputObjectType inputType = ExecutionHelper.InputObjectTypeFromIInputField(context.Selection.Field.Arguments[argumentName]);
                    capturedInput = ExtractInputFields(fields, inputType, context.Variables);

                    Assert.IsInstanceOfType<IEnumerable<IValueNode>>(capturedInput["bars"]);
                    IValueNode linkingItem = ((IEnumerable<IValueNode>)capturedInput["bars"]).Single();
                    Assert.IsInstanceOfType<ObjectValueNode>(linkingItem);
                    InputObjectType linkingInputType = ExecutionHelper.InputObjectTypeFromIInputField(inputType.Fields["bars"]);
                    capturedLinkingInput = ExtractInputFields(((ObjectValueNode)linkingItem).Fields, linkingInputType, context.Variables);
                    return true;
                })
                .Create()
                .MakeExecutable();

            string item = "{ id: 1, bars: [{ id: 2 }] }";
            string variableItem = """{ "id": 1, "bars": [{ "id": 2 }] }""";
            OperationResult omitted = await ExecuteCreateInputAsync(
                executor, argumentName, createMultiple ? $"[{item}]" : item,
                createMultiple ? $"[{variableItem}]" : variableItem, useVariables);
            Assert.AreEqual(0, omitted.Errors.Count, string.Join(" | ", omitted.Errors.Select(error => error.ToString())));
            Assert.IsNotNull(capturedInput);
            Assert.IsNotNull(capturedLinkingInput);
            Assert.IsFalse(capturedInput.ContainsKey("defaulted"), "An omitted SQL column must remain absent.");
            Assert.IsFalse(capturedLinkingInput.ContainsKey("royalty_percentage"), "An omitted linking column must remain absent.");

            capturedInput = null;
            capturedLinkingInput = null;
            item = "{ id: 1, defaulted: null, bars: [{ id: 2, royalty_percentage: null }] }";
            variableItem = """{ "id": 1, "defaulted": null, "bars": [{ "id": 2, "royalty_percentage": null }] }""";
            OperationResult explicitNull = await ExecuteCreateInputAsync(
                executor, argumentName, createMultiple ? $"[{item}]" : item,
                createMultiple ? $"[{variableItem}]" : variableItem, useVariables);
            Assert.AreEqual(0, explicitNull.Errors.Count, string.Join(" | ", explicitNull.Errors.Select(error => error.ToString())));
            Assert.IsNotNull(capturedInput);
            Assert.IsNotNull(capturedLinkingInput);
            Assert.IsTrue(capturedInput.ContainsKey("defaulted"), "Explicit null must remain distinct from omission.");
            Assert.IsNull(capturedInput["defaulted"]);
            Assert.IsTrue(capturedLinkingInput.ContainsKey("royalty_percentage"), "Explicit null must remain present on a linking input.");
            Assert.IsNull(capturedLinkingInput["royalty_percentage"]);

            capturedInput = null;
            capturedLinkingInput = null;
            item = "{ id: 1, defaulted: 7, bars: [{ id: 2, royalty_percentage: 0.75 }] }";
            variableItem = """{ "id": 1, "defaulted": 7, "bars": [{ "id": 2, "royalty_percentage": 0.75 }] }""";
            OperationResult supplied = await ExecuteCreateInputAsync(
                executor, argumentName, createMultiple ? $"[{item}]" : item,
                createMultiple ? $"[{variableItem}]" : variableItem, useVariables);
            Assert.AreEqual(0, supplied.Errors.Count, string.Join(" | ", supplied.Errors.Select(error => error.ToString())));
            Assert.IsNotNull(capturedInput);
            Assert.IsNotNull(capturedLinkingInput);
            Assert.AreEqual(7, capturedInput["defaulted"], "An explicit value must not be replaced by a SQL default.");
            Assert.AreEqual(0.75, capturedLinkingInput["royalty_percentage"], "An explicit linking value must remain unchanged.");

            capturedInput = null;
            capturedLinkingInput = null;
            item = "{ id: 1, bars: [{}] }";
            variableItem = """{ "id": 1, "bars": [{}] }""";
            OperationResult missingRequired = await ExecuteCreateInputAsync(
                executor, argumentName, createMultiple ? $"[{item}]" : item,
                createMultiple ? $"[{variableItem}]" : variableItem, useVariables);
            Assert.IsTrue(missingRequired.Errors.Count > 0, "Non-defaulted fields on the linking input must remain required.");
            Assert.IsNull(capturedInput, "Invalid input must be rejected before invoking a resolver.");
            Assert.IsNull(capturedLinkingInput);

            InputObjectTypeDefinitionNode linkingInput = mutationRoot.Definitions.OfType<InputObjectTypeDefinitionNode>()
                .Single(node => node.Name.Value == CreateMutationBuilder.GenerateInputTypeName(linkingTypeName).Value);
            InputValueDefinitionNode defaultedField = linkingInput.Fields.Single(field => field.Name.Value == "royalty_percentage");
            Assert.IsNull(defaultedField.DefaultValue);
            Assert.IsFalse(defaultedField.Type.IsNonNullType());
            Assert.AreEqual("Float", defaultedField.Type.NamedType().Name.Value);
        }

        private static async Task<OperationResult> ExecuteCreateInputAsync(
            IRequestExecutor executor,
            string argumentName,
            string literalInput,
            string variableInput,
            bool useVariables)
        {
            OperationRequestBuilder request = OperationRequestBuilder.New();
            if (useVariables)
            {
                IInputType inputType = executor.Schema.QueryType.Fields["inspect"].Arguments[argumentName].Type;
                request.SetDocument($"query (${argumentName}: {inputType}) {{ inspect({argumentName}: ${argumentName}) }}")
                    .SetVariableValues($"{{ \"{argumentName}\": {variableInput} }}");
            }
            else
            {
                request.SetDocument($"{{ inspect({argumentName}: {literalInput}) }}");
            }

            return (await executor.ExecuteAsync(request.Build())).ExpectOperationResult();
        }

        private static Dictionary<string, object?> ExtractInputFields(
            IEnumerable<ObjectFieldNode> fields,
            InputObjectType inputType,
            IVariableValueCollection variables)
        {
            return fields.ToDictionary(
                field => field.Name.Value,
                field => ExecutionHelper.ExtractValueFromIValueNode(field.Value, inputType.Fields[field.Name.Value], variables));
        }

        private static ObjectTypeDefinitionNode GenerateSqlObjectTypeWithDefault(
            Type systemType,
            string defaultExpression,
            bool isNullable,
            DatabaseType databaseType,
            string entityName = "Foo",
            string defaultFieldName = "defaulted")
        {
            SourceDefinition table = new();
            table.Columns.Add("id", new ColumnDefinition { SystemType = typeof(int), IsNullable = false });
            table.Columns.Add(defaultFieldName, new ColumnDefinition
            {
                SystemType = systemType,
                IsNullable = isNullable,
                DefaultValue = defaultExpression
            });
            table.PrimaryKey.Add("id");

            Entity entity = GraphQLTestHelpers.GenerateEntityWithSingularPlural(entityName, entityName.Pluralize());
            IEnumerable<string> roles = new[] { "anonymous" };
            return SchemaConverter.GenerateObjectTypeDefinitionForDatabaseObject(
                entityName,
                new DatabaseTable { TableDefinition = table },
                entity,
                new(new Dictionary<string, Entity> { { entityName, entity } }),
                rolesAllowedForEntity: roles,
                rolesAllowedForFields: table.Columns.Keys.ToDictionary(column => column, _ => roles),
                databaseType: databaseType);
        }

        private static ISchemaBuilder CreateSchemaBuilderForCreateInputs(DocumentNode mutationRoot, string mutationName = "createFoo")
        {
            FieldDefinitionNode mutation = GetMutationNode(mutationRoot).Fields.Single(field => field.Name.Value == mutationName);
            DocumentNode inputs = new(mutationRoot.Definitions.OfType<InputObjectTypeDefinitionNode>().ToArray());

            // Use the generated input types and argument shape while keeping database resolvers out of this schema.
            return SchemaBuilder.New()
                .AddDocumentFromString(inputs.ToString())
                .AddDocumentFromString($"type Query {{ inspect({string.Join(", ", mutation.Arguments.Select(argument => $"{argument.Name}: {argument.Type}"))}): Boolean }}")
                .AddDirectiveType<RelationshipDirectiveType>()
                .AddType<DecimalType>()
                .AddType<DateTimeType>()
                .AddType<UuidType>();
        }

        public static ObjectTypeDefinitionNode GetMutationNode(DocumentNode mutationRoot)
        {
            return (ObjectTypeDefinitionNode)mutationRoot.Definitions.First(d => d is ObjectTypeDefinitionNode node && node.Name.Value == "Mutation");
        }

        private (DocumentNode mutationRoot, FieldDefinitionNode field) GenerateTestMutationFieldNodes(string gql)
        {
            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { "Foo", DatabaseType.CosmosDB_NoSQL },
                { "Bar", DatabaseType.CosmosDB_NoSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { "Foo", GenerateEmptyEntity() }, { "Bar", GenerateEmptyEntity() } }),
                entityPermissionsMap: _entityPermissions
                );

            ObjectTypeDefinitionNode query = GetMutationNode(mutationRoot);
            FieldDefinitionNode field = query.Fields.First(f => f.Name.Value == $"updateFoo");
            return (mutationRoot, field);
        }

        /// <summary>
        /// We assume that the user will provide a singular name for the entity. Users have the option of providing singular and
        /// plural names for an entity in the config to have more control over the graphql schema generation.
        /// When singular and plural names are specified by the user, these names will be used for generating the
        /// queries and mutations in the schema.
        /// When singular and plural names are not provided, the queries and mutations will be generated with the entity's name.
        /// 
        /// This test validates a) Number of mutation fields generated b) Mutation field names c) Mutation field descriptions
        /// when multiple create operations are disabled.
        /// 
        /// </summary>
        /// <param name="gql">Type definition for the entity</param>
        /// <param name="entityName">Name of the entity</param>
        /// <param name="singularName">Singular name provided by the user</param>
        /// <param name="pluralName">Plural name provided by the user</param>
        /// <param name="expectedName"> Expected name of the entity in the mutation. Used to construct the exact expected mutation names.</param>
        [DataTestMethod]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, null, null, new string[] { "People" },
            DisplayName = "Mutation name and description validation for singular entity name with singular plural not defined - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, new string[] { "Person" }, new string[] { "People" }, new string[] { "Person" },
            DisplayName = "Mutation name and description validation for plural entity name with singular plural defined - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, new string[] { "Person" }, new string[] { "" }, new string[] { "Person" },
            DisplayName = "Mutation name and description validation for plural entity name with singular defined - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL, new string[] { "Person" }, null, null, new string[] { "Person" },
            DisplayName = "Mutation name and description validation for singular entity name with singular plural not defined - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL, new string[] { "Person" }, new string[] { "Person" }, new string[] { "People" }, new string[] { "Person" },
            DisplayName = "Mutation name and description validation for singular entity name with singular plural defined - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL + GraphQLTestHelpers.BOOK_GQL, new string[] { "Person", "Book" }, new string[] { "Person", "Book" }, new string[] { "People", "Books" }, new string[] { "Person", "Book" },
            DisplayName = "Mutation name and description validation for multiple entities with singular, plural - Multiple Create Operation disabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL + GraphQLTestHelpers.BOOK_GQL, new string[] { "Person", "Book" }, null, null, new string[] { "Person", "Book" },
            DisplayName = "Mutation name and description validation for multiple entities with singular plural not defined - Multiple Create Operation disabled")]
        public void ValidateMutationsAreCreatedWithRightNameWithMultipleCreateOperationDisabled(
            string gql,
            string[] entityNames,
            string[] singularNames,
            string[] pluralNames,
            string[] expectedNames
            )
        {
            Dictionary<string, Entity> entityNameToEntity = new();
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new();
            Dictionary<string, EntityMetadata> entityPermissionsMap = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                entityNames,
                new EntityActionOperation[] { EntityActionOperation.Create, EntityActionOperation.Update, EntityActionOperation.Delete },
                new string[] { "anonymous", "authenticated" });
            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            int totalExpectedMutations = 0;
            for (int i = 0; i < entityNames.Length; i++)
            {
                Entity entity = (singularNames is not null)
                                    ? GraphQLTestHelpers.GenerateEntityWithSingularPlural(singularNames[i], pluralNames[i])
                                    : GraphQLTestHelpers.GenerateEntityWithSingularPlural(entityNames[i], entityNames[i].Pluralize());
                entityNameToEntity.TryAdd(entityNames[i], entity);
                entityNameToDatabaseType.TryAdd(entityNames[i], i % 2 == 0 ? DatabaseType.CosmosDB_NoSQL : DatabaseType.MSSQL);

                // The permissions are setup for create, update, delete and patch(only for cosmos) operations.
                // So create, update, delete and patch(only for cosmos) mutations should get generated.
                // A Check to validate that the count of mutations generated is -
                // 1. 1 Create mutation (MSSQL and CosmosDB)
                // 2. 1 Update mutation (MSSQL and CosmosDB)
                // 3. 1 Delete mutation (MSSQL and CosmosDB)
                // 4. 1 Patch mutation (CosmosDB only)
                totalExpectedMutations += (i % 2 == 0 ? 4 : 3);
            }

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(entityNameToEntity),
                entityPermissionsMap: entityPermissionsMap,
                IsMultipleCreateOperationEnabled: false
                );

            ObjectTypeDefinitionNode mutation = GetMutationNode(mutationRoot);
            Assert.IsNotNull(mutation);

            Assert.AreEqual(totalExpectedMutations, mutation.Fields.Count);

            for (int i = 0; i < entityNames.Length; i++)
            {
                // Name and Description validations for Create mutation
                string expectedCreateMutationName = $"create{expectedNames[i]}";
                string expectedCreateMutationDescription = $"Creates a new {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedCreateMutationName));
                FieldDefinitionNode createMutation = mutation.Fields.First(f => f.Name.Value == expectedCreateMutationName);
                Assert.AreEqual(expectedCreateMutationDescription, createMutation.Description.Value);

                // Name and Description validations for Update mutation
                string expectedUpdateMutationName = $"update{expectedNames[i]}";
                string expectedUpdateMutationDescription = $"Updates a {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedUpdateMutationName));
                FieldDefinitionNode updateMutation = mutation.Fields.First(f => f.Name.Value == expectedUpdateMutationName);
                Assert.AreEqual(expectedUpdateMutationDescription, updateMutation.Description.Value);

                // Name and Description validations for Delete mutation
                string expectedDeleteMutationName = $"delete{expectedNames[i]}";
                string expectedDeleteMutationDescription = $"Delete a {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedDeleteMutationName));
                FieldDefinitionNode deleteMutation = mutation.Fields.First(f => f.Name.Value == expectedDeleteMutationName);
                Assert.AreEqual(expectedDeleteMutationDescription, deleteMutation.Description.Value);

                if (entityNameToDatabaseType[entityNames[i]] == DatabaseType.CosmosDB_NoSQL)
                {
                    // Name and Description validations for Patch mutation
                    string expectedPatchMutationName = $"patch{expectedNames[i]}";
                    string expectedPatchMutationDescription = $"Updates a {expectedNames[i]}";
                    Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedPatchMutationName));
                    FieldDefinitionNode patchMutation = mutation.Fields.First(f => f.Name.Value == expectedPatchMutationName);
                    Assert.AreEqual(expectedPatchMutationDescription, patchMutation.Description.Value);
                }
            }
        }

        /// <summary>
        /// We assume that the user will provide a singular name for the entity. Users have the option of providing singular and
        /// plural names for an entity in the config to have more control over the graphql schema generation.
        /// When singular and plural names are specified by the user, these names will be used for generating the
        /// queries and mutations in the schema.
        /// When singular and plural names are not provided, the queries and mutations will be generated with the entity's name.
        /// 
        /// This test validates a) Number of mutation fields generated b) Mutation field names c) Mutation field descriptions
        /// when multiple create operations are enabled.
        /// 
        /// </summary>
        /// <param name="gql">Type definition for the entity</param>
        /// <param name="entityName">Name of the entity</param>
        /// <param name="singularName">Singular name provided by the user</param>
        /// <param name="pluralName">Plural name provided by the user</param>
        /// <param name="expectedName"> Expected name of the entity in the mutation. Used to construct the exact expected mutation names.</param>
        [DataTestMethod]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, null, null, new string[] { "People" }, new string[] { "Peoples" },
            DisplayName = "Mutation name and description validation for singular entity name with singular plural not defined - Multiple Create Operation enabled")]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, new string[] { "Person" }, new string[] { "People" }, new string[] { "Person" }, new string[] { "People" },
            DisplayName = "Mutation name and description validation for plural entity name with singular plural defined - Multiple Create Operation enabled")]
        [DataRow(GraphQLTestHelpers.PEOPLE_GQL, new string[] { "People" }, new string[] { "Person" }, new string[] { "" }, new string[] { "Person" }, new string[] { "People" },
            DisplayName = "Mutation name and description validation for plural entity name with singular defined - Multiple Create Operation enabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL, new string[] { "Person" }, new string[] { "Person" }, new string[] { "People" }, new string[] { "Person" }, new string[] { "People" },
            DisplayName = "Mutation name and description validation for singular entity name with singular plural defined - Multiple Create Operation enabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL + GraphQLTestHelpers.BOOK_GQL, new string[] { "Person", "Book" }, new string[] { "Person", "Book" }, new string[] { "People", "Books" }, new string[] { "Person", "Book" }, new string[] { "People", "Books" },
            DisplayName = "Mutation name and description validation for multiple entities with singular, plural - Multiple Create Operation enabled")]
        [DataRow(GraphQLTestHelpers.PERSON_GQL + GraphQLTestHelpers.BOOK_GQL, new string[] { "Person", "Book" }, null, null, new string[] { "Person", "Book" }, new string[] { "People", "Books" },
            DisplayName = "Mutation name and description validation for multiple entities with singular plural not defined - Multiple Create Operation enabled")]
        public void ValidateMutationsAreCreatedWithRightNameWithMultipleCreateOperationsEnabled(
            string gql,
            string[] entityNames,
            string[] singularNames,
            string[] pluralNames,
            string[] expectedNames,
            string[] expectedCreateMultipleMutationNames)
        {
            Dictionary<string, Entity> entityNameToEntity = new();
            Dictionary<string, DatabaseType> entityNameToDatabaseType = new();
            Dictionary<string, EntityMetadata> entityPermissionsMap = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                entityNames,
                new EntityActionOperation[] { EntityActionOperation.Create, EntityActionOperation.Update, EntityActionOperation.Delete },
                new string[] { "anonymous", "authenticated" });
            DocumentNode root = Utf8GraphQLParser.Parse(gql);

            for (int i = 0; i < entityNames.Length; i++)
            {
                Entity entity = (singularNames is not null)
                                    ? GraphQLTestHelpers.GenerateEntityWithSingularPlural(singularNames[i], pluralNames[i])
                                    : GraphQLTestHelpers.GenerateEntityWithSingularPlural(entityNames[i], entityNames[i].Pluralize());
                entityNameToEntity.TryAdd(entityNames[i], entity);
                entityNameToDatabaseType.TryAdd(entityNames[i], DatabaseType.MSSQL);

            }

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(entityNameToEntity),
                entityPermissionsMap: entityPermissionsMap,
                IsMultipleCreateOperationEnabled: true);

            ObjectTypeDefinitionNode mutation = GetMutationNode(mutationRoot);
            Assert.IsNotNull(mutation);

            // The permissions are setup for create, update and delete operations.
            // So create, update and delete mutations should get generated.
            // A Check to validate that the count of mutations generated is 4 -
            // 1. 2 Create mutations (point/many) when db supports nested created, else 1.
            // 2. 1 Update mutation
            // 3. 1 Delete mutation
            int totalExpectedMutations = 4 * entityNames.Length;
            Assert.AreEqual(totalExpectedMutations, mutation.Fields.Count);

            for (int i = 0; i < entityNames.Length; i++)
            {
                // Name and Description validations for Create mutation
                string expectedCreateMutationName = $"create{expectedNames[i]}";
                string expectedCreateMutationDescription = $"Creates a new {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedCreateMutationName));
                FieldDefinitionNode createMutation = mutation.Fields.First(f => f.Name.Value == expectedCreateMutationName);
                Assert.AreEqual(expectedCreateMutationDescription, createMutation.Description.Value);

                // Name and Description validations for CreateMultiple mutation
                string expectedCreateMultipleMutationName = $"create{expectedCreateMultipleMutationNames[i]}";
                string expectedCreateMultipleMutationDescription = $"Creates multiple new {expectedCreateMultipleMutationNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedCreateMultipleMutationName));
                FieldDefinitionNode createMultipleMutation = mutation.Fields.First(f => f.Name.Value == expectedCreateMultipleMutationName);
                Assert.AreEqual(expectedCreateMultipleMutationDescription, createMultipleMutation.Description.Value);

                // Name and Description validations for Update mutation
                string expectedUpdateMutationName = $"update{expectedNames[i]}";
                string expectedUpdateMutationDescription = $"Updates a {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedUpdateMutationName));
                FieldDefinitionNode updateMutation = mutation.Fields.First(f => f.Name.Value == expectedUpdateMutationName);
                Assert.AreEqual(expectedUpdateMutationDescription, updateMutation.Description.Value);

                // Name and Description validations for Delete mutation
                string expectedDeleteMutationName = $"delete{expectedNames[i]}";
                string expectedDeleteMutationDescription = $"Delete a {expectedNames[i]}";
                Assert.AreEqual(1, mutation.Fields.Count(f => f.Name.Value == expectedDeleteMutationName));
                FieldDefinitionNode deleteMutation = mutation.Fields.First(f => f.Name.Value == expectedDeleteMutationName);
                Assert.AreEqual(expectedDeleteMutationDescription, deleteMutation.Description.Value);
            }
        }

        /// <summary>
        /// Tests the GraphQL schema builder method MutationBuilder.Build()'s behavior when processing stored procedure entity configuration
        /// which may explicitly define the field type(query/mutation) of the entity.
        /// Only attempt to get the mutation ObjectTypeDefinitionNode when a mutation root operation type exists.
        /// In this test, either a mutation is created or it is not, so only attempt to run GetMutationNode when a node is expected,
        /// otherwise an exception is raised.
        /// This is expected per GraphQL Specification (Oct 2021) https://spec.graphql.org/October2021/#sec-Root-Operation-Types
        /// "The mutation root operation type is optional; if it is not provided, the service does not support mutations."
        /// </summary>
        /// <param name="graphQLOperation">Query or Mutation</param>
        /// <param name="operations">Collection of operations denoted by their enum value, for CreateStubEntityPermissionsMap() </param>
        /// <param name="permissionOperations">Collection of operations denoted by their string value, for GenerateStoredProcedureEntity()</param>
        /// <param name="expectsMutationField">Whether MutationBuilder will generate a mutation field for the GraphQL schema.</param>
        [DataTestMethod]
        [DataRow(GraphQLOperation.Mutation, new[] { EntityActionOperation.Execute }, new[] { "execute" }, true, DisplayName = "Mutation field generated since all metadata is valid")]
        [DataRow(null, new[] { EntityActionOperation.Execute }, new[] { "execute" }, true, DisplayName = "Mutation field generated since default operation is mutation.")]
        [DataRow(GraphQLOperation.Mutation, new[] { EntityActionOperation.Read }, new[] { "read" }, false, DisplayName = "Mutation field not generated because invalid permissions were supplied")]
        [DataRow(GraphQLOperation.Query, new[] { EntityActionOperation.Execute }, new[] { "execute" }, false, DisplayName = "Mutation field not generated because the configured operation is query.")]
        public void StoredProcedureEntityAsMutationField(GraphQLOperation? graphQLOperation, EntityActionOperation[] operations, string[] permissionOperations, bool expectsMutationField)
        {
            string entityName = "MyStoredProcedure";
            string gql =
            @"
            type StoredProcedureType @model(name:""MyStoredProcedure"") {
                field1: string
            }
            ";

            DocumentNode root = Utf8GraphQLParser.Parse(gql);
            _entityPermissions = GraphQLTestHelpers.CreateStubEntityPermissionsMap(
                    new string[] { entityName },
                    operations,
                    new string[] { "anonymous", "authenticated" }
                );
            Entity entity = GraphQLTestHelpers.GenerateStoredProcedureEntity(graphQLTypeName: "StoredProcedureType", graphQLOperation, permissionOperations);

            DatabaseObject spDbObj = new DatabaseStoredProcedure(schemaName: "dbo", tableName: "dbObjectName")
            {
                SourceType = EntitySourceType.StoredProcedure,
                StoredProcedureDefinition = new()
                {
                    Parameters = new() {
                        { "field1", new() { SystemType = typeof(string) } }
                    }
                }
            };

            Dictionary<string, DatabaseType> entityNameToDatabaseType = new()
            {
                { entityName, DatabaseType.MSSQL }
            };

            DocumentNode mutationRoot = MutationBuilder.Build(
                root,
                entityNameToDatabaseType,
                new(new Dictionary<string, Entity> { { entityName, entity } }),
                entityPermissionsMap: _entityPermissions,
                dbObjects: new Dictionary<string, DatabaseObject> { { entityName, spDbObj } }
            );

            const string FIELDNOTFOUND_ERROR = "The expected mutation field schema was not detected.";
            try
            {
                // Gets the specific mutation field generated for GraphQL type 'StoredProcedureType' named 'executeMyStoredProcedure'
                // from the schema root field 'Mutation'
                ObjectTypeDefinitionNode mutation = GetMutationNode(mutationRoot);

                // With a minimized configuration for this entity, the only field expected is the one that may be generated from this test.
                Assert.IsTrue(mutation.Fields.Any(), message: FIELDNOTFOUND_ERROR);
                FieldDefinitionNode field = mutation.Fields.First(f => f.Name.Value == $"executeStoredProcedureType");
                Assert.IsNotNull(field, message: FIELDNOTFOUND_ERROR);
                string actualMutationType = field.Type.ToString();
                Assert.AreEqual(expected: "[StoredProcedureType!]!", actual: actualMutationType, message: $"Incorrect mutation field type: {actualMutationType}");
            }
            catch (Exception ex)
            {
                if (expectsMutationField)
                {
                    Assert.Fail(message: $"{FIELDNOTFOUND_ERROR} {ex.Message}");
                }
                else
                {
                    Assert.IsTrue(mutationRoot.Definitions.Count == 0, message: FIELDNOTFOUND_ERROR);
                }
            }
        }
    }
}
