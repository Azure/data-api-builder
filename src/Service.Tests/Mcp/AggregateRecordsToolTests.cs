// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Core.Models;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Resolvers.Factories;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Core.Services.MetadataProviders;
using Azure.DataApiBuilder.Mcp.BuiltInTools;
using Azure.DataApiBuilder.Mcp.Model;
using Azure.DataApiBuilder.Mcp.Utils;
using Azure.DataApiBuilder.Service.GraphQLBuilder.GraphQLTypes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.Mcp
{
    /// <summary>
    /// Integration tests for the AggregateRecordsTool MCP tool.
    /// Covers tool metadata/schema, configuration, input validation,
    /// alias conventions, cursor/pagination, timeout/cancellation, spec examples,
    /// and blog scenario validation.
    /// </summary>
    [TestClass]
    public class AggregateRecordsToolTests
    {
        #region Tool Metadata Tests

        [TestMethod]
        public void GetToolMetadata_ReturnsCorrectNameAndType()
        {
            AggregateRecordsTool tool = new();
            Tool metadata = tool.GetToolMetadata();

            Assert.AreEqual("aggregate_records", metadata.Name);
            Assert.AreEqual(McpEnums.ToolType.BuiltIn, tool.ToolType);
        }

        [TestMethod]
        public void GetToolMetadata_HasRequiredSchemaProperties()
        {
            AggregateRecordsTool tool = new();
            Tool metadata = tool.GetToolMetadata();

            Assert.AreEqual(JsonValueKind.Object, metadata.InputSchema.ValueKind);
            Assert.IsTrue(metadata.InputSchema.TryGetProperty("properties", out JsonElement properties));
            Assert.IsTrue(metadata.InputSchema.TryGetProperty("required", out JsonElement required));

            // Verify required fields
            List<string> requiredFields = new();
            foreach (JsonElement r in required.EnumerateArray())
            {
                requiredFields.Add(r.GetString()!);
            }

            CollectionAssert.Contains(requiredFields, "entity");
            CollectionAssert.Contains(requiredFields, "function");
            CollectionAssert.DoesNotContain(requiredFields, "field",
                "'field' must not be required; it defaults to '*'.");

            // Verify the field property declares '*' as its default value.
            JsonElement fieldProp = properties.GetProperty("field");
            Assert.IsTrue(fieldProp.TryGetProperty("default", out JsonElement fieldDefault),
                "'field' property must declare a default value.");
            Assert.AreEqual("*", fieldDefault.GetString(),
                "'field' default must be '*'.");

            // Verify all schema properties exist with correct types
            AssertSchemaProperty(properties, "entity", "string");
            AssertSchemaProperty(properties, "function", "string");
            AssertSchemaProperty(properties, "field", "string");
            AssertSchemaProperty(properties, "distinct", "boolean");
            AssertSchemaProperty(properties, "filter", "string");
            AssertSchemaProperty(properties, "groupby", "array");
            AssertSchemaProperty(properties, "orderby", "string");
            AssertSchemaProperty(properties, "having", "object");
            AssertSchemaProperty(properties, "first", "integer");
            AssertSchemaProperty(properties, "after", "string");
        }

        [TestMethod]
        public void GetToolMetadata_DescriptionDocumentsWorkflowAndAlias()
        {
            AggregateRecordsTool tool = new();
            Tool metadata = tool.GetToolMetadata();

            Assert.IsTrue(metadata.Description!.Contains("describe_entities"),
                "Tool description must instruct models to call describe_entities first.");
            Assert.IsTrue(metadata.Description.Contains("1)"),
                "Tool description must use numbered workflow steps.");
            Assert.IsTrue(metadata.Description.Contains("{function}_{field}"),
                "Tool description must document the alias pattern '{function}_{field}'.");
            Assert.IsTrue(metadata.Description.Contains("'count'"),
                "Tool description must mention the special 'count' alias for count(*).");
        }

        #endregion

        #region Metadata and Query Construction Tests

        [DataTestMethod]
        [DataRow(EntitySourceType.Table, false)]
        [DataRow(EntitySourceType.View, false)]
        [DataRow(EntitySourceType.StoredProcedure, true)]
        public void ValidateEntitySourceType_OnlyRejectsStoredProcedures(EntitySourceType sourceType, bool expectError)
        {
            DatabaseObject databaseObject = sourceType switch
            {
                EntitySourceType.Table => new DatabaseTable("dbo", "books"),
                EntitySourceType.View => new DatabaseView("dbo", "books"),
                _ => new DatabaseStoredProcedure("dbo", "books")
            };
            databaseObject.SourceType = sourceType;

            CallToolResult? result = InvokePrivate<CallToolResult?>(
                "ValidateEntitySourceType",
                "Book",
                databaseObject,
                "aggregate_records",
                null);

            Assert.AreEqual(expectError, result is not null);
            if (result is not null)
            {
                AssertErrorResult(result, "InvalidEntity");
            }
        }

        /// <summary>
        /// Verifies that aggregate and group-by fields are resolved independently and that either kind of missing field produces a field error.
        /// </summary>
        [TestMethod]
        public void ValidateFieldsExist_ValidatesAggregateAndGroupByFields()
        {
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(x => x.TryGetBackingColumn("Book", "price", out It.Ref<string?>.IsAny))
                .Returns((string _, string field, out string? backing) =>
                {
                    backing = field == "price" ? "book_price" : null;
                    return field == "price";
                });
            metadata.Setup(x => x.TryGetBackingColumn("Book", "category", out It.Ref<string?>.IsAny))
                .Returns((string _, string field, out string? backing) =>
                {
                    backing = field == "category" ? "book_category" : null;
                    return field == "category";
                });

            AggregateRecordsTool.AggregateArguments valid = CreateAggregateArguments(
                field: "price",
                groupby: new() { "category" });
            Assert.IsNull(InvokePrivate<CallToolResult?>(
                "ValidateFieldsExist", valid, "Book", metadata.Object, "aggregate_records", null));

            AggregateRecordsTool.AggregateArguments badField = valid with { Field = "missing" };
            CallToolResult fieldError = InvokePrivate<CallToolResult>(
                "ValidateFieldsExist", badField, "Book", metadata.Object, "aggregate_records", null);
            AssertErrorResult(fieldError, "FieldNotFound");

            AggregateRecordsTool.AggregateArguments badGroup = valid with { Groupby = new() { "missing" } };
            CallToolResult groupError = InvokePrivate<CallToolResult>(
                "ValidateFieldsExist", badGroup, "Book", metadata.Object, "aggregate_records", null);
            AssertErrorResult(groupError, "FieldNotFound");
        }

        /// <summary>
        /// Verifies mapped fields resolve to backing columns, missing fields return an error, and count(*) uses the first primary key.
        /// </summary>
        [TestMethod]
        public void ResolveBackingField_HandlesMappedFieldsAndCountStarPrimaryKeys()
        {
            SourceDefinition definition = new();
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(x => x.TryGetBackingColumn("Book", "price", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? backing) =>
                {
                    backing = "book_price";
                    return true;
                });
            metadata.Setup(x => x.TryGetBackingColumn("Book", "missing", out It.Ref<string?>.IsAny))
                .Returns(false);
            metadata.Setup(x => x.GetSourceDefinition("Book")).Returns(definition);

            object?[] mappedArgs =
            {
                CreateAggregateArguments(field: "price"), "Book", metadata.Object, "aggregate_records", null, null
            };
            string mapped = InvokePrivateWithMutableArguments<string>("ResolveBackingField", mappedArgs);
            Assert.AreEqual("book_price", mapped);
            Assert.IsNull(mappedArgs[4]);

            object?[] missingArgs =
            {
                CreateAggregateArguments(field: "missing"), "Book", metadata.Object, "aggregate_records", null, null
            };
            Assert.IsNull(InvokePrivateWithMutableArguments<string?>("ResolveBackingField", missingArgs));
            AssertErrorResult((CallToolResult)missingArgs[4]!, "FieldNotFound");

            AggregateRecordsTool.AggregateArguments countStar = CreateAggregateArguments(
                function: "count",
                field: "*",
                isCountStar: true);
            object?[] noPrimaryKeyArgs = { countStar, "Book", metadata.Object, "aggregate_records", null, null };
            Assert.IsNull(InvokePrivateWithMutableArguments<string?>("ResolveBackingField", noPrimaryKeyArgs));
            AssertErrorResult((CallToolResult)noPrimaryKeyArgs[4]!, "InvalidEntity");

            definition.PrimaryKey.Add("book_id");
            object?[] primaryKeyArgs = { countStar, "Book", metadata.Object, "aggregate_records", null, null };
            Assert.AreEqual("book_id", InvokePrivateWithMutableArguments<string>("ResolveBackingField", primaryKeyArgs));
        }

        /// <summary>
        /// Verifies group-by, distinct aggregation, having predicates, and paging inputs populate their corresponding query-structure state.
        /// </summary>
        [TestMethod]
        public void BuildAggregationStructure_AddsGroupsAggregationHavingAndPaginationState()
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(x => x.TryGetBackingColumn("Book", "category", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? backing) =>
                {
                    backing = "book_category";
                    return true;
                });
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(
                function: "sum",
                field: "price",
                distinct: true,
                first: 2,
                groupby: new() { "category" },
                havingOperators: new()
                {
                    ["eq"] = 10,
                    ["neq"] = 20,
                    ["gt"] = 30,
                    ["gte"] = 40,
                    ["lt"] = 50,
                    ["lte"] = 60
                },
                havingInValues: new() { 20, 40 });

            InvokePrivate<object?>(
                "BuildAggregationStructure",
                args,
                structure,
                new DatabaseTable("dbo", "books"),
                "book_price",
                "sum_price",
                "Book",
                metadata.Object);

            Assert.AreEqual(1, structure.Columns.Count);
            Assert.AreEqual(1, structure.GroupByMetadata.Fields.Count);
            Assert.AreEqual(1, structure.GroupByMetadata.Aggregations.Count);
            Assert.IsTrue(structure.GroupByMetadata.RequestedAggregations);
            Assert.IsNotNull(structure.GroupByMetadata.Aggregations[0].HavingPredicates);
            Assert.AreEqual(8, structure.Parameters.Count);
            Assert.IsTrue(structure.IsListQuery);
            Assert.AreEqual(0, structure.OrderByColumns.Count);
        }

        [TestMethod]
        public void BuildAggregationStructure_InvalidHavingOperator_ThrowsArgumentException()
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(
                havingOperators: new() { ["invalid"] = 10 });

            TargetInvocationException exception = Assert.ThrowsException<TargetInvocationException>(() => InvokePrivate<object?>(
                "BuildAggregationStructure",
                args,
                structure,
                new DatabaseTable("dbo", "books"),
                "book_price",
                "sum_price",
                "Book",
                Mock.Of<ISqlMetadataProvider>()));

            Assert.IsInstanceOfType<ArgumentException>(exception.InnerException);
        }

        [TestMethod]
        public void BuildAggregationStructure_InvalidGroupByMapping_ThrowsDataApiBuilderException()
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(x => x.TryGetBackingColumn("Book", "missing", out It.Ref<string?>.IsAny))
                .Returns(false);
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(groupby: new() { "missing" });

            TargetInvocationException exception = Assert.ThrowsException<TargetInvocationException>(() =>
                InvokePrivate<object?>(
                    "BuildAggregationStructure",
                    args,
                    structure,
                    new DatabaseTable("dbo", "books"),
                    "book_price",
                    "sum_price",
                    "Book",
                    metadata.Object));

            Assert.IsInstanceOfType<Azure.DataApiBuilder.Service.Exceptions.DataApiBuilderException>(exception.InnerException);
        }

        [DataTestMethod]
        [DataRow("SELECT TOP 10 value FOR JSON PATH", true, "desc", false, "SELECT value ORDER BY SUM([table0].[price]) DESC OFFSET @param0 ROWS FETCH NEXT @param1 ROWS ONLY FOR JSON PATH", DisplayName = "Paging removes TOP and inserts descending OFFSET/FETCH before FOR JSON")]
        [DataRow("SELECT value FOR JSON PATH", false, "asc", true, "SELECT value ORDER BY SUM(DISTINCT [table0].[price]) ASC FOR JSON PATH", DisplayName = "Distinct ascending order is inserted before FOR JSON")]
        [DataRow("SELECT value", false, "desc", false, "SELECT value ORDER BY SUM([table0].[price]) DESC", DisplayName = "Descending order is appended when no JSON suffix exists")]
        public void ApplyOrderByAndPagination_RewritesSql(
            string sql,
            bool paginate,
            string orderby,
            bool distinct,
            string expected)
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            Mock<IQueryBuilder> builder = new();
            builder.Setup(x => x.QuoteIdentifier(It.IsAny<string>()))
                .Returns((string value) => $"[{value}]");
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(
                function: "sum",
                field: "price",
                distinct: distinct,
                orderby: orderby,
                first: paginate ? 9 : null,
                after: paginate ? Convert.ToBase64String(Encoding.UTF8.GetBytes("4")) : null,
                groupby: new() { "category" });

            string result = InvokePrivate<string>(
                "ApplyOrderByAndPagination", sql, args, structure, builder.Object, "price", "sum_price");

            Assert.AreEqual(expected, result);
            Assert.AreEqual(paginate ? 2 : 0, structure.Parameters.Count);
        }

        public static IEnumerable<object[]> DwSqlOrderingCases =>
            from function in new[] { "sum", "avg", "min", "max", "count" }
            from useJsonFunctions in new[] { false, true }
            from paginate in new[] { false, true }
            from distinct in new[] { false, true }
            from direction in new[] { "asc", "desc" }
            from having in new[] { false, true }
            select new object[] { function, function == "count" && !distinct ? "*" : "price", useJsonFunctions, paginate, distinct, direction, having };

        [DataTestMethod]
        [DynamicData(nameof(DwSqlOrderingCases), DynamicDataSourceType.Property)]
        public void ApplyOrderByAndPagination_DwSqlOrdersInsideGroupedQuery(
            string function, string field, bool useJsonFunctions, bool paginate, bool distinct, string direction, bool having)
        {
            var (structure, view, metadata) = CreateGroupedViewStructure();
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(
                function: function, field: field, isCountStar: field == "*",
                distinct: distinct, orderby: direction,
                after: paginate ? Convert.ToBase64String(Encoding.UTF8.GetBytes("4")) : null,
                first: paginate ? 9 : null, groupby: new() { "category" },
                havingOperators: having ? new() { ["gt"] = 10 } : null)
                with
            { UserProvidedOrderby = direction == "asc" };
            string alias = AggregateRecordsTool.ComputeAlias(function, field);
            InvokePrivate<object?>("BuildAggregationStructure",
                args, structure, view, "book_price", alias, "Book", metadata.Object);
            DwSqlQueryBuilder builder = new(enableNto1JoinOpt: useJsonFunctions);

            string sql = InvokePrivate<string>("ApplyOrderByAndPagination",
                builder.Build(structure), args, structure, builder, "book_price", alias);

            string order = useJsonFunctions
                ? $"{function.ToUpperInvariant()}({(distinct ? "DISTINCT " : string.Empty)}[table0].[book_price])"
                : $"[{alias}]";
            int havingParameterCount = having ? 1 : 0;
            string offsetParameter = $"@param{havingParameterCount}";
            string limitParameter = $"@param{havingParameterCount + 1}";
            string paging = paginate ? $" OFFSET {offsetParameter} ROWS FETCH NEXT {limitParameter} ROWS ONLY" : string.Empty;
            string suffix = useJsonFunctions ? " FOR JSON PATH, INCLUDE_NULL_VALUES" : ") AS [table0]";
            StringAssert.EndsWith(sql, $" ORDER BY {order} {direction.ToUpperInvariant()}{paging}{suffix}");
            StringAssert.Contains(sql, "GROUP BY [table0].[book_category]");
            StringAssert.Contains(sql, $" AS [{alias}]");
            Assert.AreEqual(!paginate, sql.Contains("SELECT TOP 10"));
            Assert.AreEqual(havingParameterCount + (paginate ? 2 : 0), structure.Parameters.Count);
            if (having)
            {
                int havingIndex = sql.IndexOf(" HAVING ", StringComparison.Ordinal);
                Assert.IsTrue(havingIndex > sql.IndexOf(" GROUP BY ", StringComparison.Ordinal));
                Assert.IsTrue(havingIndex < sql.LastIndexOf(" ORDER BY ", StringComparison.Ordinal));
                Assert.AreEqual(10d, structure.Parameters["@param0"].Value);
            }

            if (paginate)
            {
                Assert.AreEqual(4, structure.Parameters[offsetParameter].Value);
                Assert.AreEqual(10, structure.Parameters[limitParameter].Value);
            }

            if (useJsonFunctions)
            {
                Assert.IsFalse(sql.Contains("WITHIN GROUP"));
            }
            else
            {
                StringAssert.Contains(sql, $"WITHIN GROUP (ORDER BY [{alias}] {direction.ToUpperInvariant()})+']','[]') FROM (");
            }
        }

        [DataTestMethod]
        [DataRow("SELECT value", false)]
        [DataRow("SELECT value", true)]
        [DataRow("SELECT value) AS [table0] trailing", false)]
        [DataRow("SELECT value) AS [table0] trailing", true)]
        public void ApplyOrderByAndPagination_UnexpectedDwSqlSuffix_Throws(string rebuiltSql, bool paginate)
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            Mock<DwSqlQueryBuilder> dwSqlBuilder = new(false) { CallBase = true };
            Mock<IQueryBuilder> builder = dwSqlBuilder.As<IQueryBuilder>();
            builder.Setup(x => x.Build(structure)).Returns(rebuiltSql);
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(first: paginate ? 9 : null);

            TargetInvocationException exception = Assert.ThrowsException<TargetInvocationException>(() =>
                InvokePrivate<string>("ApplyOrderByAndPagination",
                    "SELECT value) AS [table0]", args, structure, builder.Object, "book_price", "sum_price"));

            Assert.IsInstanceOfType<InvalidOperationException>(exception.InnerException);
            StringAssert.Contains(exception.InnerException!.Message, "expected derived-table alias");
        }

        [TestMethod]
        public void ApplyOrderByAndPagination_DwSqlUsesSuppliedProjectionAlias()
        {
            var (structure, view, metadata) = CreateGroupedViewStructure();
            AggregateRecordsTool.AggregateArguments args = CreateAggregateArguments(groupby: new() { "category" });
            const string ALIAS = "projected_total";
            InvokePrivate<object?>("BuildAggregationStructure",
                args, structure, view, "book_price", ALIAS, "Book", metadata.Object);
            DwSqlQueryBuilder builder = new();

            string sql = InvokePrivate<string>("ApplyOrderByAndPagination",
                builder.Build(structure), args, structure, builder, "book_price", ALIAS);

            StringAssert.Contains(sql, $" AS [{ALIAS}]");
            StringAssert.Contains(sql, $"WITHIN GROUP (ORDER BY [{ALIAS}] DESC)");
            StringAssert.EndsWith(sql, $" ORDER BY [{ALIAS}] DESC) AS [table0]");
        }

        #endregion

        #region Configuration Tests

        [DataTestMethod]
        [DataRow(false, true, DisplayName = "Runtime-level disabled")]
        [DataRow(true, false, DisplayName = "Entity-level DML disabled")]
        public async Task AggregateRecords_Disabled_ReturnsToolDisabledError(bool runtimeEnabled, bool entityDmlEnabled)
        {
            RuntimeConfig config = entityDmlEnabled
                ? CreateConfig(aggregateRecordsEnabled: runtimeEnabled)
                : CreateConfigWithEntityDmlDisabled();
            IServiceProvider sp = CreateServiceProvider(config);

            CallToolResult result = await ExecuteToolAsync(sp, "{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\"}");

            AssertErrorResult(result, "ToolDisabled");
        }

        #endregion

        #region Input Validation Tests - Missing/Invalid Arguments

        [DataTestMethod]
        [DataRow("{\"function\": \"count\", \"field\": \"*\"}", null, DisplayName = "Missing entity")]
        [DataRow("{\"entity\": \"Book\", \"field\": \"*\"}", null, DisplayName = "Missing function")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"avg\"}", "field", DisplayName = "Missing field for non-count function")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"sum\"}", "field", DisplayName = "Missing field for sum function")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"median\", \"field\": \"price\"}", "median", DisplayName = "Invalid function 'median'")]
        public async Task AggregateRecords_MissingOrInvalidRequiredArgs_ReturnsInvalidArguments(string json, string expectedInMessage)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            string message = AssertErrorResult(result, "InvalidArguments");
            if (!string.IsNullOrEmpty(expectedInMessage))
            {
                Assert.IsTrue(message.Contains(expectedInMessage),
                    $"Error message must contain '{expectedInMessage}'. Actual: '{message}'");
            }
        }

        [TestMethod]
        public async Task AggregateRecords_NullArguments_ReturnsInvalidArguments()
        {
            IServiceProvider sp = CreateDefaultServiceProvider();
            AggregateRecordsTool tool = new();

            CallToolResult result = await tool.ExecuteAsync(null, sp, CancellationToken.None);

            AssertErrorResult(result, "InvalidArguments");
        }

        #endregion

        #region Input Validation Tests - Field/Function Compatibility

        [DataTestMethod]
        [DataRow("{\"entity\": \"Book\", \"function\": \"avg\", \"field\": \"*\"}", "count",
            DisplayName = "Star field with avg (must mention count)")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"distinct\": true}", "DISTINCT",
            DisplayName = "Distinct with count(*)")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"distinct\": true}", "DISTINCT",
            DisplayName = "Distinct with implicit count(*) default (issue #3280)")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"avg\"}", "field",
            DisplayName = "Non-count function without field returns InvalidArguments (issue #3280)")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": 123}", "field",
            DisplayName = "Non-string field value returns InvalidArguments")]
        public async Task AggregateRecords_InvalidFieldFunctionCombination_ReturnsInvalidArguments(string json, string expectedInMessage)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            string message = AssertErrorResult(result, "InvalidArguments");
            Assert.IsTrue(message.Contains(expectedInMessage),
                $"Error message must contain '{expectedInMessage}'. Actual: '{message}'");
        }

        [DataTestMethod]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"field\":\"\"}", "EntityNotFound", DisplayName = "Empty count field reaches metadata resolution")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"sum\",\"field\":\"\"}", "InvalidArguments", DisplayName = "Empty non-count field is invalid")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"field\":\"id\",\"distinct\":\"yes\"}", "InvalidArguments", DisplayName = "Distinct must be Boolean")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"first\":0}", "InvalidArguments", DisplayName = "Page size must be positive")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"first\":1}", "InvalidArguments", DisplayName = "Page size requires group-by")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"after\":\"MA==\"}", "InvalidArguments", DisplayName = "Cursor requires page size")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"groupby\":[\"title\"],\"after\":\"MA==\"}", "InvalidArguments", DisplayName = "Grouped cursor still requires page size")]
        [DataRow("{\"entity\":\"Book\",\"function\":\"count\",\"groupby\":[\"title\"],\"having\":{\"in\":[]}}", "InvalidArguments", DisplayName = "Having in-list cannot be empty")]
        public async Task AggregateRecords_AdditionalArgumentEdges_ReturnExpectedError(string json, string expectedError)
        {
            CallToolResult result = await ExecuteToolAsync(CreateDefaultServiceProvider(), json);

            AssertErrorResult(result, expectedError);
        }

        [TestMethod]
        public async Task AggregateRecords_ValidHavingOperators_PassArgumentValidation()
        {
            const string json = """
                {
                    "entity": "Book",
                    "function": "count",
                    "groupby": ["title", "TITLE", ""],
                    "having": {
                        "eq": 1,
                        "neq": 2,
                        "gt": 3,
                        "gte": 4,
                        "lt": 5,
                        "lte": 6,
                        "in": [7, 8]
                    }
                }
                """;

            CallToolResult result = await ExecuteToolAsync(CreateDefaultServiceProvider(), json);

            JsonElement content = ParseContent(result);
            Assert.AreNotEqual(
                "InvalidArguments",
                content.GetProperty("error").GetProperty("type").GetString());
        }

        #endregion

        #region Input Validation Tests - GroupBy Dependencies

        [DataTestMethod]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"having\": {\"gt\": 5}}", "groupby",
            DisplayName = "Having without groupby")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"groupby\": [\"title\"], \"orderby\": \"ascending\"}", "'asc' or 'desc'",
            DisplayName = "Invalid orderby value")]
        public async Task AggregateRecords_GroupByDependencyViolation_ReturnsInvalidArguments(string json, string expectedInMessage)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            string message = AssertErrorResult(result, "InvalidArguments");
            Assert.IsTrue(message.Contains(expectedInMessage),
                $"Error message must contain '{expectedInMessage}'. Actual: '{message}'");
        }

        #endregion

        #region Input Validation Tests - Orderby Shape (Issue #3810)

        /// <summary>
        /// Wrong JSON types must return a tool-specific argument error, regardless of grouping.
        /// </summary>
        [DataTestMethod]
        [DataRow("[\"desc\"]")]
        [DataRow("[\"title desc\"]")]
        [DataRow("[]")]
        [DataRow("[null]")]
        [DataRow("{}")]
        [DataRow("123")]
        [DataRow("true")]
        [DataRow("false")]
        public async Task AggregateRecords_InvalidOrderbyShape_ReturnsActionableInvalidArguments(string orderby)
        {
            foreach (string grouping in new[] { string.Empty, ",\"groupby\":[]", ",\"groupby\":[\"title\"]" })
            {
                string json = $"{{\"entity\":\"Book\",\"function\":\"count\",\"orderby\":{orderby}{grouping}}}";
                CallToolResult result = await ExecuteToolAsync(CreateDefaultServiceProvider(), json);

                string message = AssertErrorResult(result, "InvalidArguments");
                StringAssert.Contains(message, "'orderby'");
                StringAssert.Contains(message, "string");
                StringAssert.Contains(message, "'asc'");
                StringAssert.Contains(message, "'desc'");
                StringAssert.Contains(message, "\"desc\"");
            }
        }

        /// <summary>
        /// Preserve existing optional/null/blank handling, normalization, and the grouped descending default.
        /// </summary>
        [DataTestMethod]
        [DataRow(null, "desc")]
        [DataRow("null", "desc")]
        [DataRow("\"\"", "desc")]
        [DataRow("\"   \"", "desc")]
        [DataRow("\"asc\"", "asc")]
        [DataRow("\"desc\"", "desc")]
        [DataRow("\" ASC \"", "asc")]
        [DataRow("\" DeSc \"", "desc")]
        public void AggregateRecords_ValidOrderby_PreservesDirectionAndDefault(string? orderby, string expectedDirection)
        {
            string orderbyProperty = orderby is null ? string.Empty : $",\"orderby\":{orderby}";
            using JsonDocument arguments = JsonDocument.Parse(
                $"{{\"entity\":\"Book\",\"function\":\"count\",\"groupby\":[\"title\"]{orderbyProperty}}}");
            object?[] parameters = { arguments, CreateConfig(), "aggregate_records", null, null };

            CallToolResult? error = InvokePrivateWithMutableArguments<CallToolResult?>(
                "TryParseAndValidateArguments", parameters);

            Assert.IsNull(error);
            AggregateRecordsTool.AggregateArguments parsed = (AggregateRecordsTool.AggregateArguments)parameters[3]!;
            Assert.AreEqual(expectedDirection, parsed.Orderby);
            CollectionAssert.AreEqual(new[] { "title" }, parsed.Groupby);
        }

        #endregion

        #region Input Validation Tests - Orderby Without Groupby (Issue #3279)

        /// <summary>
        /// Verifies that orderby without groupby is silently ignored rather than rejected.
        /// This is the core fix for https://github.com/Azure/data-api-builder/issues/3279.
        /// The tool should pass input validation and only fail at metadata resolution (no real DB).
        /// </summary>
        [DataTestMethod]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"orderby\": \"desc\"}",
            DisplayName = "count(*) with orderby desc, no groupby")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"orderby\": \"asc\"}",
            DisplayName = "count(*) with orderby asc, no groupby")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"orderby\": \"ascending\"}",
            DisplayName = "Invalid orderby value without groupby is silently ignored")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"orderby\": \"garbage\"}",
            DisplayName = "Nonsense orderby value without groupby is silently ignored")]
        public async Task AggregateRecords_OrderbyWithoutGroupby_PassesValidation(string json)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            // The provider intentionally has no metadata factory. Require that exact boundary,
            // rather than allowing an UnexpectedError to pass this compatibility test.
            AssertErrorResult(result, "EntityNotFound");
        }

        /// <summary>
        /// Verifies that simple count(*) without orderby or groupby passes validation.
        /// </summary>
        [TestMethod]
        public async Task AggregateRecords_SimpleCountStar_PassesValidation()
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp,
                "{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\"}");

            // If the tool succeeds, that's acceptable — the test is focused on input validation.
            if (result.IsError != true)
            {
                return;
            }

            JsonElement content = ParseContent(result);
            string errorType = content.GetProperty("error").GetProperty("type").GetString()!;
            Assert.AreNotEqual("InvalidArguments", errorType,
                "Simple count(*) must pass input validation.");
        }

        /// <summary>
        /// Verifies that count without an explicit field passes validation by defaulting to '*' (issue #3280).
        /// </summary>
        [TestMethod]
        public async Task AggregateRecords_CountWithoutField_PassesValidation()
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp,
                "{\"entity\": \"Book\", \"function\": \"count\"}");

            // May fail at metadata resolution (no real DB), but must NOT fail with InvalidArguments.
            if (result.IsError != true)
            {
                return;
            }

            JsonElement content = ParseContent(result);
            string errorType = content.GetProperty("error").GetProperty("type").GetString()!;
            Assert.AreNotEqual("InvalidArguments", errorType,
                "count without field must pass input validation by defaulting to '*' (issue #3280).");
        }

        /// <summary>
        /// Verifies that the orderby schema property has no default value (fix for #3279).
        /// </summary>
        [TestMethod]
        public void GetToolMetadata_OrderbySchemaHasNoDefault()
        {
            AggregateRecordsTool tool = new();
            Tool metadata = tool.GetToolMetadata();

            JsonElement properties = metadata.InputSchema.GetProperty("properties");
            JsonElement orderbyProp = properties.GetProperty("orderby");

            Assert.IsFalse(orderbyProp.TryGetProperty("default", out _),
                "The 'orderby' schema property must not have a default value. " +
                "A default causes LLMs to always send orderby, which previously forced groupby to be required.");
        }

        #endregion

        #region Input Validation Tests - Having Clause

        [DataTestMethod]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"groupby\": [\"title\"], \"having\": {\"between\": 5}}",
            "between", DisplayName = "Unsupported having operator")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"groupby\": [\"title\"], \"having\": {\"eq\": \"ten\"}}",
            "numeric", DisplayName = "Non-numeric having scalar")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"groupby\": [\"title\"], \"having\": {\"in\": [5, \"abc\"]}}",
            "numeric", DisplayName = "Non-numeric value in having.in array")]
        [DataRow("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\", \"groupby\": [\"title\"], \"having\": {\"in\": 5}}",
            "numeric array", DisplayName = "Having.in not an array")]
        public async Task AggregateRecords_InvalidHaving_ReturnsInvalidArguments(string json, string expectedInMessage)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            string message = AssertErrorResult(result, "InvalidArguments");
            Assert.IsTrue(message.Contains(expectedInMessage),
                $"Error message must contain '{expectedInMessage}'. Actual: '{message}'");
        }

        #endregion

        #region Alias Convention Tests

        [DataTestMethod]
        [DataRow("count", "*", "count", DisplayName = "count(*) → 'count'")]
        [DataRow("count", "supplierId", "count_supplierId", DisplayName = "count(supplierId)")]
        [DataRow("avg", "unitPrice", "avg_unitPrice", DisplayName = "avg(unitPrice)")]
        [DataRow("sum", "unitPrice", "sum_unitPrice", DisplayName = "sum(unitPrice)")]
        [DataRow("min", "price", "min_price", DisplayName = "min(price)")]
        [DataRow("max", "price", "max_price", DisplayName = "max(price)")]
        public void ComputeAlias_ReturnsExpectedAlias(string function, string field, string expectedAlias)
        {
            Assert.AreEqual(expectedAlias, AggregateRecordsTool.ComputeAlias(function, field));
        }

        #endregion

        #region Cursor and Pagination Tests

        [DataTestMethod]
        [DataRow(null, 0, DisplayName = "null → 0")]
        [DataRow("", 0, DisplayName = "empty → 0")]
        [DataRow("   ", 0, DisplayName = "whitespace → 0")]
        public void DecodeCursorOffset_InvalidCursor_ReturnsZero(string cursor, int expected)
        {
            Assert.AreEqual(expected, AggregateRecordsTool.DecodeCursorOffset(cursor));
        }

        [TestMethod]
        public void DecodeCursorOffset_InvalidBase64_ReturnsZero()
        {
            Assert.AreEqual(0, AggregateRecordsTool.DecodeCursorOffset("not-valid-base64!!!"));
        }

        [DataTestMethod]
        [DataRow("abc", 0, DisplayName = "non-numeric → 0")]
        [DataRow("0", 0, DisplayName = "zero → 0")]
        [DataRow("5", 5, DisplayName = "5 round-trip")]
        [DataRow("15", 15, DisplayName = "15 round-trip")]
        [DataRow("1000", 1000, DisplayName = "1000 round-trip")]
        public void DecodeCursorOffset_Base64Encoded_ReturnsExpectedOffset(string rawValue, int expectedOffset)
        {
            string cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawValue));
            Assert.AreEqual(expectedOffset, AggregateRecordsTool.DecodeCursorOffset(cursor));
        }

        /// <summary>
        /// Verifies paging requires group-by and first, while order-by without group-by is ignored rather than rejected.
        /// </summary>
        [DataTestMethod]
        [DataRow(0, true, 1, null, false, "first", DisplayName = "Page size without group-by is rejected")]
        [DataRow(0, true, null, "MA==", false, "after", DisplayName = "Cursor without group-by is rejected")]
        [DataRow(1, true, null, "MA==", false, "first", DisplayName = "Cursor without page size is rejected")]
        [DataRow(0, true, null, null, true, null, DisplayName = "Order-by without group-by is ignored")]
        public void ValidateGroupByDependencies_HandlesEveryDependency(
            int groupbyCount,
            bool userProvidedOrderby,
            int? first,
            string? after,
            bool expectSuccess,
            string? expectedText)
        {
            CallToolResult? result = AggregateRecordsTool.ValidateGroupByDependencies(
                groupbyCount,
                ref userProvidedOrderby,
                first,
                after,
                "aggregate_records",
                logger: null);

            Assert.AreEqual(expectSuccess, result is null);
            if (groupbyCount == 0)
            {
                Assert.IsFalse(userProvidedOrderby);
            }

            if (result is not null && expectedText is not null)
            {
                StringAssert.Contains(GetText(result), expectedText);
            }
        }

        [TestMethod]
        public void BuildSimpleResponse_NullEmptyAndPopulatedResults_ReturnExpectedArrays()
        {
            foreach (JsonArray? input in new JsonArray?[]
            {
                null,
                new(),
                new(new JsonObject { ["count"] = 3 })
            })
            {
                CallToolResult result = InvokePrivateResponseBuilder(
                    "BuildSimpleResponse",
                    input,
                    "Book",
                    "count",
                    null);
                JsonElement response = ParseContent(result);
                JsonElement values = response.GetProperty("result");

                Assert.AreEqual(JsonValueKind.Array, values.ValueKind);
                Assert.AreEqual(1, values.GetArrayLength());
                if (input is null || input.Count == 0)
                {
                    Assert.AreEqual(JsonValueKind.Null, values[0].GetProperty("count").ValueKind);
                }
                else
                {
                    Assert.AreEqual(3, values[0].GetProperty("count").GetInt32());
                }
            }
        }

        /// <summary>
        /// Verifies a page-size-plus-one lookahead is removed and the next cursor advances from the incoming offset by returned item count.
        /// </summary>
        [TestMethod]
        public void BuildPaginatedResponse_TrimsLookaheadAndAdvancesCursor()
        {
            JsonArray input = new(
                new JsonObject { ["group"] = "a" },
                new JsonObject { ["group"] = "b" },
                new JsonObject { ["group"] = "c" });
            string after = Convert.ToBase64String(Encoding.UTF8.GetBytes("5"));

            CallToolResult result = InvokePrivateResponseBuilder(
                "BuildPaginatedResponse",
                input,
                2,
                after,
                "Book",
                null);
            JsonElement page = ParseContent(result).GetProperty("result");

            Assert.AreEqual(2, page.GetProperty("items").GetArrayLength());
            Assert.IsTrue(page.GetProperty("hasNextPage").GetBoolean());
            string endCursor = page.GetProperty("endCursor").GetString()!;
            Assert.AreEqual("7", Encoding.UTF8.GetString(Convert.FromBase64String(endCursor)));
        }

        [TestMethod]
        public void BuildPaginatedResponse_EmptyResult_HasNoCursorOrNextPage()
        {
            CallToolResult result = InvokePrivateResponseBuilder(
                "BuildPaginatedResponse",
                null,
                2,
                null,
                "Book",
                null);
            JsonElement page = ParseContent(result).GetProperty("result");

            Assert.AreEqual(0, page.GetProperty("items").GetArrayLength());
            Assert.IsFalse(page.GetProperty("hasNextPage").GetBoolean());
            Assert.AreEqual(JsonValueKind.Null, page.GetProperty("endCursor").ValueKind);
        }

        #endregion

        #region Timeout and Cancellation Tests

        [TestMethod]
        public async Task AggregateRecords_OperationCanceled_ReturnsExplicitCanceledMessage()
        {
            IServiceProvider sp = CreateDefaultServiceProvider();
            AggregateRecordsTool tool = new();

            CancellationTokenSource cts = new();
            cts.Cancel();

            JsonDocument args = JsonDocument.Parse("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\"}");
            CallToolResult result = await tool.ExecuteAsync(args, sp, cts.Token);

            Assert.IsTrue(result.IsError == true);
            JsonElement content = ParseContent(result);
            JsonElement error = content.GetProperty("error");

            Assert.AreEqual("OperationCanceled", error.GetProperty("type").GetString());
            string message = error.GetProperty("message").GetString()!;

            AssertContainsAll(message,
                ("NOT a tool error", "Message must state this is NOT a tool error."),
                ("canceled", "Message must mention the operation was canceled."),
                ("retry", "Message must tell the model it can retry."));
        }

        [DataTestMethod]
        [DataRow("Product", DisplayName = "Product entity")]
        [DataRow("HugeTransactionLog", DisplayName = "HugeTransactionLog entity")]
        public void BuildTimeoutErrorMessage_ContainsGuidance(string entityName)
        {
            string message = AggregateRecordsTool.BuildTimeoutErrorMessage(entityName);

            AssertContainsAll(message,
                (entityName, "Must include entity name."),
                ("NOT a tool error", "Must state this is NOT a tool error."),
                ("database did not respond", "Must explain the cause."),
                ("large datasets", "Must mention large datasets."),
                ("filter", "Must suggest filter."),
                ("groupby", "Must suggest reducing groupby."),
                ("first", "Must suggest pagination."));
        }

        [DataTestMethod]
        [DataRow("LargeProductCatalog", DisplayName = "LargeProductCatalog entity")]
        public void BuildOperationCanceledErrorMessage_ContainsGuidance(string entityName)
        {
            string message = AggregateRecordsTool.BuildOperationCanceledErrorMessage(entityName);

            AssertContainsAll(message,
                (entityName, "Must include entity name."),
                ("No results were returned", "Must state no results."));
        }

        [TestMethod]
        public async Task AggregateRecords_QueryTimeout_CancelsInFlightQueryAndReturnsTimeoutError()
        {
            CancellationToken observedToken = default;
            bool tokenOverloadCalled = false;
            Mock<IQueryExecutor> mockQueryExecutor = new();
            mockQueryExecutor
                .Setup(x => x.ExecuteQueryAsync<JsonDocument>(
                    It.IsAny<string>(),
                    It.IsAny<IDictionary<string, DbConnectionParam>>(),
                    It.IsAny<Func<DbDataReader, List<string>?, Task<JsonDocument>>?>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<HttpContext?>(),
                    It.IsAny<List<string>?>()))
                .Returns(async (
                    string _,
                    IDictionary<string, DbConnectionParam> _,
                    Func<DbDataReader, List<string>?, Task<JsonDocument>>? _,
                    string _,
                    CancellationToken token,
                    HttpContext? _,
                    List<string>? _) =>
                {
                    tokenOverloadCalled = true;
                    observedToken = token;
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    return JsonDocument.Parse("[{\"count\": 1}]");
                });

            IServiceProvider sp = CreateQueryExecutionServiceProvider(queryTimeoutSeconds: 1, mockQueryExecutor);
            AggregateRecordsTool tool = new();

            using JsonDocument args = JsonDocument.Parse("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\"}");
            CallToolResult result = await tool.ExecuteAsync(args, sp, CancellationToken.None);

            Assert.IsTrue(tokenOverloadCalled, "AggregateRecordsTool must invoke the CancellationToken-aware ExecuteQueryAsync overload.");
            Assert.IsTrue(observedToken.CanBeCanceled, "The token passed to ExecuteQueryAsync must be cancellable.");
            Assert.IsTrue(observedToken.IsCancellationRequested, "The timeout token should have canceled the in-flight query.");
            string message = AssertErrorResult(result, "TimeoutError");
            AssertContainsAll(message,
                ("Book", "Timeout error must name the entity."),
                ("database did not respond", "Timeout error must explain that the database did not respond."));
        }

        [TestMethod]
        public async Task AggregateRecords_CallerCancellationInFlight_ReturnsOperationCanceled()
        {
            using CancellationTokenSource callerCts = new();
            Mock<IQueryExecutor> mockQueryExecutor = new();
            mockQueryExecutor
                .Setup(x => x.ExecuteQueryAsync<JsonDocument>(
                    It.IsAny<string>(),
                    It.IsAny<IDictionary<string, DbConnectionParam>>(),
                    It.IsAny<Func<DbDataReader, List<string>?, Task<JsonDocument>>?>(),
                    It.IsAny<string>(),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<HttpContext?>(),
                    It.IsAny<List<string>?>()))
                .Returns(async (
                    string _,
                    IDictionary<string, DbConnectionParam> _,
                    Func<DbDataReader, List<string>?, Task<JsonDocument>>? _,
                    string _,
                    CancellationToken token,
                    HttpContext? _,
                    List<string>? _) =>
                {
                    callerCts.Cancel();
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                    return JsonDocument.Parse("[{\"count\": 1}]");
                });

            IServiceProvider sp = CreateQueryExecutionServiceProvider(queryTimeoutSeconds: 30, mockQueryExecutor);
            AggregateRecordsTool tool = new();

            using JsonDocument args = JsonDocument.Parse("{\"entity\": \"Book\", \"function\": \"count\", \"field\": \"*\"}");
            CallToolResult result = await tool.ExecuteAsync(args, sp, callerCts.Token);

            AssertErrorResult(result, "OperationCanceled");
        }

        #endregion

        #region Spec Example Tests - Alias Validation

        /// <summary>
        /// Validates the alias convention for all 13 spec examples.
        /// Examples that compute count(*) expect "count"; all others expect "function_field".
        /// </summary>
        [DataTestMethod]
        // Ex 1, 3, 6, 8, 11, 12: COUNT(*) → "count"
        [DataRow("count", "*", "count", DisplayName = "Spec 01/03/06/08/11/12: count(*) → 'count'")]
        // Ex 2, 7, 9, 13: AVG(unitPrice) → "avg_unitPrice"
        [DataRow("avg", "unitPrice", "avg_unitPrice", DisplayName = "Spec 02/07/09/13: avg(unitPrice)")]
        // Ex 4, 10: SUM(unitPrice) → "sum_unitPrice"
        [DataRow("sum", "unitPrice", "sum_unitPrice", DisplayName = "Spec 04/10: sum(unitPrice)")]
        // Ex 5: COUNT(supplierId) → "count_supplierId"
        [DataRow("count", "supplierId", "count_supplierId", DisplayName = "Spec 05: count(supplierId)")]
        public void SpecExamples_AliasConvention_IsCorrect(string function, string field, string expectedAlias)
        {
            Assert.AreEqual(expectedAlias, AggregateRecordsTool.ComputeAlias(function, field));
        }

        /// <summary>
        /// Spec Example 11-12: Cursor offset for first-page starts at 0, continuation decodes correctly.
        /// </summary>
        [TestMethod]
        public void SpecExample_PaginationCursor_DecodesCorrectly()
        {
            // First page: null cursor → offset 0
            Assert.AreEqual(0, AggregateRecordsTool.DecodeCursorOffset(null));

            // Continuation: cursor encoding "5" → offset 5
            string cursor = Convert.ToBase64String(Encoding.UTF8.GetBytes("5"));
            Assert.AreEqual(5, AggregateRecordsTool.DecodeCursorOffset(cursor));
        }

        #endregion

        #region Blog Scenario Tests

        /// <summary>
        /// Validates that exact JSON payloads from the DAB MCP blog pass input validation.
        /// The tool will fail at metadata resolution (no real DB) but must NOT return "InvalidArguments".
        /// </summary>
        [DataTestMethod]
        [DataRow(
            @"{""entity"":""Book"",""function"":""sum"",""field"":""totalRevenue"",""filter"":""isActive eq true and orderDate ge 2025-01-01"",""groupby"":[""customerId"",""customerName""],""orderby"":""desc"",""first"":1}",
            "sum", "totalRevenue",
            DisplayName = "Blog 1: Strategic customer importance")]
        [DataRow(
            @"{""entity"":""Book"",""function"":""sum"",""field"":""totalRevenue"",""filter"":""isActive eq true and inStock gt 0 and orderDate ge 2025-01-01"",""groupby"":[""productId"",""productName""],""orderby"":""asc"",""first"":1}",
            "sum", "totalRevenue",
            DisplayName = "Blog 2: Product discontinuation")]
        [DataRow(
            @"{""entity"":""Book"",""function"":""avg"",""field"":""quarterlyRevenue"",""filter"":""fiscalYear eq 2025"",""groupby"":[""region""],""having"":{""gt"":2000000},""orderby"":""desc""}",
            "avg", "quarterlyRevenue",
            DisplayName = "Blog 3: Quarterly performance")]
        [DataRow(
            @"{""entity"":""Book"",""function"":""sum"",""field"":""totalRevenue"",""filter"":""isActive eq true and customerType eq 'Retail' and (region eq 'Midwest' or region eq 'Southwest')"",""groupby"":[""region"",""customerTier""],""having"":{""gt"":5000000},""orderby"":""desc""}",
            "sum", "totalRevenue",
            DisplayName = "Blog 4: Revenue concentration")]
        [DataRow(
            @"{""entity"":""Book"",""function"":""sum"",""field"":""onHandValue"",""filter"":""discontinued eq true and onHandValue gt 0"",""groupby"":[""productLine"",""warehouseRegion""],""having"":{""gt"":2500000},""orderby"":""desc""}",
            "sum", "onHandValue",
            DisplayName = "Blog 5: Risk exposure")]
        public async Task BlogScenario_PassesInputValidation(string json, string function, string field)
        {
            IServiceProvider sp = CreateDefaultServiceProvider();

            CallToolResult result = await ExecuteToolAsync(sp, json);

            Assert.IsTrue(result.IsError == true);
            JsonElement content = ParseContent(result);
            string errorType = content.GetProperty("error").GetProperty("type").GetString()!;
            Assert.AreNotEqual("InvalidArguments", errorType,
                $"Blog scenario JSON must pass input validation. Got error: {errorType}");

            // Verify alias convention
            string expectedAlias = $"{function}_{field}";
            Assert.AreEqual(expectedAlias, AggregateRecordsTool.ComputeAlias(function, field));
        }

        #endregion

        #region FieldNotFound Error Helper Tests

        [DataTestMethod]
        [DataRow("Product", "badField", "field", DisplayName = "field parameter")]
        [DataRow("Product", "invalidCol", "groupby", DisplayName = "groupby parameter")]
        public void FieldNotFound_ReturnsCorrectErrorWithGuidance(string entity, string fieldName, string paramName)
        {
            CallToolResult result = McpErrorHelpers.FieldNotFound("aggregate_records", entity, fieldName, paramName, null);

            Assert.IsTrue(result.IsError == true);
            JsonElement content = ParseContent(result);
            JsonElement error = content.GetProperty("error");

            Assert.AreEqual("FieldNotFound", error.GetProperty("type").GetString());
            string message = error.GetProperty("message").GetString()!;

            AssertContainsAll(message,
                (fieldName, "Must include the invalid field name."),
                (entity, "Must include the entity name."),
                (paramName, "Must identify which parameter was invalid."),
                ("describe_entities", "Must guide the model to call describe_entities."));
        }

        #endregion

        #region Reusable Assertion Helpers

        /// <summary>
        /// Parses the JSON content from a <see cref="CallToolResult"/>.
        /// </summary>
        private static JsonElement ParseContent(CallToolResult result)
        {
            TextContentBlock firstContent = (TextContentBlock)result.Content[0];
            return JsonDocument.Parse(firstContent.Text).RootElement;
        }

        private static string GetText(CallToolResult result)
        {
            return ((TextContentBlock)result.Content[0]).Text;
        }

        private static CallToolResult InvokePrivateResponseBuilder(string methodName, params object?[] arguments)
        {
            MethodInfo method = typeof(AggregateRecordsTool).GetMethod(
                methodName,
                BindingFlags.NonPublic | BindingFlags.Static)!;
            return (CallToolResult)method.Invoke(null, arguments)!;
        }

        private static T InvokePrivate<T>(string methodName, params object?[] arguments)
        {
            MethodInfo method = typeof(AggregateRecordsTool).GetMethod(
                methodName,
                BindingFlags.NonPublic | BindingFlags.Static)!;
            return (T)method.Invoke(null, arguments)!;
        }

        private static T InvokePrivateWithMutableArguments<T>(string methodName, object?[] arguments)
        {
            MethodInfo method = typeof(AggregateRecordsTool).GetMethod(
                methodName,
                BindingFlags.NonPublic | BindingFlags.Static)!;
            return (T)method.Invoke(null, arguments)!;
        }

        private static AggregateRecordsTool.AggregateArguments CreateAggregateArguments(
            string function = "sum",
            string field = "price",
            bool isCountStar = false,
            bool distinct = false,
            string orderby = "desc",
            int? first = null,
            string? after = null,
            List<string>? groupby = null,
            Dictionary<string, double>? havingOperators = null,
            List<double>? havingInValues = null)
        {
            return new AggregateRecordsTool.AggregateArguments(
                EntityName: "Book",
                Function: function,
                Field: field,
                IsCountStar: isCountStar,
                Distinct: distinct,
                Filter: null,
                UserProvidedOrderby: true,
                Orderby: orderby,
                First: first,
                After: after,
                Groupby: groupby ?? new(),
                HavingOperators: havingOperators,
                HavingInValues: havingInValues);
        }

        private static (SqlQueryStructure Structure, DatabaseView View, Mock<ISqlMetadataProvider> Metadata) CreateGroupedViewStructure()
        {
            SqlQueryStructure structure = CreateUninitializedQueryStructure();
            structure.IsListQuery = true;
            ViewDefinition definition = new();
            definition.Columns.Add("book_category", new ColumnDefinition { SystemType = typeof(string) });
            definition.Columns.Add("book_price", new ColumnDefinition { SystemType = typeof(decimal) });
            DatabaseView view = new("dbo", "books") { ViewDefinition = definition };
            Mock<ISqlMetadataProvider> metadata = new();
            metadata.Setup(x => x.GetSourceDefinition("Book")).Returns(definition);
            metadata.Setup(x => x.TryGetBackingColumn("Book", "category", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? backing) =>
                {
                    backing = "book_category";
                    return true;
                });
            SetBackingField(structure, "EntityName", "Book");
            SetBackingField(structure, "MetadataProvider", metadata.Object);
            SetBackingField(structure, "DatabaseObject", view);
            SetBackingField(structure, "JoinQueries", new Dictionary<string, SqlQueryStructure>());
            SetBackingField(structure, "Joins", new List<SqlJoinStructure>());
            SetBackingField(structure, "Predicates", new List<Predicate>());
            SetBackingField(structure, "FilterPredicates", string.Empty);
            SetBackingField(structure, "DbPolicyPredicatesForOperations", new Dictionary<EntityActionOperation, string?>());
            SetBackingField(structure, "PaginationMetadata", new PaginationMetadata(structure));
            typeof(SqlQueryStructure).GetField("_limit", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(structure, (uint?)10);
            return (structure, view, metadata);
        }

        private static SqlQueryStructure CreateUninitializedQueryStructure()
        {
            SqlQueryStructure structure = (SqlQueryStructure)RuntimeHelpers.GetUninitializedObject(typeof(SqlQueryStructure));
            SetBackingField(structure, nameof(BaseQueryStructure.SourceAlias), "table0");
            SetBackingField(structure, nameof(BaseQueryStructure.Columns), new List<LabelledColumn>());
            SetBackingField(structure, nameof(BaseQueryStructure.Counter), new IncrementingInteger());
            structure.Parameters = new();
            SetBackingField(structure, nameof(SqlQueryStructure.OrderByColumns), new List<OrderByColumn>
            {
                new("dbo", "books", "id", "table0", OrderBy.DESC)
            });
            SetBackingField(structure, nameof(SqlQueryStructure.GroupByMetadata), new GroupByMetadata());
            return structure;
        }

        private static void SetBackingField(object instance, string propertyName, object value)
        {
            Type? type = instance.GetType();
            while (type is not null)
            {
                FieldInfo? field = type.GetField(
                    $"<{propertyName}>k__BackingField",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (field is not null)
                {
                    field.SetValue(instance, value);
                    return;
                }

                type = type.BaseType;
            }

            Assert.Fail($"Backing field for property '{propertyName}' was not found.");
        }

        /// <summary>
        /// Asserts that the result is an error with the expected error type.
        /// Returns the error message for further assertions.
        /// </summary>
        private static string AssertErrorResult(CallToolResult result, string expectedErrorType)
        {
            Assert.IsTrue(result.IsError == true, "Result should be an error.");
            JsonElement content = ParseContent(result);
            Assert.IsTrue(content.TryGetProperty("error", out JsonElement error), "Content must have an 'error' property.");
            Assert.AreEqual(expectedErrorType, error.GetProperty("type").GetString(),
                $"Expected error type '{expectedErrorType}'.");
            return error.TryGetProperty("message", out JsonElement msg) ? msg.GetString() ?? string.Empty : string.Empty;
        }

        /// <summary>
        /// Asserts the schema property exists with the given type.
        /// </summary>
        private static void AssertSchemaProperty(JsonElement properties, string propertyName, string expectedType)
        {
            Assert.IsTrue(properties.TryGetProperty(propertyName, out JsonElement prop),
                $"Schema must include '{propertyName}' property.");
            Assert.AreEqual(expectedType, prop.GetProperty("type").GetString(),
                $"Schema property '{propertyName}' must have type '{expectedType}'.");
        }

        /// <summary>
        /// Asserts that the given text contains all expected substrings, with per-assertion failure messages.
        /// </summary>
        private static void AssertContainsAll(string text, params (string expected, string failMessage)[] checks)
        {
            Assert.IsNotNull(text);
            foreach (var (expected, failMessage) in checks)
            {
                Assert.IsTrue(text.Contains(expected), failMessage);
            }
        }

        #endregion

        #region Reusable Execution Helpers

        /// <summary>
        /// Executes the AggregateRecordsTool with the given JSON arguments.
        /// </summary>
        private static async Task<CallToolResult> ExecuteToolAsync(IServiceProvider sp, string json)
        {
            AggregateRecordsTool tool = new();
            JsonDocument args = JsonDocument.Parse(json);
            return await tool.ExecuteAsync(args, sp, CancellationToken.None);
        }

        /// <summary>
        /// Creates a default service provider with aggregate_records enabled.
        /// </summary>
        private static IServiceProvider CreateDefaultServiceProvider()
        {
            return CreateServiceProvider(CreateConfig());
        }

        #endregion

        #region Test Infrastructure

        private static RuntimeConfig CreateConfig(bool aggregateRecordsEnabled = true, int? aggregateRecordsQueryTimeout = null)
        {
            Dictionary<string, Entity> entities = new()
            {
                ["Book"] = new Entity(
                    Source: new("books", EntitySourceType.Table, null, null),
                    GraphQL: new("Book", "Books"),
                    Fields: null,
                    Rest: new(Enabled: true),
                    Permissions: new[] { new EntityPermission(Role: "anonymous", Actions: new[] {
                        new EntityAction(Action: EntityActionOperation.Read, Fields: null, Policy: null)
                    }) },
                    Mappings: null,
                    Relationships: null,
                    Mcp: null
                )
            };

            return new RuntimeConfig(
                Schema: "test-schema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, ConnectionString: "", Options: null),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(
                        Enabled: true,
                        Path: "/mcp",
                        DmlTools: new(
                            describeEntities: true,
                            readRecords: true,
                            createRecord: true,
                            updateRecord: true,
                            deleteRecord: true,
                            executeEntity: true,
                            aggregateRecords: aggregateRecordsEnabled,
                            aggregateRecordsQueryTimeout: aggregateRecordsQueryTimeout
                        )
                    ),
                    Host: new(Cors: null, Authentication: null, Mode: HostMode.Development)
                ),
                Entities: new(entities)
            );
        }

        private static RuntimeConfig CreateConfigWithEntityDmlDisabled()
        {
            Dictionary<string, Entity> entities = new()
            {
                ["Book"] = new Entity(
                    Source: new("books", EntitySourceType.Table, null, null),
                    GraphQL: new("Book", "Books"),
                    Fields: null,
                    Rest: new(Enabled: true),
                    Permissions: new[] { new EntityPermission(Role: "anonymous", Actions: new[] {
                        new EntityAction(Action: EntityActionOperation.Read, Fields: null, Policy: null)
                    }) },
                    Mappings: null,
                    Relationships: null,
                    Mcp: new EntityMcpOptions(customToolEnabled: false, dmlToolsEnabled: false)
                )
            };

            return new RuntimeConfig(
                Schema: "test-schema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, ConnectionString: "", Options: null),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(
                        Enabled: true,
                        Path: "/mcp",
                        DmlTools: new(
                            describeEntities: true,
                            readRecords: true,
                            createRecord: true,
                            updateRecord: true,
                            deleteRecord: true,
                            executeEntity: true,
                            aggregateRecords: true
                        )
                    ),
                    Host: new(Cors: null, Authentication: null, Mode: HostMode.Development)
                ),
                Entities: new(entities)
            );
        }

        private static IServiceProvider CreateServiceProvider(RuntimeConfig config)
        {
            ServiceCollection services = new();

            RuntimeConfigProvider configProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(config);
            services.AddSingleton<RuntimeConfigProvider>(sp => configProvider);

            Mock<IAuthorizationResolver> mockAuthResolver = new();
            mockAuthResolver.Setup(x => x.IsValidRoleContext(It.IsAny<HttpContext>())).Returns(true);
            services.AddSingleton(mockAuthResolver.Object);

            Mock<HttpContext> mockHttpContext = new();
            Mock<HttpRequest> mockRequest = new();
            mockRequest.Setup(x => x.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns("anonymous");
            mockHttpContext.Setup(x => x.Request).Returns(mockRequest.Object);

            Mock<IHttpContextAccessor> mockHttpContextAccessor = new();
            mockHttpContextAccessor.Setup(x => x.HttpContext).Returns(mockHttpContext.Object);
            services.AddSingleton(mockHttpContextAccessor.Object);

            services.AddLogging();

            return services.BuildServiceProvider();
        }

        private static IServiceProvider CreateQueryExecutionServiceProvider(int queryTimeoutSeconds, Mock<IQueryExecutor> mockQueryExecutor)
        {
            RuntimeConfig config = CreateConfig(aggregateRecordsEnabled: true, aggregateRecordsQueryTimeout: queryTimeoutSeconds);
            ServiceCollection services = new();

            RuntimeConfigProvider configProvider = TestHelper.GenerateInMemoryRuntimeConfigProvider(config);
            services.AddSingleton(configProvider);

            SourceDefinition sourceDefinition = new();
            sourceDefinition.PrimaryKey.Add("id");
            sourceDefinition.Columns.Add("id", new ColumnDefinition { SystemType = typeof(int) });
            sourceDefinition.Columns.Add("price", new ColumnDefinition { SystemType = typeof(decimal) });
            DatabaseTable dbTable = new("dbo", "books") { TableDefinition = sourceDefinition };

            Mock<ISqlMetadataProvider> mockMetadataProvider = new();
            mockMetadataProvider.Setup(x => x.EntityToDatabaseObject).Returns(new Dictionary<string, DatabaseObject> { ["Book"] = dbTable });
            mockMetadataProvider.Setup(x => x.GetSourceDefinition("Book")).Returns(sourceDefinition);
            mockMetadataProvider.Setup(x => x.GetLinkingEntities()).Returns(new Dictionary<string, Entity>());
            mockMetadataProvider.Setup(x => x.GetDatabaseType()).Returns(DatabaseType.MSSQL);
            mockMetadataProvider.Setup(x => x.GetEntityName("books")).Returns("Book");
            mockMetadataProvider.Setup(x => x.GetSchemaName("Book")).Returns("dbo");
            mockMetadataProvider.Setup(x => x.GetDatabaseObjectName("Book")).Returns("books");
            mockMetadataProvider.Setup(x => x.TryGetBackingColumn("Book", "id", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? backing) => { backing = "id"; return true; });
            mockMetadataProvider.Setup(x => x.TryGetBackingColumn("Book", "price", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? backing) => { backing = "price"; return true; });
            mockMetadataProvider.Setup(x => x.TryGetExposedColumnName("Book", "id", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? exposed) => { exposed = "id"; return true; });
            mockMetadataProvider.Setup(x => x.TryGetExposedColumnName("Book", "price", out It.Ref<string?>.IsAny))
                .Returns((string _, string _, out string? exposed) => { exposed = "price"; return true; });

            Mock<IMetadataProviderFactory> mockMetadataFactory = new();
            mockMetadataFactory.Setup(x => x.GetMetadataProvider(It.IsAny<string>())).Returns(mockMetadataProvider.Object);
            services.AddSingleton(mockMetadataFactory.Object);

            IAuthorizationResolver authResolver = new AuthorizationResolver(configProvider, mockMetadataFactory.Object);
            services.AddSingleton(authResolver);

            Mock<IAuthorizationService> mockAuthorizationService = new();
            mockAuthorizationService
                .Setup(x => x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), It.IsAny<IEnumerable<IAuthorizationRequirement>>()))
                .ReturnsAsync(AuthorizationResult.Success());
            services.AddSingleton(mockAuthorizationService.Object);

            DefaultHttpContext httpContext = new();
            httpContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = AuthorizationResolver.ROLE_ANONYMOUS;
            ClaimsIdentity identity = new(
                authenticationType: "TestAuth",
                nameType: null,
                roleType: AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim(AuthenticationOptions.ROLE_CLAIM_TYPE, AuthorizationResolver.ROLE_ANONYMOUS));
            httpContext.User = new ClaimsPrincipal(identity);
            Mock<IHttpContextAccessor> mockHttpContextAccessor = new();
            mockHttpContextAccessor.Setup(x => x.HttpContext).Returns(httpContext);
            services.AddSingleton(mockHttpContextAccessor.Object);

            services.AddSingleton(new GQLFilterParser(configProvider, mockMetadataFactory.Object));

            Mock<IQueryBuilder> mockQueryBuilder = new();
            mockQueryBuilder.Setup(x => x.Build(It.IsAny<SqlQueryStructure>())).Returns("SELECT COUNT([id]) AS [count] FROM [dbo].[books]");

            Mock<IAbstractQueryManagerFactory> mockQueryManagerFactory = new();
            mockQueryManagerFactory.Setup(x => x.GetQueryBuilder(DatabaseType.MSSQL)).Returns(mockQueryBuilder.Object);
            mockQueryManagerFactory.Setup(x => x.GetQueryExecutor(DatabaseType.MSSQL)).Returns(mockQueryExecutor.Object);
            services.AddSingleton(mockQueryManagerFactory.Object);

            services.AddLogging();

            return services.BuildServiceProvider();
        }

        #endregion
    }
}
