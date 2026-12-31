// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.GraphQLFilterTests
{

    [TestClass, TestCategory(TestCategory.MYSQL)]
    public class MySqlGQLFilterTests : GraphQLFilterTestBase
    {
        protected static string DEFAULT_SCHEMA = string.Empty;

        /// <summary>
        /// Set the database engine for the tests
        /// </summary>
        [ClassInitialize]
        public static async Task Setup(TestContext context)
        {
            DatabaseEngine = TestCategory.MYSQL;
            await InitializeTestFixture();
        }

        /// <summary>
        /// Test Nested Filter for Many-One relationship.
        /// MySQL has no schemas, so the EXISTS subquery must reference the related
        /// table without a schema qualifier. Regression test for an empty schema
        /// qualifier (e.g. ``.`series`) causing an "Incorrect database name" error.
        /// </summary>
        [TestMethod]
        public async Task TestNestedFilterManyOne()
        {
            string existsPredicate = @"
                EXISTS( SELECT 1
                        FROM `series` AS `table1`
                        WHERE `table1`.`name` = 'Foundation'
                        AND `table0`.`series_id` = `table1`.`id` )";

            await TestNestedFilterManyOne(existsPredicate, roleName: "authenticated");
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterOneMany()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterManyMany()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        /// <summary>
        /// Test a field of the nested filter is null.
        /// Verifies a relationship filter with a composite key join on MySQL,
        /// where the related table is referenced without a schema qualifier.
        /// Only stock (100, 99) has a null price. The additional stocks share either just the
        /// categoryid or just the pieceid with it, so they are wrongly returned if one of the
        /// two join predicates is missing.
        /// </summary>
        [TestMethod]
        public async Task TestNestedFilterFieldIsNull()
        {
            // Seeded for this test only, since other tests rely on the stocks in the shared fixture.
            string seedStocksSql = "INSERT INTO stocks(categoryid, pieceid, categoryName) VALUES (100, 1, 'SciFi'), (1, 99, 'Tales');";
            string cleanupStocksSql = "DELETE FROM stocks WHERE (categoryid = 100 AND pieceid = 1) OR (categoryid = 1 AND pieceid = 99);";

            string existsPredicate = @"
                EXISTS( SELECT 1
                        FROM `stocks_price` AS `table1`
                        WHERE `table1`.`price` IS NULL
                        AND `table1`.`categoryid` = `table0`.`categoryid`
                        AND `table1`.`pieceid` = `table0`.`pieceid` )";

            try
            {
                await _queryExecutor.ExecuteQueryAsync<object>(
                    seedStocksSql,
                    dataSourceName: string.Empty,
                    parameters: null,
                    dataReaderHandler: null);

                await TestNestedFilterFieldIsNull(existsPredicate, roleName: "authenticated");
            }
            finally
            {
                await _queryExecutor.ExecuteQueryAsync<object>(
                    cleanupStocksSql,
                    dataSourceName: string.Empty,
                    parameters: null,
                    dataReaderHandler: null);
            }
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterWithinNestedFilter()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterWithAnd()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterWithOr()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        [Ignore]
        [TestMethod]
        public void TestNestedFilterWithOrAndIN()
        {
            throw new System.NotImplementedException("Nested Filtering for MySQL is not yet implemented.");
        }

        [TestMethod]
        public async Task TestStringFiltersEqWithMappings()
        {
            string mySqlQuery = @"
                SELECT COALESCE(JSON_ARRAYAGG(JSON_OBJECT('column1', `subq1`.`column1`, 'column2', `subq1`.`column2`)), '[]') AS `data`
                FROM
                  (SELECT `table0`.`__column1` AS `column1`,
                          `table0`.`__column2` AS `column2`
                   FROM `GQLmappings` AS `table0`
                   WHERE `table0`.`__column2` = 'Filtered Record'
                   ORDER BY `table0`.`__column1` asc
                   LIMIT 100) AS `subq1`";

            await TestStringFiltersEqWithMappings(mySqlQuery);
        }

        /// <summary>
        /// Test IN operator when mappings are configured for GraphQL entity.
        /// </summary>
        [TestMethod]
        public async Task TestStringFiltersINWithMappings()
        {
            string mySqlQuery = @"
                SELECT COALESCE(JSON_ARRAYAGG(JSON_OBJECT('column1', `subq1`.`column1`, 'column2', `subq1`.`column2`)), '[]') AS `data`
                FROM
                  (SELECT `table0`.`__column1` AS `column1`,
                          `table0`.`__column2` AS `column2`
                   FROM `GQLmappings` AS `table0`
                   WHERE `table0`.`__column2` IN ('Filtered Record')
                   ORDER BY `table0`.`__column1` asc
                   LIMIT 100) AS `subq1`";

            await TestStringFiltersINWithMappings(mySqlQuery);
        }

        /// <summary>
        /// Tests various string filters with special characters in SQL queries.
        /// </summary>
        [DataTestMethod]
        [DataRow(
            "{ title: { endsWith: \"_CONN\" } }",
            "%\\_CONN",
            DisplayName = "EndsWith: '_CONN'"
        )]
        [DataRow(
            "{ title: { contains: \"%_\" } }",
            "%\\%\\_%",
            DisplayName = "Contains: '%_'"
        )]
        [DataRow(
            "{ title: { endsWith: \"%_CONN\" } }",
            "%\\%\\_CONN",
            DisplayName = "endsWith: '%CONN'"
        )]
        [DataRow(
            "{ title: { startsWith: \"CONN%\" } }",
            "CONN\\%%",
            DisplayName = "startsWith: 'CONN%'"
        )]
        [DataRow(
            "{ title: { startsWith: \"[\" } }",
            "\\[%",
            DisplayName = "startsWith: '['"
        )]
        [DataRow(
            "{ title: { endsWith: \"]\" } }",
            "%\\]",
            DisplayName = "endsWith: ']'"
        )]
        public new async Task TestStringFiltersWithSpecialCharacters(string dynamicFilter, string dbFilterInput)
        {
            string mySqlQuery = @$"
                SELECT COALESCE(JSON_ARRAYAGG(JSON_OBJECT('title', `subq1`.`title`)), '[]') AS `data`
                FROM
                (SELECT `table0`.`title` AS `title`
                FROM `books` AS `table0`
                WHERE `table0`.`title` LIKE '{dbFilterInput}'
                ORDER BY `table0`.`title` ASC
                LIMIT 100) AS `subq1`";

            await base.TestStringFiltersWithSpecialCharacters(dynamicFilter, mySqlQuery);
        }

        /// <summary>
        /// Gets the default schema for
        /// MySql.
        /// </summary>
        /// <returns></returns>
        protected override string GetDefaultSchema()
        {
            return DEFAULT_SCHEMA;
        }

        protected override string MakeQueryOn(string table, List<string> queriedColumns, string predicate, string schema, List<string> pkColumns)
        {
            if (pkColumns == null)
            {
                pkColumns = new() { "id" };
            }

            string orderBy = string.Join(", ", pkColumns.Select(c => $"`table0`.`{c}`"));

            return @"
                SELECT COALESCE(JSON_ARRAYAGG(JSON_OBJECT(" + string.Join(", ", queriedColumns.Select(c => $"\"{c}\", {c}")) + @")), JSON_ARRAY()) AS `data`
                FROM (
                    SELECT " + string.Join(", ", queriedColumns) + @"
                    FROM `" + table + @"` AS `table0`
                    WHERE " + predicate + @"
                    ORDER BY " + orderBy + @" asc LIMIT 100
                    ) AS `subq3`
            ";
        }
    }
}
