// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using Azure.DataApiBuilder.Service.Tests.Configuration;
using Microsoft.AspNetCore.TestHost;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.GraphQLQueryTests
{

    [TestClass, TestCategory(TestCategory.POSTGRESQL)]
    public class PostgreSqlGraphQLQueryTests : GraphQLQueryTestBase
    {
        /// <summary>
        /// Set the database engine for the tests
        /// </summary>
        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.POSTGRESQL;
            await InitializeTestFixture();
        }

        #region Tests
        [TestMethod]
        public async Task MultipleResultQuery()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id asc LIMIT 100) as table0";
            await MultipleResultQuery(postgresQuery);
        }

        [TestMethod]
        public async Task MultipleResultQueryWithMappings()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT __column1 AS column1, __column2 AS column2 FROM GQLMappings ORDER BY __column1 asc LIMIT 100) as table0";
            await MultipleResultQueryWithMappings(postgresQuery);
        }

        /// <summary>
        /// Gets array of results for querying a table containing computed columns.
        /// </summary>
        /// <check>rows from sales table</check>
        [TestMethod]
        public async Task MultipleResultQueryContainingComputedColumns()
        {
            string postgresQuery = @"SELECT json_agg(to_jsonb(table0)) FROM
                (SELECT
                    id,
                    item_name,
                    subtotal,
                    tax,
                    total
                FROM sales ORDER BY id asc LIMIT 100) as table0";
            await MultipleResultQueryContainingComputedColumns(postgresQuery);
        }

        [TestMethod]
        public async Task MultipleResultQueryWithVariables()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id asc LIMIT 100) as table0";
            await MultipleResultQueryWithVariables(postgresQuery);
        }

        /// <summary>
        /// Tests In operator using query variables
        /// </summary>
        [TestMethod]
        public async Task InQueryWithVariables()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books WHERE id IN (1,2) ORDER BY id asc LIMIT 100) as table0";
            await InQueryWithVariables(postgresQuery);
        }

        /// <summary>
        /// Tests In operator with null's and empty values
        /// <checks>Runs an mssql query and then validates that the result from the dwsql query graphql call matches the mssql query result.</checks>
        /// </summary>
        [TestMethod]
        public async Task InQueryWithNullAndEmptyvalues()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT string_types FROM type_table where string_types IN ('lksa;jdflasdf;alsdflksdfkldj', '', NULL)) as table0";
            await InQueryWithNullAndEmptyvalues(postgresQuery);
        }

        /// <summary>
        /// Test One-To-One relationship both directions
        /// (book -> website placement, website placememnt -> book)
        /// <summary>
        [TestMethod]
        public async Task OneToOneJoinQuery()
        {
            string postgresQuery = @"
SELECT COALESCE(jsonb_agg(to_jsonb(""subq7"")), '[]') AS ""data""
FROM
    (SELECT ""table0"".""id"" AS ""id"",
            ""table0"".""title"" AS ""title"",
            ""table1_subq"".""data"" AS ""websiteplacement""
     FROM ""public"".""books"" AS ""table0""
     LEFT OUTER JOIN LATERAL
         (SELECT to_jsonb(""subq6"") AS ""data""
          FROM
              (SELECT ""table1"".""price"" AS ""price""
               FROM ""public"".""book_website_placements"" AS ""table1""
               WHERE ""table1"".""book_id"" = ""table0"".""id""
               ORDER BY ""table1"".""id"" ASC
               LIMIT 1) AS ""subq6"") AS ""table1_subq"" ON TRUE
     WHERE 1 = 1
     ORDER BY ""table0"".""id"" ASC
     LIMIT 100) AS ""subq7""
            ";

            await OneToOneJoinQuery(postgresQuery);
        }

        /// <summary>
        /// Test IN operator in One-To-One relationship both directions
        /// (book -> website placement, website placememnt -> book)
        /// <summary>
        [TestMethod]
        public async Task InFilterOneToOneJoinQuery()
        {
            string postgresQuery = @"
SELECT COALESCE(jsonb_agg(to_jsonb(""subq7"")), '[]') AS ""data""
FROM
    (SELECT ""table0"".""id"" AS ""id"",
            ""table0"".""title"" AS ""title"",
            ""table1_subq"".""data"" AS ""websiteplacement""
     FROM ""public"".""books"" AS ""table0""
     LEFT OUTER JOIN LATERAL
         (SELECT to_jsonb(""subq6"") AS ""data""
          FROM
              (SELECT ""table1"".""price"" AS ""price"", ""table1"".""book_id"" AS ""book_id""
               FROM ""public"".""book_website_placements"" AS ""table1""
               WHERE ""table1"".""book_id"" = ""table0"".""id""
               ORDER BY ""table1"".""id"" ASC
               LIMIT 1) AS ""subq6"") AS ""table1_subq"" ON TRUE
     WHERE (
        ""table0"".""title"" IN ('Awesome book', 'Also Awesome book')
        AND EXISTS (
            SELECT 1
            FROM ""public"".""book_website_placements"" AS ""table6""
            WHERE ""table6"".""book_id"" IN (1, 2)
                AND ""table6"".""book_id"" = ""table0"".""id""
                AND ""table0"".""id"" = ""table6"".""book_id""
        )
    )
     ORDER BY ""table0"".""id"" DESC
     LIMIT 100) AS ""subq7""
            ";

            await InFilterOneToOneJoinQuery(postgresQuery);
        }

        /// <summary>
        /// Test query on One-To-One relationship when the fields defining
        /// the relationship in the entity include fields that are mapped in
        /// that same entity.
        /// <summary>
        [TestMethod]
        public async Task OneToOneJoinQueryWithMappedFieldNamesInRelationship()
        {
            string postgresQuery = @"
SELECT COALESCE(jsonb_agg(to_jsonb(""subq7"")), '[]') AS ""data""
FROM
    (SELECT ""table0"".""species"" AS ""fancyName"",
            ""table1_subq"".""data"" AS ""fungus""
     FROM ""public"".""trees"" AS ""table0""
     LEFT OUTER JOIN LATERAL
         (SELECT to_jsonb(""subq6"") AS ""data""
          FROM
              (SELECT ""table1"".""habitat"" AS ""habitat""
               FROM ""public"".""fungi"" AS ""table1""
               WHERE ""table1"".""habitat"" = ""table0"".""species""
               ORDER BY ""table1"".""habitat"" ASC
               LIMIT 1) AS ""subq6"") AS ""table1_subq"" ON TRUE
     WHERE 1 = 1
     LIMIT 100) AS ""subq7""
            ";

            await OneToOneJoinQueryWithMappedFieldNamesInRelationship(postgresQuery);
        }

        [TestMethod]
        public async Task QueryWithSingleColumnPrimaryKey()
        {
            string postgresQuery = @"
                SELECT to_jsonb(subq) AS data
                FROM (
                    SELECT table0.title AS title
                    FROM books AS table0
                    WHERE id = 2
                    ORDER BY id asc
                    LIMIT 1
                ) AS subq
            ";

            await QueryWithSingleColumnPrimaryKey(postgresQuery);
        }

        [TestMethod]
        public async Task QueryWithSingleColumnPrimaryKeyAndMappings()
        {
            string postgresQuery = @"
                SELECT to_jsonb(subq) AS data
                FROM (
                    SELECT table0.__column1 AS column1
                    FROM GQLMappings AS table0
                    WHERE __column1 = 1
                    ORDER BY __column1 asc
                    LIMIT 1
                ) AS subq
            ";

            await QueryWithSingleColumnPrimaryKeyAndMappings(postgresQuery);
        }

        [TestMethod]
        public async Task QueryWithMultipleColumnPrimaryKey()
        {
            string postgresQuery = @"
                SELECT to_jsonb(subq) AS data
                FROM (
                    SELECT table0.content AS content
                    FROM reviews AS table0
                    WHERE id = 568 AND book_id = 1
                    ORDER BY id asc, book_id asc
                    LIMIT 1
                ) AS subq
            ";

            await QueryWithMultipleColumnPrimaryKey(postgresQuery);
        }

        [TestMethod]
        public async Task QueryWithNullableForeignKey()
        {
            string postgresQuery = @"
            SELECT to_jsonb(subq7) AS data
            FROM
              (SELECT table0.title AS title,
                      table1_subq.data AS myseries
               FROM public.comics AS table0
               LEFT OUTER JOIN LATERAL
                 (SELECT to_jsonb(subq6) AS data
                  FROM
                    (SELECT table1.name AS name
                     FROM public.series AS table1
                     WHERE table0.series_id = table1.id
                     ORDER BY table1.id ASC
                     LIMIT 1) AS subq6) AS table1_subq ON TRUE
               WHERE table0.id = 1
               ORDER BY table0.id ASC
               LIMIT 1) AS subq7";

            await QueryWithNullableForeignKey(postgresQuery);
        }

        /// <summary>
        /// Get all instances of a type with nullable interger fields
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableIntFields()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title, \"issue_number\" FROM foo.magazines ORDER BY id asc LIMIT 100) as table0";
            await TestQueryingTypeWithNullableIntFields(postgresQuery);

        }

        /// <summary>
        /// Get all instances of a type with nullable string fields
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableStringFields()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, username FROM website_users ORDER BY id asc LIMIT 100) as table0";
            await TestQueryingTypeWithNullableStringFields(postgresQuery);
        }

        /// <summary>
        /// Test where data in the db has a nullable datetime field. The query should successfully return the date in the published_date field if present, else return null.
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableDateTimeFields()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT datetime_types FROM type_table ORDER BY id asc LIMIT 100) as table0";
            await TestQueryingTypeWithNullableDateTimeFields(postgresQuery);
        }

        /// <summary>
        /// Test to check graphQL support for aliases(arbitrarily set by user while making request).
        /// book_id and book_title are aliases used for corresponding query fields.
        /// The response for the query will contain the alias instead of raw db field.
        /// </summary>
        [TestMethod]
        public async Task TestAliasSupportForGraphQLQueryFields()
        {
            string postgresQuery = @"
SELECT
  json_agg(to_jsonb(table0))
FROM
  (
    SELECT
      id as book_id,
      title as book_title
    FROM
      books
    ORDER BY
      id asc
    LIMIT 2
  ) as table0";
            await TestAliasSupportForGraphQLQueryFields(postgresQuery);
        }

        /// <summary>
        /// Test to check graphQL support for aliases(arbitrarily set by user while making request).
        /// book_id is an alias, while title is the raw db field.
        /// The response for the query will use the alias where it is provided in the query.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMixOfRawDbFieldFieldAndAlias()
        {
            string postgresQuery = @"
                SELECT
                  json_agg(to_jsonb(table0))
                FROM
                  (
                    SELECT
                      id as book_id,
                      title as title
                    FROM
                      books
                    ORDER BY
                      id asc
                    LIMIT
                      2
                  ) as table0";
            await TestSupportForMixOfRawDbFieldFieldAndAlias(postgresQuery);
        }

        /// <summary>
        /// Tests orderBy on a list query
        /// </summary>
        [TestMethod]
        public async Task TestOrderByInListQuery()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY title DESC, id ASC LIMIT 100) as table0";
            await TestOrderByInListQuery(postgresQuery);
        }

        /// <summary>
        /// Use multiple order options and order an entity with a composite pk
        /// </summary>
        [TestMethod]
        public async Task TestOrderByInListQueryOnCompPkType()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, content FROM reviews ORDER BY content ASC, id DESC, book_id ASC LIMIT 100) as table0";
            await TestOrderByInListQueryOnCompPkType(postgresQuery);
        }

        /// <summary>
        /// Tests null fields in orderBy are ignored
        /// meaning that null pk columns are included in the ORDER BY clause
        /// as ASC by default while null non-pk columns are completely ignored
        /// </summary>
        [TestMethod]
        public async Task TestNullFieldsInOrderByAreIgnored()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY title DESC, id ASC LIMIT 100) as table0";
            await TestNullFieldsInOrderByAreIgnored(postgresQuery);
        }

        /// <summary>
        /// Tests that an orderBy with only null fields results in default pk sorting
        /// </summary>
        [TestMethod]
        public async Task TestOrderByWithOnlyNullFieldsDefaultsToPkSorting()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id ASC LIMIT 100) as table0";
            await TestOrderByWithOnlyNullFieldsDefaultsToPkSorting(postgresQuery);
        }

        [TestMethod]
        public async Task TestSettingOrderByOrderUsingVariable()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id DESC LIMIT 4) as table0";
            await TestSettingOrderByOrderUsingVariable(postgresQuery);
        }

        [TestMethod]
        public async Task TestSettingComplexArgumentUsingVariables()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id ASC LIMIT 100) as table0";
            await base.TestSettingComplexArgumentUsingVariables(postgresQuery);
        }

        [TestMethod]
        public async Task TestQueryWithExplicitlyNullArguments()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books ORDER BY id asc LIMIT 100) as table0";
            await TestQueryWithExplicitlyNullArguments(postgresQuery);
        }

        [TestMethod]
        public async Task TestQueryOnBasicView()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, title FROM books_view_all ORDER BY id ASC LIMIT 5) as table0";
            await base.TestQueryOnBasicView(postgresQuery);
        }

        [TestMethod]
        public async Task TestQueryOnCompositeView()
        {
            string postgresQuery = $"SELECT json_agg(to_jsonb(table0)) FROM (SELECT id, name FROM books_publishers_view_composite ORDER BY id ASC LIMIT 5) as table0";
            await base.TestQueryOnCompositeView(postgresQuery);
        }

        /// <inheritdoc />
        [DataTestMethod]
        [DataRow(null, null, 1113, "Real Madrid", DisplayName = "No Overriding of existing relationship fields in DB.")]
        [DataRow(new string[] { "new_club_id" }, new string[] { "id" }, 1111, "Manchester United", DisplayName = "Overriding existing relationship fields in DB.")]
        public async Task TestConfigTakesPrecedenceForRelationshipFieldsOverDB(
            string[] sourceFields,
            string[] targetFields,
            int club_id,
            string club_name)
        {
            await TestConfigTakesPrecedenceForRelationshipFieldsOverDB(
                sourceFields,
                targetFields,
                club_id,
                club_name,
                DatabaseType.PostgreSQL,
                TestCategory.POSTGRESQL);
        }

        /// <summary>
        /// Regression test for sibling relationships selected under a _by_pk query when every entity
        /// only grants a non-anonymous role. Such entities get an @authorize directive, so their fields
        /// go through the authorization middleware and the sibling relationships resolve in a different
        /// order than with anonymous access. Each relationship must still read its own pagination
        /// metadata, so that the nested connections are created and the response has no errors.
        /// </summary>
        [TestMethod]
        public async Task TestSiblingRelationshipsInPkQueryWithNonAnonymousRole()
        {
            RuntimeConfig configuration = SqlTestHelper.InitBasicRuntimeConfigWithNoEntity(DatabaseType.PostgreSQL, TestCategory.POSTGRESQL);
            EntityPermission[] permissions = new[] { ConfigurationTests.GetMinimalPermissionConfig(AuthorizationResolver.ROLE_AUTHENTICATED) };

            Entity bookEntity = new(
                Source: new("books", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("book", "books"),
                Permissions: permissions,
                Relationships: new Dictionary<string, EntityRelationship>()
                {
                    { "authors", new(
                        Cardinality: Cardinality.Many,
                        TargetEntity: "Author",
                        SourceFields: new string[] { "id" },
                        TargetFields: new string[] { "id" },
                        LinkingObject: "book_author_link",
                        LinkingSourceFields: new string[] { "book_id" },
                        LinkingTargetFields: new string[] { "author_id" }) },
                    { "reviews", new(
                        Cardinality: Cardinality.Many,
                        TargetEntity: "Review",
                        SourceFields: null,
                        TargetFields: null,
                        LinkingObject: null,
                        LinkingSourceFields: null,
                        LinkingTargetFields: null) }
                },
                Mappings: null);

            Entity authorEntity = new(
                Source: new("authors", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("author", "authors"),
                Permissions: permissions,
                Relationships: new Dictionary<string, EntityRelationship>()
                {
                    { "books", new(
                        Cardinality: Cardinality.Many,
                        TargetEntity: "Book",
                        SourceFields: new string[] { "id" },
                        TargetFields: new string[] { "id" },
                        LinkingObject: "book_author_link",
                        LinkingSourceFields: new string[] { "author_id" },
                        LinkingTargetFields: new string[] { "book_id" }) }
                },
                Mappings: null);

            Entity reviewEntity = new(
                Source: new("reviews", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("review", "reviews"),
                Permissions: permissions,
                Relationships: null,
                Mappings: null);

            RuntimeConfig updatedConfig = configuration
                with
            {
                Entities = new(new Dictionary<string, Entity>()
                {
                    { "Book", bookEntity },
                    { "Author", authorEntity },
                    { "Review", reviewEntity }
                })
            };

            const string CUSTOM_CONFIG = "custom-config.json";
            File.WriteAllText(CUSTOM_CONFIG, updatedConfig.ToJson());

            string[] args = new[]
            {
                $"--ConfigFileName={CUSTOM_CONFIG}"
            };

            using (TestServer server = new(Program.CreateWebHostBuilder(args)))
            using (HttpClient client = server.CreateClient())
            {
                // The nested authors chain is selected before its reviews sibling, so the fields
                // below authors resolve after reviews has stored its own pagination metadata.
                string query = @"{
                    book_by_pk(id: 1) {
                        id
                        authors {
                            items {
                                id
                                books {
                                    items {
                                        id
                                    }
                                }
                            }
                        }
                        reviews {
                            items {
                                id
                            }
                        }
                    }
                }";

                HttpRequestMessage graphQLRequest = new(HttpMethod.Post, "/graphql")
                {
                    Content = JsonContent.Create(new { query })
                };
                graphQLRequest.Headers.Add(AuthenticationOptions.CLIENT_PRINCIPAL_HEADER, AuthTestHelper.CreateAppServiceEasyAuthToken());
                graphQLRequest.Headers.Add(AuthorizationResolver.CLIENT_ROLE_HEADER, AuthorizationResolver.ROLE_AUTHENTICATED);

                HttpResponseMessage graphQLResponse = await client.SendAsync(graphQLRequest);
                Assert.AreEqual(HttpStatusCode.OK, graphQLResponse.StatusCode);

                string body = await graphQLResponse.Content.ReadAsStringAsync();
                JsonElement graphQLResult = JsonSerializer.Deserialize<JsonElement>(body);
                Assert.IsFalse(graphQLResult.TryGetProperty("errors", out JsonElement errors), $"Unexpected GraphQL errors: {errors}");

                string expected = @"{
                    ""id"": 1,
                    ""authors"": {
                        ""items"": [
                            {
                                ""id"": 123,
                                ""books"": {
                                    ""items"": [ { ""id"": 1 }, { ""id"": 3 }, { ""id"": 4 } ]
                                }
                            }
                        ]
                    },
                    ""reviews"": {
                        ""items"": [ { ""id"": 567 }, { ""id"": 568 }, { ""id"": 569 } ]
                    }
                }";

                SqlTestHelper.PerformTestEqualJsonStrings(expected, graphQLResult.GetProperty("data").GetProperty("book_by_pk").ToString());
            }
        }

        /// <summary>
        /// Test to check GraphQL support for aggregations with aliases.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForAggregationsWithAliases()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        MAX(categoryid) AS max,
                        MAX(price) AS max_price,
                        MIN(price) AS min_price,
                        AVG(price) AS avg_price,
                        SUM(price) AS sum_price
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForAggregationsWithAliases(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for aggregations with aliases and groupby.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// Note: an explicit ORDER BY categoryid is required here because DAB's actual generated query selects
        /// categoryid as an extra column, which changes Postgres's query plan (and therefore GROUP BY row order)
        /// compared to a query that only selects the aggregates.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByAggregationsWithAliases()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        MAX(categoryid) AS max,
                        MAX(price) AS max_price,
                        MIN(price) AS min_price,
                        AVG(price) AS avg_price,
                        SUM(price) AS sum_price,
                        COUNT(categoryid) AS count
                    FROM stocks_price
                    GROUP BY categoryid
                    ORDER BY categoryid
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForGroupByAggregationsWithAliases(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for min aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMinAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        MIN(price) AS min_price
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForMinAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for Max aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMaxAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        MAX(price) AS max_price
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForMaxAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for avg aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForAvgAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        AVG(price) AS avg_price
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForAvgAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for sum aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForSumAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        SUM(price) AS sum_price
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForSumAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForCountAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        COUNT(categoryid) AS count_categoryid
                    FROM stocks_price
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForCountAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for having filter.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForHavingAggregation()
        {
            // HAVING may exclude the only row; json_agg over zero rows returns NULL, not [].
            string postgresQuery = @"
                SELECT COALESCE(json_agg(to_jsonb(table0)), '[]') FROM (
                    SELECT
                        MAX(id) AS max
                    FROM publishers
                    HAVING MAX(id) > 2346
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForHavingAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByHavingAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        SUM(price) AS sum_price
                    FROM stocks_price
                    GROUP BY categoryid, pieceid
                    HAVING SUM(price) > 50
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForGroupByHavingAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByHavingFieldsAggregation()
        {
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        categoryid,
                        pieceid,
                        SUM(price) AS sum_price,
                        COUNT(pieceid) AS count_piece
                    FROM stocks_price
                    GROUP BY categoryid, pieceid
                    HAVING SUM(price) > 50 AND COUNT(pieceid) <= 100
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForGroupByHavingFieldsAggregation(postgresQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByNoAggregation()
        {
            // ORDER BY makes explicit the row order that groupBy defaults to (declared groupBy field order) absent an orderBy argument.
            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        categoryid,
                        pieceid
                    FROM stocks_price
                    GROUP BY categoryid, pieceid
                    ORDER BY categoryid, pieceid
                ) AS table0";

            // Execute the test for the SQL query
            await TestSupportForGroupByNoAggregation(postgresQuery);
        }

        /// <summary>
        /// Tests groupBy with aggregations on a mapped column.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByAggregationWithMappedColumns()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: ASC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
                aggregations {
                    max_column1: max(field: column1)
                    count_column1: count(field: column1)
                }
            }
        }
    }";

            string postgresQuery = @"
                SELECT json_agg(to_jsonb(table0)) FROM (
                    SELECT
                        __column1 AS column1,
                        MAX(__column1) AS max_column1,
                        COUNT(__column1) AS count_column1
                    FROM GQLmappings
                    GROUP BY __column1
                    ORDER BY __column1
                ) AS table0";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            JsonElement groupByArray = actual.GetProperty(QueryBuilder.GROUP_BY_FIELD_NAME);

            string expected = await GetDatabaseResultAsync(postgresQuery);
            using JsonDocument expectedDocument = JsonDocument.Parse(expected);
            SqlTestHelper.AssertNumericAggregations(groupByArray, expectedDocument.RootElement);
        }

        /// <summary>
        /// Tests aggregations over a mapped column without grouped fields.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForAggregationWithMappedColumnReturnsExpectedValues()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings {
            groupBy {
                aggregations {
                    max_column1: max(field: column1)
                    min_column1: min(field: column1)
                    sum_column1: sum(field: column1)
                    count_column1: count(field: column1)
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    {
                        ""aggregations"": {
                            ""max_column1"": 5,
                            ""min_column1"": 1,
                            ""sum_column1"": 13,
                            ""count_column1"": 4
                        }
                    }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests selecting only a mapped field from groupBy.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByFieldsOnlyWithMappedColumnReturnsExpectedValues()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: ASC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    { ""fields"": { ""column1"": 1 } },
                    { ""fields"": { ""column1"": 3 } },
                    { ""fields"": { ""column1"": 4 } },
                    { ""fields"": { ""column1"": 5 } }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests grouped fields and aggregations over the same mapped column.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByFieldsAndAggregationWithMappedColumnReturnsExpectedValues()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: ASC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
                aggregations {
                    count_column1: count(field: column1)
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    { ""fields"": { ""column1"": 1 }, ""aggregations"": { ""count_column1"": 1 } },
                    { ""fields"": { ""column1"": 3 }, ""aggregations"": { ""count_column1"": 1 } },
                    { ""fields"": { ""column1"": 4 }, ""aggregations"": { ""count_column1"": 1 } },
                    { ""fields"": { ""column1"": 5 }, ""aggregations"": { ""count_column1"": 1 } }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests orderBy on a mapped column in a groupBy query.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByWithOrderByOnMappedColumn()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: DESC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    { ""fields"": { ""column1"": 5 } },
                    { ""fields"": { ""column1"": 4 } },
                    { ""fields"": { ""column1"": 3 } },
                    { ""fields"": { ""column1"": 1 } }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests a HAVING filter on an aggregation over a mapped column.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByHavingAggregationOnMappedColumn()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: ASC }) {
            groupBy(fields: [column1]) {
                aggregations {
                    max_column1: max(field: column1, having: { gt: 3 })
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    { ""aggregations"": { ""max_column1"": 4 } },
                    { ""aggregations"": { ""max_column1"": 5 } }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests grouped fields, aggregations, and HAVING over a mapped column.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByFieldsAggregationsAndHavingOnMappedColumn()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: ASC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
                aggregations {
                    max_column1: max(field: column1, having: { gt: 3 })
                    count_column1: count(field: column1)
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    {
                        ""fields"": { ""column1"": 4 },
                        ""aggregations"": { ""max_column1"": 4, ""count_column1"": 1 }
                    },
                    {
                        ""fields"": { ""column1"": 5 },
                        ""aggregations"": { ""max_column1"": 5, ""count_column1"": 1 }
                    }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        /// <summary>
        /// Tests fields, aggregations, HAVING, and orderBy together over a mapped column.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByWithFieldsAggregationsHavingAndOrderByOnMappedColumn()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings(orderBy: { column1: DESC }) {
            groupBy(fields: [column1]) {
                fields {
                    column1
                }
                aggregations {
                    max_column1: max(field: column1, having: { gt: 3 })
                    min_column1: min(field: column1)
                    count_column1: count(field: column1)
                }
            }
        }
    }";

            string expected = @"
            {
                ""groupBy"": [
                    {
                        ""fields"": { ""column1"": 5 },
                        ""aggregations"": { ""max_column1"": 5, ""min_column1"": 5, ""count_column1"": 1 }
                    },
                    {
                        ""fields"": { ""column1"": 4 },
                        ""aggregations"": { ""max_column1"": 4, ""min_column1"": 4, ""count_column1"": 1 }
                    }
                ]
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.ToString());
        }

        [TestMethod]
        public override async Task TestNoAggregationOptionsForTableWithoutNumericFields()
        {
            await base.TestNoAggregationOptionsForTableWithoutNumericFields();
        }
        #endregion
    }
}
