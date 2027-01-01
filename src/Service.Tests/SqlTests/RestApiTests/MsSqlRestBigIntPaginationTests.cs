// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.RestApiTests
{
    /// <summary>
    /// Regression tests for REST pagination when the primary key is a BIGINT above IEEE-754
    /// integer precision (2^53). Exercises the full nextLink / $after round-trip, not only
    /// cursor construction.
    /// </summary>
    [TestClass, TestCategory(TestCategory.MSSQL)]
    public class MsSqlRestBigIntPaginationTests : SqlTestBase
    {
        private const string BIGINT_PAGINATION_REST_PATH = "api/BigIntPagination";

        /// <summary>2^53 + 1 — not every adjacent integer is representable exactly as a double.</summary>
        private const long FIRST_ROW_ID = 9007199254740993L;

        /// <summary>Successor row returned after following the page-1 nextLink.</summary>
        private const long SECOND_ROW_ID = 9007199254740994L;

        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.MSSQL;
            await InitializeTestFixture();
        }

        /// <summary>
        /// GET /api/BigIntPagination?$first=1&amp;$orderby=id — follow REST nextLink for a BIGINT
        /// primary key above 2^53 and assert the exact next row (not a rounded double).
        /// </summary>
        [TestMethod]
        public async Task FindWithFirstThenAfterPagination_PreservesBigIntPrimaryKey()
        {
            HttpResponseMessage firstPageResponse = await HttpClient.GetAsync(
                $"{BIGINT_PAGINATION_REST_PATH}?$first=1&$orderby=id");
            Assert.AreEqual(HttpStatusCode.OK, firstPageResponse.StatusCode);

            JsonElement firstPageRoot = JsonDocument.Parse(
                await firstPageResponse.Content.ReadAsStringAsync()).RootElement;
            JsonElement firstPageRows = firstPageRoot.GetProperty("value");
            Assert.AreEqual(1, firstPageRows.GetArrayLength());
            Assert.AreEqual(FIRST_ROW_ID, firstPageRows[0].GetProperty("id").GetInt64());

            Assert.IsTrue(firstPageRoot.TryGetProperty("nextLink", out JsonElement nextLinkElement),
                "Expected a nextLink on the first page.");
            string afterToken = ExtractAfterToken(nextLinkElement.GetString());
            Assert.IsFalse(string.IsNullOrEmpty(afterToken),
                "Expected a non-empty $after token in the nextLink.");

            HttpResponseMessage secondPageResponse = await HttpClient.GetAsync(
                $"{BIGINT_PAGINATION_REST_PATH}?$first=1&$orderby=id&$after={afterToken}");
            Assert.AreEqual(HttpStatusCode.OK, secondPageResponse.StatusCode,
                "Expected the request using the $after token from nextLink to succeed.");

            JsonElement secondPageRoot = JsonDocument.Parse(
                await secondPageResponse.Content.ReadAsStringAsync()).RootElement;
            JsonElement secondPageRows = secondPageRoot.GetProperty("value");
            Assert.AreEqual(1, secondPageRows.GetArrayLength());
            Assert.AreEqual(SECOND_ROW_ID, secondPageRows[0].GetProperty("id").GetInt64(),
                "Second page must return the exact successor BIGINT row, not a double-rounded id.");
        }

        private static string ExtractAfterToken(string nextLink)
        {
            if (string.IsNullOrEmpty(nextLink))
            {
                return string.Empty;
            }

            const string afterParam = "$after=";
            int afterIndex = nextLink.IndexOf(afterParam, StringComparison.Ordinal);
            if (afterIndex < 0)
            {
                return string.Empty;
            }

            string afterToken = nextLink.Substring(afterIndex + afterParam.Length);
            int ampersandIndex = afterToken.IndexOf('&');
            return ampersandIndex >= 0 ? afterToken.Substring(0, ampersandIndex) : afterToken;
        }
    }
}
