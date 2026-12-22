// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests
{
    /// <summary>
    /// Validates that MySQL tables with unsigned integer columns, including an unsigned AUTO_INCREMENT primary key,
    /// can be read, filtered and written over the whole range of each type.
    /// BIT columns are covered as well because the MySQL driver reports them as UInt64.
    /// </summary>
    [TestClass, TestCategory(TestCategory.MYSQL)]
    public class MySqlUnsignedIntegerTypesTests : SqlTestBase
    {
        private const string ENTITY_NAME = "UnsignedType";
        private const string FIELDS = "id smallint_col mediumint_col int_col bigint_col bit_col";
        private const string MIN_VALUES = @"""smallint_col"":0,""mediumint_col"":0,""int_col"":0,""bigint_col"":0,""bit_col"":0";
        private const string MAX_VALUES = @"""smallint_col"":65535,""mediumint_col"":16777215,""int_col"":4294967295,""bigint_col"":18446744073709551615,""bit_col"":255";

        private static readonly string _resetTableQuery = @"
            DROP TABLE IF EXISTS unsigned_type_table;
            CREATE TABLE unsigned_type_table(
                id int unsigned AUTO_INCREMENT PRIMARY KEY,
                smallint_col smallint unsigned,
                mediumint_col mediumint unsigned,
                int_col int unsigned,
                bigint_col bigint unsigned,
                bit_col bit(8)
            );
            INSERT INTO unsigned_type_table VALUES
                (1, 0, 0, 0, 0, 0),
                (2, 65535, 16777215, 4294967295, 18446744073709551615, 255),
                (3, NULL, NULL, NULL, NULL, NULL);";

        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.MYSQL;
            await InitializeTestFixture(
                customQueries: new List<string> { _resetTableQuery },
                customEntities: new List<string[]> { new[] { ENTITY_NAME, "unsigned_type_table" } });
        }

        [TestInitialize]
        public async Task ResetTableAsync()
        {
            await ExecuteSqlAsync(_resetTableQuery);
        }

        [ClassCleanup]
        public static async Task CleanupAsync()
        {
            await ExecuteSqlAsync("DROP TABLE IF EXISTS unsigned_type_table;");
        }

        [DataTestMethod]
        [DataRow("/id/1", "{\"id\":1," + MIN_VALUES + "}", DisplayName = "Lowest values")]
        [DataRow("/id/2", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Highest values")]
        [DataRow("?$filter=smallint_col eq 65535", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on smallint unsigned")]
        [DataRow("?$filter=mediumint_col eq 16777215", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on mediumint unsigned")]
        [DataRow("?$filter=int_col eq 4294967295", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on int unsigned")]
        [DataRow("?$filter=bigint_col eq 18446744073709551615", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on bigint unsigned")]
        [DataRow("?$filter=bigint_col gt 9223372036854775807", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on bigint unsigned above the signed range")]
        [DataRow("?$filter=bit_col eq 255", "{\"id\":2," + MAX_VALUES + "}", DisplayName = "Filter on bit")]
        [DataRow("?$filter=bigint_col eq 0", "{\"id\":1," + MIN_VALUES + "}", DisplayName = "Filter on bigint unsigned with a small value")]
        public async Task RestFind_ReturnsExpectedRow(string path, string expected)
        {
            HttpResponseMessage response = await HttpClient.GetAsync($"api/{ENTITY_NAME}{path}");

            await AssertRestResponseAsync(response, HttpStatusCode.OK, expected);
        }

        [TestMethod]
        public async Task RestFind_PaginatesOnUnsignedOrderByColumn()
        {
            HttpResponseMessage response = await HttpClient.GetAsync($"api/{ENTITY_NAME}?$orderby=int_col desc&$first=1");
            string firstPage = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, firstPage);
            JsonElement root = JsonDocument.Parse(firstPage).RootElement;
            SqlTestHelper.PerformTestEqualJsonStrings("{\"id\":2," + MAX_VALUES + "}", root.GetProperty("value")[0].GetRawText());

            response = await HttpClient.GetAsync(root.GetProperty("nextLink").GetString());

            await AssertRestResponseAsync(response, HttpStatusCode.OK, "{\"id\":1," + MIN_VALUES + "}");
        }

        [TestMethod]
        public async Task RestInsert_GeneratesUnsignedPrimaryKey()
        {
            HttpResponseMessage response = await SendAsync(HttpMethod.Post, string.Empty, "{" + MAX_VALUES + "}");

            await AssertRestResponseAsync(response, HttpStatusCode.Created, "{\"id\":4," + MAX_VALUES + "}");
        }

        [DataTestMethod]
        [DataRow("PATCH")]
        [DataRow("PUT")]
        public async Task RestUpdate_ReturnsUpdatedRow(string method)
        {
            HttpResponseMessage response = await SendAsync(new HttpMethod(method), "/id/1", "{" + MAX_VALUES + "}");

            await AssertRestResponseAsync(response, HttpStatusCode.OK, "{\"id\":1," + MAX_VALUES + "}");
        }

        [DataTestMethod]
        [DataRow("smallint_col", "-1")]
        [DataRow("smallint_col", "65536")]
        [DataRow("int_col", "-1")]
        [DataRow("int_col", "4294967296")]
        [DataRow("bigint_col", "-1")]
        [DataRow("bigint_col", "18446744073709551616")]
        public async Task RestInsert_OutOfRangeValue_ReturnsBadRequest(string column, string value)
        {
            HttpResponseMessage response = await SendAsync(HttpMethod.Post, string.Empty, $"{{\"{column}\":{value}}}");

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        [DataTestMethod]
        [DataRow("smallint_col", "65535")]
        [DataRow("mediumint_col", "16777215")]
        [DataRow("int_col", "4294967295")]
        [DataRow("bigint_col", "18446744073709551615")]
        [DataRow("bit_col", "255")]
        public async Task GraphQLQuery_FiltersOnUnsignedColumn(string column, string value)
        {
            string query = $"{{ unsignedTypes(filter: {{ {column}: {{ eq: {value} }} }}) {{ items {{ {FIELDS} }} }} }}";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "unsignedTypes", isAuthenticated: true);

            SqlTestHelper.PerformTestEqualJsonStrings("{\"items\":[{\"id\":2," + MAX_VALUES + "}]}", result.GetRawText());
        }

        [TestMethod]
        public async Task GraphQLMutations_WriteUnsignedColumns()
        {
            const string ITEM = "{ smallint_col: 65535, mediumint_col: 16777215, int_col: 4294967295, bigint_col: 18446744073709551615, bit_col: 255 }";

            JsonElement created = await ExecuteGraphQLRequestAsync(
                $"mutation {{ createUnsignedType(item: {ITEM}) {{ {FIELDS} }} }}", "createUnsignedType", isAuthenticated: true);
            SqlTestHelper.PerformTestEqualJsonStrings("{\"id\":4," + MAX_VALUES + "}", created.GetRawText());

            JsonElement updated = await ExecuteGraphQLRequestAsync(
                $"mutation {{ updateUnsignedType(id: 1, item: {ITEM}) {{ {FIELDS} }} }}", "updateUnsignedType", isAuthenticated: true);
            SqlTestHelper.PerformTestEqualJsonStrings("{\"id\":1," + MAX_VALUES + "}", updated.GetRawText());
        }

        private static async Task ExecuteSqlAsync(string query)
        {
            await _queryExecutor.ExecuteQueryAsync<object>(query, dataSourceName: string.Empty, parameters: null, dataReaderHandler: null);
        }

        private static async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string body)
        {
            using HttpRequestMessage request = new(method, $"api/{ENTITY_NAME}{path}")
            {
                Content = JsonContent.Create(JsonDocument.Parse(body).RootElement)
            };
            return await HttpClient.SendAsync(request);
        }

        private static async Task AssertRestResponseAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedRow)
        {
            string body = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(expectedStatus, response.StatusCode, body);

            JsonElement rows = JsonDocument.Parse(body).RootElement.GetProperty("value");
            Assert.AreEqual(1, rows.GetArrayLength(), body);
            SqlTestHelper.PerformTestEqualJsonStrings(expectedRow, rows[0].GetRawText());
        }
    }
}
