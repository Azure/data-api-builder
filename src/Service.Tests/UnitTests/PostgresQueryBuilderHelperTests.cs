// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Data;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass, TestCategory(TestCategory.POSTGRESQL)]
    public class PostgresQueryBuilderHelperTests
    {
        [TestMethod]
        public void BuildExecute_UsesBoundFunctionArgument()
        {
            const string entityName = "FindBooks";
            const string argument = "O'Reilly";
            StoredProcedureDefinition definition = new();
            definition.Parameters.Add("title", new ParameterDefinition
            {
                SystemType = typeof(string),
                DbType = DbType.String
            });
            DatabaseStoredProcedure function = new("library", "find_books")
            {
                SourceType = EntitySourceType.Function,
                StoredProcedureDefinition = definition
            };
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(m => m.GetDatabaseType()).Returns(DatabaseType.PostgreSQL);
            metadata.SetupGet(m => m.EntityToDatabaseObject).Returns(new Dictionary<string, DatabaseObject>
            {
                [entityName] = function
            });
            metadata.Setup(m => m.GetStoredProcedureDefinition(entityName)).Returns(definition);
            metadata.Setup(m => m.GetSourceDefinition(entityName)).Returns(definition);
            SqlExecuteStructure structure = new(entityName, metadata.Object, null!, null!,
                new Dictionary<string, object?> { ["title"] = argument });
            PostgresQueryBuilder builder = new();

            string placeholder = (string)structure.ProcedureParameters["title"];
            Assert.AreEqual(argument, structure.Parameters[placeholder].Value);
            Assert.AreEqual($"SELECT * FROM \"library\".\"find_books\"(\"title\" := {placeholder})", builder.Build(structure));
        }

        [TestMethod]
        public void BuildStoredProcedureResultDetailsQuery_IsNotImplemented()
        {
            PostgresQueryBuilder builder = new();

            Assert.ThrowsException<NotImplementedException>(() =>
                builder.BuildStoredProcedureResultDetailsQuery("get_books"));
        }

        [TestMethod]
        public void IsInsert_MissingOperationMetadataThrows()
        {
            Dictionary<string, object?> result = new();

            Assert.ThrowsException<ArgumentException>(() => PostgresQueryBuilder.IsInsert(result));
        }

        [TestMethod]
        public void IsInsert_InvalidOperationMetadataThrowsAndRemovesMetadata()
        {
            Dictionary<string, object?> result = new()
            {
                ["___upsert_op___"] = "invalid"
            };

            Assert.ThrowsException<ArgumentException>(() => PostgresQueryBuilder.IsInsert(result));
            Assert.IsFalse(result.ContainsKey("___upsert_op___"));
        }
    }
}
