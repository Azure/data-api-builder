// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Service.Exceptions;
using HotChocolate.Language;
using Microsoft.AspNetCore.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class BaseSqlQueryStructureHelperTests
    {
        [DataTestMethod]
        [TestCategory("Unit")]
        [DataRow(false, false, DatabaseType.MSSQL)]
        [DataRow(true, false, DatabaseType.MSSQL)]
        [DataRow(false, false, DatabaseType.PostgreSQL)]
        [DataRow(true, false, DatabaseType.PostgreSQL)]
        [DataRow(false, false, DatabaseType.MySQL)]
        [DataRow(true, false, DatabaseType.MySQL)]
        [DataRow(false, false, DatabaseType.DWSQL)]
        [DataRow(true, false, DatabaseType.DWSQL)]
        [DataRow(false, true, DatabaseType.MSSQL)]
        [DataRow(true, true, DatabaseType.MSSQL)]
        public void RestUpdate_OmittedFields_OnlyNullifiesUpdateAuthorizedColumns(
            bool upsert,
            bool incrementalUpdate,
            DatabaseType databaseType)
        {
            (TestSqlQueryStructure source, Mock<ISqlMetadataProvider> metadata) = CreateStructure(EntitySourceType.Table, false);
            SourceDefinition definition = source.GetUnderlyingSourceDefinition();
            definition.PrimaryKey.Add("id");
            foreach (string column in new[] { "title", "notes", "protected", "unexposed", "computed" })
            {
                definition.Columns[column] = new ColumnDefinition(typeof(string))
                {
                    IsNullable = true,
                    IsReadOnly = column == "computed"
                };
            }

            metadata.Setup(x => x.GetDatabaseType()).Returns(databaseType);
            metadata.Setup(x => x.TryGetBackingColumn("Book", It.IsAny<string>(), out It.Ref<string?>.IsAny))
                .Returns((string _, string field, out string? name) =>
                {
                    name = field;
                    return true;
                });
            metadata.Setup(x => x.TryGetExposedColumnName("Book", It.IsAny<string>(), out It.Ref<string?>.IsAny))
                .Returns((string _, string field, out string? name) =>
                {
                    name = field == "notes" ? "publicNotes" : field;
                    return field != "unexposed";
                });

            Mock<IAuthorizationResolver> authorization = new();
            authorization.Setup(x => x.ResolveDBPolicy(
                "Book", "writer", It.IsAny<EntityActionOperation>(), It.IsAny<HttpContext>()))
                .Returns(ResolvedDatabasePolicy.Empty);
            authorization.Setup(x => x.AreColumnsAllowedForOperation(
                "Book", "writer", EntityActionOperation.Update, It.IsAny<IEnumerable<string>>()))
                .Returns((string _, string _, EntityActionOperation _, IEnumerable<string> fields) =>
                    fields.All(field => field is "title" or "publicNotes"));

            DefaultHttpContext httpContext = new();
            httpContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = "writer";
            Dictionary<string, object?> mutationParams = new() { ["id"] = 1, ["title"] = "Updated title" };
            BaseSqlQueryStructure structure;
            List<Predicate> operations;
            if (upsert)
            {
                SqlUpsertQueryStructure upsertStructure = new(
                    "Book", metadata.Object, authorization.Object, null!, mutationParams, incrementalUpdate, httpContext);
                structure = upsertStructure;
                operations = upsertStructure.UpdateOperations;
                CollectionAssert.AreEquivalent(new[] { "id", "title" }, upsertStructure.InsertColumns);
            }
            else
            {
                SqlUpdateStructure updateStructure = new(
                    "Book", metadata.Object, authorization.Object, null!, mutationParams, httpContext, incrementalUpdate);
                structure = updateStructure;
                operations = updateStructure.UpdateOperations;
            }

            string[] expectedColumns = incrementalUpdate ? new[] { "title" } : new[] { "title", "notes" };
            CollectionAssert.AreEquivalent(expectedColumns, operations.Select(operation => operation.Left!.AsColumn()!.ColumnName).ToArray());
            Assert.AreEqual(incrementalUpdate ? 2 : 3, structure.Parameters.Count);
            if (!incrementalUpdate)
            {
                Predicate notesAssignment = operations.Single(operation => operation.Left!.AsColumn()!.ColumnName == "notes");
                Assert.IsNull(structure.Parameters[notesAssignment.Right.AsString()!].Value);
                authorization.Verify(x => x.AreColumnsAllowedForOperation(
                    "Book", "writer", EntityActionOperation.Update,
                    It.Is<IEnumerable<string>>(fields => fields.SequenceEqual(new[] { "publicNotes" }))), Times.Once);
            }
        }

        [DataTestMethod]
        [TestCategory("Unit")]
        [DataRow(null)]
        [DataRow("")]
        [DataRow(" ")]
        public void AddNullifiedUnspecifiedFields_MissingRole_RejectsBeforeCreatingParameters(string? role)
        {
            (TestSqlQueryStructure structure, _) = CreateStructure(EntitySourceType.Table, false);
            DefaultHttpContext httpContext = new();
            if (role is not null)
            {
                httpContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = role;
            }

            Assert.ThrowsException<DataApiBuilderException>(() => structure.AddNullifiedUnspecifiedFields(
                new List<string> { "id" }, new List<Predicate>(), structure.GetUnderlyingSourceDefinition(), httpContext));
            Assert.AreEqual(0, structure.Parameters.Count);
        }

        [DataTestMethod]
        [DataRow("text", typeof(string), "text")]
        [DataRow("255", typeof(byte), (byte)255)]
        [DataRow("-12", typeof(short), (short)-12)]
        [DataRow("123", typeof(int), 123)]
        [DataRow("123456789", typeof(long), 123456789L)]
        [DataRow("true", typeof(bool), true)]
        [DataRow("7d4ee078-a85c-4a95-82b6-4bf6c3f3cfe8", typeof(Guid), "7d4ee078-a85c-4a95-82b6-4bf6c3f3cfe8")]
        public void ParseParamAsSystemType_ParsesSupportedScalarTypes(string value, Type targetType, object expected)
        {
            object result = InvokeParse(value, targetType);

            if (targetType == typeof(Guid))
            {
                Assert.AreEqual(Guid.Parse((string)expected), result);
            }
            else
            {
                Assert.AreEqual(expected, result);
            }
        }

        [TestMethod]
        public void ParseParamAsSystemType_ParsesBinaryDateAndFloatingPointTypes()
        {
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, (byte[])InvokeParse("AQID", typeof(byte[])));
            Assert.AreEqual(1.25f, InvokeParse("1.25", typeof(float)));
            Assert.AreEqual(2.5d, InvokeParse("2.5", typeof(double)));
            Assert.AreEqual(3.75m, InvokeParse("3.75", typeof(decimal)));
            Assert.AreEqual(new TimeOnly(12, 34, 56), InvokeParse("12:34:56", typeof(TimeOnly)));
        }

        [DataTestMethod]
        [DataRow("pl-PL")]
        [DataRow("de-DE")]
        [DataRow("en-US")]
        public void ParseParamAsSystemType_ParsesDotDecimalRegardlessOfHostCulture(string cultureName)
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                Assert.AreEqual(1.25f, InvokeParse("1.25", typeof(float)));
                Assert.AreEqual(-1234.5d, InvokeParse("-1234.5", typeof(double)));
                Assert.AreEqual(1234.5m, InvokeParse("1234.5", typeof(decimal)));
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [DataTestMethod]
        [DataRow(typeof(float))]
        [DataRow(typeof(double))]
        [DataRow(typeof(decimal))]
        public void ParseParamAsSystemType_RejectsCommaInsteadOfTreatingItAsGrouping(Type targetType)
        {
            TargetInvocationException exception = Assert.ThrowsException<TargetInvocationException>(
                () => InvokeParse("12,34", targetType));
            Assert.IsInstanceOfType<FormatException>(exception.InnerException);
        }

        [DataTestMethod]
        [DataRow("pl-PL")]
        [DataRow("de-DE")]
        public void StringifiedNumericParametersRoundTripRegardlessOfHostCulture(string cultureName)
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                var (structure, _) = CreateStructure(EntitySourceType.StoredProcedure, isDevelopment: true);
                foreach (object number in new object[] { 1.25f, -1234.5d, 1234.5m })
                {
                    string formatted = TestSqlQueryStructure.Stringify(number);
                    Assert.AreEqual(number, InvokeParse(formatted, number.GetType()));
                    Assert.AreEqual(number, structure.ParseTypedWithContext(number, "amount", number.GetType()));
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [DataTestMethod]
        [DataRow("pl-PL")]
        [DataRow("de-DE")]
        [DataRow("en-US")]
        [DataRow("ar-SA")]
        public void SqlExecuteStructure_OmittedLegacyNumericDefaultsAreCultureIndependent(string cultureName)
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                const string json = """
                    {
                      "object": "dbo.books",
                      "type": "stored-procedure",
                      "parameters": {
                        "single": 1.25,
                        "double": -1234.5,
                        "decimal": 1234.5,
                        "int16": -42,
                        "int32": -42,
                        "int64": -42
                      }
                    }
                    """;
                EntitySource source = JsonSerializer.Deserialize<EntitySource>(json, RuntimeConfigLoader.GetSerializationOptions())!;
                var (_, metadata) = CreateStructure(EntitySourceType.StoredProcedure, isDevelopment: true);
                StoredProcedureDefinition definition = (StoredProcedureDefinition)metadata.Object.GetSourceDefinition("Book");
                Dictionary<string, object> expected = new()
                {
                    ["single"] = 1.25f,
                    ["double"] = -1234.5d,
                    ["decimal"] = 1234.5m,
                    ["int16"] = (short)-42,
                    ["int32"] = -42,
                    ["int64"] = -42L
                };

                foreach (ParameterMetadata parameter in source.Parameters!)
                {
                    definition.Parameters[parameter.Name] = new ParameterDefinition
                    {
                        Name = parameter.Name,
                        SystemType = expected[parameter.Name].GetType(),
                        HasConfigDefault = parameter.Default is not null,
                        ConfigDefaultValue = parameter.Default
                    };
                }

                metadata.Setup(x => x.GetStoredProcedureDefinition("Book")).Returns(definition);
                SqlExecuteStructure structure = new(
                    "Book", metadata.Object, new Mock<IAuthorizationResolver>().Object, null!, new Dictionary<string, object?>());

                Assert.AreEqual(expected.Count, structure.ProcedureParameters.Count);
                foreach ((string name, object value) in expected)
                {
                    string parameterName = (string)structure.ProcedureParameters[name];
                    Assert.AreEqual(value, structure.Parameters[parameterName].Value);
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [DataTestMethod]
        [DataRow(typeof(short))]
        [DataRow(typeof(int))]
        [DataRow(typeof(long))]
        public void SqlExecuteStructure_IntegerDefaultsAcceptInvariantTextWithoutChangingRequestParsing(Type targetType)
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
                string localizedNegative = (-42).ToString(CultureInfo.CurrentCulture);
                Assert.AreNotEqual("-42", localizedNegative);
                var (_, metadata) = CreateStructure(EntitySourceType.StoredProcedure, isDevelopment: true);
                StoredProcedureDefinition definition = (StoredProcedureDefinition)metadata.Object.GetSourceDefinition("Book");
                ParameterDefinition parameter = new()
                {
                    Name = "amount",
                    SystemType = targetType,
                    HasConfigDefault = true,
                    ConfigDefaultValue = "-42"
                };
                definition.Parameters["amount"] = parameter;
                metadata.Setup(x => x.GetStoredProcedureDefinition("Book")).Returns(definition);
                object expected = Convert.ChangeType(-42, targetType, CultureInfo.InvariantCulture);

                object? Bind(IDictionary<string, object?> requestParams)
                {
                    SqlExecuteStructure structure = new(
                        "Book", metadata.Object, new Mock<IAuthorizationResolver>().Object, null!, requestParams);
                    return structure.Parameters[(string)structure.ProcedureParameters["amount"]].Value;
                }

                // Request-provided integers keep their existing current-culture semantics.
                Assert.AreEqual(expected, Bind(new Dictionary<string, object?> { ["amount"] = localizedNegative }));
                Assert.ThrowsException<DataApiBuilderException>(
                    () => Bind(new Dictionary<string, object?> { ["amount"] = "-42" }));

                // Accept invariant config defaults while retaining localized configured strings.
                Assert.AreEqual(expected, Bind(new Dictionary<string, object?>()));

                // MCP contexts may populate configured defaults before SQL binding.
                StoredProcedureRequestContext context = new(
                    "Book", metadata.Object.EntityToDatabaseObject["Book"], null, EntityActionOperation.Execute);
                context.ApplyConfigDefault("amount", parameter.ConfigDefaultValue);
                context.PopulateResolvedParameters();
                Assert.AreEqual("-42", context.ResolvedParameters["amount"]);
                Assert.AreEqual(expected, Bind(context.RequestSuppliedParameters));

                parameter.ConfigDefaultValue = localizedNegative;
                Assert.AreEqual(expected, Bind(new Dictionary<string, object?>()));
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [TestMethod]
        public void ParseParamAsSystemType_ParsesDatesAndArrays()
        {
            DateTime dateTime = (DateTime)InvokeParse("2025-01-02T12:00:00+03:00", typeof(DateTime));
            Assert.AreEqual(DateTimeKind.Utc, dateTime.Kind);
            Assert.AreEqual(9, dateTime.Hour);

            DateTimeOffset offset = (DateTimeOffset)InvokeParse("2025-01-02T12:00:00+03:00", typeof(DateTimeOffset));
            Assert.AreEqual(TimeSpan.FromHours(3), offset.Offset);

            Assert.AreEqual(new TimeSpan(12, 34, 56), InvokeParse("12:34:56", typeof(TimeSpan)));

            object[] values = (object[])InvokeParse("[1.5,2.25]", typeof(float[]));
            CollectionAssert.AreEqual(new object[] { 1.5f, 2.25f }, values);
        }

        [TestMethod]
        public void ParseParamAsSystemType_UnsupportedOrMalformedArray_Throws()
        {
            TargetInvocationException unsupported = Assert.ThrowsException<TargetInvocationException>(
                () => InvokeParse("value", typeof(Uri)));
            Assert.IsInstanceOfType<NotSupportedException>(unsupported.InnerException);

            TargetInvocationException malformed = Assert.ThrowsException<TargetInvocationException>(
                () => InvokeParse("not-json", typeof(float[])));
            Assert.IsInstanceOfType<FormatException>(malformed.InnerException);
        }

        [TestMethod]
        public void GetSubArgumentNamesFromGQLMutArguments_ReturnsObjectFieldNames()
        {
            Dictionary<string, object?> parameters = new()
            {
                ["item"] = new List<ObjectFieldNode>
                {
                    new("id", new IntValueNode(1)),
                    new("title", new StringValueNode("book"))
                }
            };

            List<string> names = BaseSqlQueryStructure.GetSubArgumentNamesFromGQLMutArguments("item", parameters);

            CollectionAssert.AreEqual(new[] { "id", "title" }, names);
        }

        /// <summary>
        /// Verifies malformed and missing GraphQL mutation arguments produce their distinct contextual errors.
        /// </summary>
        [DataTestMethod]
        [DataRow(true, DisplayName = "Argument exists with an unexpected shape")]
        [DataRow(false, DisplayName = "Expected argument is missing")]
        public void GetSubArgumentNamesFromGQLMutArguments_InvalidArguments_Throw(bool includeWrongFormat)
        {
            Dictionary<string, object?> parameters = new();
            if (includeWrongFormat)
            {
                parameters["item"] = "unexpected";
            }

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                BaseSqlQueryStructure.GetSubArgumentNamesFromGQLMutArguments("item", parameters));
            StringAssert.Contains(exception.Message, includeWrongFormat ? "Unexpected" : "Expected");
        }

        [TestMethod]
        public void GetColumnSystemType_ReturnsKnownTypeAndRejectsUnknownColumn()
        {
            (TestSqlQueryStructure structure, _) = CreateStructure(EntitySourceType.Table, isDevelopment: false);

            Assert.AreEqual(typeof(int), structure.GetColumnSystemType("id"));
            Assert.ThrowsException<DataApiBuilderException>(() => structure.GetColumnSystemType("missing"));
        }

        [TestMethod]
        public void AddJoinPredicatesForRelationship_MissingSelfRelationshipThrows()
        {
            (TestSqlQueryStructure structure, Mock<ISqlMetadataProvider> metadata) = CreateStructure(EntitySourceType.Table, false);
            metadata.SetupGet(x => x.RelationshipToFkDefinition).Returns(new Dictionary<EntityRelationshipKey, ForeignKeyDefinition>());

            Assert.ThrowsException<DataApiBuilderException>(() => structure.AddJoinPredicatesForRelationship(
                new EntityRelationshipKey("Book", "related"), "Book", "table1", structure));
        }

        [TestMethod]
        public void AddJoinPredicatesForRelatedEntity_MissingRelationshipThrows()
        {
            (TestSqlQueryStructure structure, Mock<ISqlMetadataProvider> metadata) = CreateStructure(EntitySourceType.Table, false);
            DatabaseTable relatedTable = new("dbo", "authors") { TableDefinition = new SourceDefinition() };
            metadata.SetupGet(x => x.EntityToDatabaseObject).Returns(new Dictionary<string, DatabaseObject>
            {
                ["Book"] = structure.DatabaseObject,
                ["Author"] = relatedTable
            });
            metadata.Setup(x => x.GetSourceDefinition("Author")).Returns(relatedTable.TableDefinition);

            Assert.ThrowsException<DataApiBuilderException>(() =>
                structure.AddJoinPredicatesForRelatedEntity("Author", "table1", structure));
        }

        [TestMethod]
        public void ProcessOdataClause_NullPolicyStoresNullAndMissingOperationReturnsNull()
        {
            (TestSqlQueryStructure structure, _) = CreateStructure(EntitySourceType.Table, false);

            structure.ProcessOdataClause(null, EntityActionOperation.Read);

            Assert.IsTrue(structure.DbPolicyPredicatesForOperations.ContainsKey(EntityActionOperation.Read));
            Assert.IsNull(structure.GetDbPolicyForOperation(EntityActionOperation.Read));
            Assert.IsNull(structure.GetDbPolicyForOperation(EntityActionOperation.Create));
        }

        /// <summary>
        /// Verifies conversion errors expose source-kind context in development and safe field names in production.
        /// </summary>
        [DataTestMethod]
        [DataRow(EntitySourceType.StoredProcedure, true, "stored procedure parameter", DisplayName = "Development stored-procedure error describes the parameter kind")]
        [DataRow(EntitySourceType.Table, true, "column", DisplayName = "Development table error describes the column kind")]
        [DataRow(EntitySourceType.Table, false, "publicId", DisplayName = "Production table error uses the exposed field name")]
        [DataRow(EntitySourceType.StoredProcedure, false, "id", DisplayName = "Production stored-procedure error uses the parameter name")]
        public void GetParamAsSystemType_InvalidValueUsesSafeContextualMessage(
            EntitySourceType sourceType,
            bool isDevelopment,
            string expectedMessagePart)
        {
            (TestSqlQueryStructure structure, Mock<ISqlMetadataProvider> metadata) = CreateStructure(sourceType, isDevelopment);
            metadata.Setup(x => x.TryGetExposedColumnName("Book", "id", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? name) =>
                {
                    name = "publicId";
                    return true;
                });

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                structure.ParseWithContext("not-an-int", "id", typeof(int)));

            StringAssert.Contains(exception.Message, expectedMessagePart);
        }

        private static object InvokeParse(string value, Type targetType)
        {
            MethodInfo method = typeof(BaseSqlQueryStructure).GetMethod(
                "ParseParamAsSystemType",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            return method.Invoke(null, new object[] { value, targetType })!;
        }

        private static (TestSqlQueryStructure Structure, Mock<ISqlMetadataProvider> Metadata) CreateStructure(
            EntitySourceType sourceType,
            bool isDevelopment)
        {
            SourceDefinition sourceDefinition = new();
            sourceDefinition.Columns["id"] = new ColumnDefinition(typeof(int));
            StoredProcedureDefinition storedProcedureDefinition = new();
            storedProcedureDefinition.Columns["id"] = sourceDefinition.Columns["id"];
            DatabaseObject databaseObject = sourceType is EntitySourceType.StoredProcedure
                ? new DatabaseStoredProcedure("dbo", "books") { StoredProcedureDefinition = storedProcedureDefinition }
                : new DatabaseTable("dbo", "books") { TableDefinition = sourceDefinition };
            databaseObject.SourceType = sourceType;

            Mock<ISqlMetadataProvider> metadata = new();
            metadata.SetupGet(x => x.EntityToDatabaseObject).Returns(new Dictionary<string, DatabaseObject>
            {
                ["Book"] = databaseObject
            });
            metadata.Setup(x => x.IsDevelopmentMode()).Returns(isDevelopment);
            metadata.Setup(x => x.GetSourceDefinition("Book")).Returns(databaseObject.SourceDefinition);

            return (new TestSqlQueryStructure(metadata.Object), metadata);
        }

        private sealed class TestSqlQueryStructure : BaseSqlQueryStructure
        {
            public TestSqlQueryStructure(ISqlMetadataProvider metadataProvider)
                : base(metadataProvider, new Mock<IAuthorizationResolver>().Object, null!, entityName: "Book")
            {
            }

            public static string Stringify(object value) => GetStringifiedValue(value);

            public object ParseWithContext(string value, string fieldName, Type type) =>
                GetParamAsSystemType(value, fieldName, type);

            public object ParseTypedWithContext(object value, string fieldName, Type type) =>
                GetParamAsSystemType(value, fieldName, type);
        }
    }
}
