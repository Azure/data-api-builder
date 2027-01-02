// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.GraphQLBuilder.Queries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.GraphQLQueryTests
{
    /// <summary>
    /// Test GraphQL Queries validating proper resolver/engine operation.
    /// </summary>
    [TestClass, TestCategory(TestCategory.MSSQL)]
    public class MsSqlGraphQLQueryTests : GraphQLQueryTestBase
    {
        /// <summary>
        /// Set the database engine for the tests
        /// </summary>
        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.MSSQL;
            await InitializeTestFixture();
        }

        #region Tests
        /// <summary>
        /// Every selection on a nested relationship requires read permission on the target entity,
        /// including selections that don't reference a field of that entity.
        /// </summary>
        [DataTestMethod]
        [DataRow("TestNestedFilter_EntityReadForbidden", "authors { hasNextPage }", DisplayName = "Many-many hasNextPage")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "authors(first: 1) { endCursor }", DisplayName = "Many-many endCursor")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "authors { items { __typename } }", DisplayName = "Many-many item typename")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "authors { items { id } }", DisplayName = "Many-many item field")]
        [DataRow("TestNestedFilterChained_EntityReadForbidden", "publishers { __typename }", DisplayName = "Many-one typename")]
        [DataRow("TestFieldExcludedForAggregation", "authors { hasNextPage }", DisplayName = "Role absent from target entity")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "authors(after: \"W10=\") { hasNextPage }", DisplayName = "Denied before arguments are processed")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "... on bookNF { id } authors { hasNextPage }", DisplayName = "Relationship after a fragment")]
        [DataRow("TestNestedFilter_EntityReadForbidden", "...idInfo authors { hasNextPage }", DisplayName = "Relationship after a fragment spread")]
        public async Task NestedRelationshipRequiresReadPermission(string role, string selection)
        {
            string query = $"{{ booksNF(first: 1) {{ items {{ {selection} }} }} }}";
            if (selection.Contains("...idInfo"))
            {
                query += " fragment idInfo on bookNF { id }";
            }

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true, clientRoleHeader: role);

            SqlTestHelper.TestForErrorInGraphQLResponse(
                result.ToString(),
                message: DataApiBuilderException.AUTHORIZATION_FAILURE,
                statusCode: nameof(DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed));
        }

        /// <summary>
        /// Nested relationships remain available to roles with read permission on the target entity,
        /// whether configured explicitly or inherited.
        /// </summary>
        [DataTestMethod]
        [DataRow("anonymous", false, "series", "comics", DisplayName = "Anonymous permission")]
        [DataRow("authenticated", true, "booksNF", "authors", DisplayName = "Explicit permission")]
        [DataRow("unconfigured_role", true, "booksNF", "authors", DisplayName = "Inherited permission")]
        public async Task NestedRelationshipAllowsReadPermission(string role, bool isAuthenticated, string queryName, string relationship)
        {
            string filter = queryName == "series" ? "id: { eq: 3001 }" : "id: { eq: 2 }";
            string query = $"{{ {queryName}(first: 1, filter: {{ {filter} }}) {{ items {{ {relationship}(first: 1) {{ hasNextPage endCursor items {{ __typename }} }} }} }} }}";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, queryName, isAuthenticated, clientRoleHeader: role);

            JsonElement parentItems = result.GetProperty("items");
            Assert.AreEqual(1, parentItems.GetArrayLength(), result.ToString());

            JsonElement relationshipPayload = parentItems[0].GetProperty(relationship);
            Assert.AreEqual(JsonValueKind.Object, relationshipPayload.ValueKind, result.ToString());
            Assert.AreEqual(JsonValueKind.Array, relationshipPayload.GetProperty("items").ValueKind, result.ToString());
            Assert.IsTrue(relationshipPayload.GetProperty("items").GetArrayLength() > 0, result.ToString());
            Assert.AreEqual(JsonValueKind.String, relationshipPayload.GetProperty("items")[0].GetProperty("__typename").ValueKind, result.ToString());
        }

        /// <summary>
        /// An entity readable by 'anonymous' is readable through a relationship by every role,
        /// even when the role's own permissions on it don't include read.
        /// </summary>
        [TestMethod]
        public async Task NestedRelationshipAllowsPublicEntity()
        {
            string query = "{ booksNF(first: 1, filter: { id: { eq: 2 } }) { items { websiteplacement { __typename } } } }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true, clientRoleHeader: "authenticated");

            JsonElement parentItems = result.GetProperty("items");
            Assert.AreEqual(1, parentItems.GetArrayLength(), result.ToString());
            Assert.AreEqual("BookWebsitePlacement", parentItems[0].GetProperty("websiteplacement").GetProperty("__typename").GetString(), result.ToString());
        }

        /// <summary>
        /// An excluded occurrence of a merged by-primary-key root field must not hide fields
        /// selected by another executable occurrence.
        /// </summary>
        [TestMethod]
        public async Task ExcludedByPrimaryKeyOccurrenceDoesNotHideExecutableFields()
        {
            string query = @"{
                book_by_pk(id: 2) @skip(if: true) {
                    title
                }
                book_by_pk(id: 2) {
                    title
                    authors(first: 1) {
                        items {
                            name
                        }
                    }
                }
                book_by_pk(id: 2) {
                    authors(first: 1) {
                        items {
                            birthdate
                        }
                    }
                }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "book_by_pk", isAuthenticated: false);

            Assert.AreEqual("Also Awesome book", result.GetProperty("title").GetString(), result.ToString());
            JsonElement authors = result.GetProperty("authors").GetProperty("items");
            Assert.AreEqual(1, authors.GetArrayLength(), result.ToString());
            Assert.AreEqual("Aniruddh", authors[0].GetProperty("name").GetString(), result.ToString());
            Assert.AreEqual(JsonValueKind.String, authors[0].GetProperty("birthdate").ValueKind, result.ToString());
        }

        /// <summary>
        /// Selections removed by @skip or @include don't require permissions.
        /// </summary>
        [DataTestMethod]
        [DataRow("items { id authors @skip(if: true) { hasNextPage } }", DisplayName = "Skipped relationship")]
        [DataRow("items { id authors @include(if: $no) { hasNextPage } }", DisplayName = "Variable-driven include")]
        [DataRow("items { id ... @include(if: false) { authors { hasNextPage } } }", DisplayName = "Excluded inline fragment")]
        [DataRow("items { id ...authorInfo @skip(if: true) }", DisplayName = "Excluded fragment spread")]
        [DataRow("items @skip(if: true) { authors { hasNextPage } } hasNextPage", DisplayName = "Skipped items")]
        public async Task NestedRelationshipExcludedByDirectiveIsNotAuthorized(string selection)
        {
            string query = (selection.Contains("$no") ? "query($no: Boolean = false) " : string.Empty)
                + $"{{ booksNF(first: 1) {{ {selection} }} }}"
                + (selection.Contains("...authorInfo") ? " fragment authorInfo on bookNF { authors { hasNextPage } }" : string.Empty);

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true, clientRoleHeader: "TestNestedFilter_EntityReadForbidden");

            Assert.AreEqual(JsonValueKind.Object, result.ValueKind, result.ToString());
        }

        /// <summary>
        /// An excluded 'items' alias doesn't affect the columns fetched for an executed one.
        /// </summary>
        [TestMethod]
        public async Task ExcludedItemsAliasDoesNotAffectExecutedItems()
        {
            string query = "{ booksNF(first: 1) { visible: items { title } hidden: items @skip(if: true) { title } } }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true);

            Assert.AreEqual(JsonValueKind.String, result.GetProperty("visible")[0].GetProperty("title").ValueKind, result.ToString());
        }

        /// <summary>
        /// A root field occurrence inside an excluded conditional fragment doesn't require permissions.
        /// </summary>
        [TestMethod]
        public async Task RootOccurrenceInExcludedFragmentIsNotAuthorized()
        {
            string query = @"query($no: Boolean = false) {
                booksNF(first: 1) { items { id } }
                ... @include(if: $no) { booksNF(first: 1) { items { authors { hasNextPage } } } }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true, clientRoleHeader: "TestNestedFilter_EntityReadForbidden");

            Assert.AreEqual(JsonValueKind.Object, result.ValueKind, result.ToString());
        }

        /// <summary>
        /// A skipped aggregation in a repeated root field occurrence doesn't require permissions.
        /// </summary>
        [TestMethod]
        public async Task SkippedAggregationInRepeatedRootFieldIsNotAuthorized()
        {
            string query = @"query($yes: Boolean = true, $omit: Boolean = true) {
                booksNF { groupBy { aggregations { max(field: id) } } }
                booksNF @include(if: $yes) { groupBy { aggregations { min(field: publisher_id) @skip(if: $omit) } } }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true, clientRoleHeader: "TestFieldExcludedForAggregation");

            Assert.AreEqual(JsonValueKind.Object, result.ValueKind, result.ToString());
        }

        /// <summary>
        /// A groupBy whose only aggregation is skipped still produces a valid query returning one aggregate row.
        /// </summary>
        [TestMethod]
        public async Task GroupByWithOnlySkippedAggregationReturnsAggregateRow()
        {
            string query = @"query($omit: Boolean = true) {
                booksNF { groupBy { aggregations { max(field: id) @skip(if: $omit) } } }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "booksNF", isAuthenticated: true);

            JsonElement groupBy = result.GetProperty("groupBy");
            Assert.AreEqual(1, groupBy.GetArrayLength(), result.ToString());
            Assert.AreEqual(JsonValueKind.Object, groupBy[0].GetProperty("aggregations").ValueKind, result.ToString());
        }

        /// <summary>
        /// A relationship selected both inside an included inline fragment and directly is queried once.
        /// </summary>
        [TestMethod]
        public async Task RelationshipInIncludedFragmentAndSiblingIsMerged()
        {
            string query = @"query($yes: Boolean = true) {
                book_by_pk(id: 2) {
                    ... @include(if: $yes) { authors(first: 1) { items { name } } }
                    authors(first: 1) { items { name } }
                }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(query, "book_by_pk", isAuthenticated: false);

            Assert.AreEqual(JsonValueKind.Object, result.ValueKind, result.ToString());
            Assert.AreEqual("Aniruddh", result.GetProperty("authors").GetProperty("items")[0].GetProperty("name").GetString(), result.ToString());
        }

        /// <summary>
        /// Endpoint-level boundary test for the GraphQL nested-filter depth guard.
        /// A filter nesting the maximum allowed number of relationship levels (20) executes and returns HTTP 200,
        /// while one additional level (21) is rejected with HTTP 400 and a DatabaseInputError code.
        /// </summary>
        [TestMethod]
        public async Task NestedFilterDepthLimit_BoundaryTest()
        {
            // 20 relationship levels: at the maximum, allowed.
            HttpResponseMessage okResponse = await PostNestedRelationshipFilterQueryAsync(relationshipDepth: 20);
            string okBody = await okResponse.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, okResponse.StatusCode,
                $"A nested filter at the maximum allowed depth (20) should succeed. Body: {okBody}");
            Assert.IsFalse(okBody.Contains("maximum allowed nesting depth"),
                $"A depth-20 nested filter should not trigger the depth guard. Body: {okBody}");

            // 21 relationship levels: over the maximum, rejected with HTTP 400.
            HttpResponseMessage badResponse = await PostNestedRelationshipFilterQueryAsync(relationshipDepth: 21);
            string badBody = await badResponse.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.BadRequest, badResponse.StatusCode,
                $"A nested filter exceeding the maximum depth (21) should return HTTP 400. Body: {badBody}");
            StringAssert.Contains(badBody, "maximum allowed nesting depth");
            StringAssert.Contains(badBody, nameof(DataApiBuilderException.SubStatusCodes.DatabaseInputError));
        }

        /// <summary>
        /// Posts a books query whose filter nests the books/authors relationship to the requested depth.
        /// </summary>
        private static async Task<HttpResponseMessage> PostNestedRelationshipFilterQueryAsync(int relationshipDepth)
        {
            // Build an alternating books/authors relationship filter of the requested depth around a scalar leaf.
            // The outermost relationship from the books entity is 'authors', then it alternates each level.
            string filter = "{ id: { eq: 1 } }";
            for (int level = relationshipDepth; level >= 1; level--)
            {
                string relationshipField = (level % 2 == 1) ? "authors" : "books";
                filter = $"{{ {relationshipField}: {filter} }}";
            }

            string query = $"{{ books(filter: {filter}) {{ items {{ id }} }} }}";

            RuntimeConfigProvider configProvider = _application.Services.GetService<RuntimeConfigProvider>();
            string graphQLEndpoint = configProvider.GetConfig().GraphQLPath;

            HttpRequestMessage request = new(HttpMethod.Post, graphQLEndpoint)
            {
                Content = JsonContent.Create(new { query })
            };

            return await HttpClient.SendAsync(request);
        }

        /// <summary>
        /// Gets array of results for querying more than one item.
        /// </summary>
        /// <returns></returns>
        [TestMethod]
        public async Task MultipleResultQuery()
        {
            string msSqlQuery = $"SELECT id, title FROM books ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await MultipleResultQuery(msSqlQuery);
        }

        /// <summary>
        /// Gets array of results for querying a table containing computed columns.
        /// </summary>
        /// <check>rows from sales table</check>
        [TestMethod]
        public async Task MultipleResultQueryContainingComputedColumns()
        {
            string msSqlQuery = @"
                SELECT
                    id,
                    item_name,
                    ROUND(subtotal,2) AS subtotal,
                    ROUND(tax,2) AS tax,
                    ROUND(total,2) AS total
                FROM
                    sales
                ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await MultipleResultQueryContainingComputedColumns(msSqlQuery);
        }

        [TestMethod]
        public async Task MultipleResultQueryWithVariables()
        {
            string msSqlQuery = $"SELECT id, title FROM books ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await MultipleResultQueryWithVariables(msSqlQuery);
        }

        /// <summary>
        /// Tests IN operator using query variables
        /// </summary>
        [TestMethod]
        public async Task InQueryWithVariables()
        {
            string msSqlQuery = $"SELECT id, title FROM books where id IN (1,2) ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await InQueryWithVariables(msSqlQuery);
        }

        /// <summary>
        /// Tests IN operator with > 100 values
        /// Expects to return a DAB exepcetion with bad request status code
        /// </summary>
        [TestMethod]
        public async Task InQueryWithExceedingValueCount()
        {
            Random rnd = new();
            string result = string.Join(", ", Enumerable.Range(0, 105).Select(_ => rnd.Next(1, 21)));
            List<int> numbers = result.Split(',')
                         .Select(s => int.Parse(s.Trim()))
                         .ToList();
            string msSqlQuery = $"SELECT id, title FROM books where id IN ${(result)} ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            string graphQLQueryName = "books";
            string graphQLQuery = @"query ($inVar: [Int]!) {
		        books(filter: { id:  { in: $inVar } }  orderBy:  { id: ASC }) {
			        items {
				        id
				        title
			        }
		        }
	        }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false, new() { { "inVar", numbers } });
            SqlTestHelper.TestForErrorInGraphQLResponse(actual.ToString(), "IN operator filter object cannot process more than 100 values at a time.");
        }

        /// <summary>
        /// Tests IN operator with null's and empty values
        /// <checks>Runs an mssql query and then validates that the result from the dwsql query graphql call matches the mssql query result.</checks>
        /// </summary>
        [TestMethod]
        public async Task InQueryWithNullAndEmptyvalues()
        {
            string msSqlQuery = $"SELECT string_types FROM type_table where string_types IN ('lksa;jdflasdf;alsdflksdfkldj', ' ', NULL) FOR JSON PATH, INCLUDE_NULL_VALUES";
            await InQueryWithNullAndEmptyvalues(msSqlQuery);
        }

        [TestMethod]
        public async Task MultipleResultQueryWithMappings()
        {
            string msSqlQuery = @"
                SELECT [__column1] AS [column1], [__column2] AS [column2]
                FROM GQLmappings
                ORDER BY [__column1] asc
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            await MultipleResultQueryWithMappings(msSqlQuery);
        }

        /// <summary>
        /// Tests IN operator with aggregations
        /// </summary>
        [TestMethod]
        public async Task INOperatorWithAggregations()
        {
            string dbQuery = @"
                SELECT TOP 100 [table0].[publisher_id] AS [publisher_id] ,
                                count([table0].[id])  AS [publisherCount]
                        FROM [dbo].[books] AS [table0]
                        WHERE 1 = 1
                        GROUP BY [table0].[publisher_id]
                        HAVING count([table0].[id])  IN (1, 2) FOR JSON PATH, INCLUDE_NULL_VALUES";

            string graphQLQueryName = "books";
            string graphQLQuery = @"query {
                      books {
                        groupBy(fields: [publisher_id]) {
                          fields{
                            publisher_id
                          }
                          aggregations{
                            publisherCount: count(field: id, having:  {
                               in: [1, 2]
                            })
                          }
                        }
                      }
                    }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            string expected = await GetDatabaseResultAsync(dbQuery);

            SqlTestHelper.PerformTestEqualJsonStringsForAggreagtionQueries(expected, actual.ToString());
        }

        /// <summary>
        /// Test One-To-One relationship both directions
        /// (book -> website placement, website placememnt -> book)
        /// <summary>
        [TestMethod]
        public async Task OneToOneJoinQuery()
        {
            string msSqlQuery = @"
                SELECT TOP 100 [table0].[id] AS [id]
                    ,[table0].[title] AS [title]
                    ,JSON_QUERY([table1_subq].[data]) AS [websiteplacement]
                FROM [dbo].[books] AS [table0]
                OUTER APPLY (
                    SELECT TOP 1 [table1].[price] AS [price]
                    FROM [dbo].[book_website_placements] AS [table1]
                    WHERE [table1].[book_id] = [table0].[id]
                    ORDER BY [table1].[id] ASC
                    FOR JSON PATH
                        ,INCLUDE_NULL_VALUES
                        ,WITHOUT_ARRAY_WRAPPER
                    ) AS [table1_subq]([data])
                WHERE 1 = 1
                ORDER BY [table0].[id] ASC
                FOR JSON PATH
                    ,INCLUDE_NULL_VALUES";

            await OneToOneJoinQuery(msSqlQuery);
        }

        /// <summary>
        /// Test In operator and Order by with a One-To-One relationship both directions
        /// (book -> website placement, website placememnt -> book)
        /// <summary>
        [TestMethod]
        public async Task InFilterOneToOneJoinQuery()
        {
            string msSqlQuery = @"
                SELECT TOP 100 [table0].[id] AS [id]
                    ,[table0].[title] AS [title]
                    ,JSON_QUERY([table1_subq].[data]) AS [websiteplacement]
                FROM [dbo].[books] AS [table0]
                OUTER APPLY (
                    SELECT TOP 1 [table1].[price] AS [price], [table1].[book_id] AS [book_id]
                    FROM [dbo].[book_website_placements] AS [table1]
                    WHERE [table1].[book_id] = [table0].[id]
                    ORDER BY [table1].[id] ASC
                    FOR JSON PATH
                        ,INCLUDE_NULL_VALUES
                        ,WITHOUT_ARRAY_WRAPPER
                    ) AS [table1_subq]([data])
                WHERE (
                        [table0].[title] IN ('Awesome book', 'Also Awesome book')
                        AND EXISTS (
                            SELECT 1
                            FROM [dbo].[book_website_placements] AS [table6]
                            WHERE [table6].[book_id] IN (1, 2)
                              AND [table6].[book_id] = [table0].[id]
                              AND [table0].[id] = [table6].[book_id]
                        )
                    )
                ORDER BY [table0].[id] DESC
                FOR JSON PATH
                    ,INCLUDE_NULL_VALUES";

            await InFilterOneToOneJoinQuery(msSqlQuery);
        }

        /// <summary>
        /// Verifies that the nested reviews connection under books correctly paginates
        /// when there are more than 100 reviews for a single book, while also
        /// exercising sibling navigation properties (websiteplacement and authors)
        /// under RBAC in the same request. The first page should contain 100 reviews
        /// and the endCursor should encode the id of the last review on that page.
        /// </summary>
        [TestMethod]
        public async Task NestedReviewsConnection_WithSiblings_PaginatesMoreThanHundredItems()
        {
            // Seed > 100 reviews for book id 1. Use a distinct id range so we can
            // clean up without impacting existing rows used by other tests.
            StringBuilder sb = new();
            sb.AppendLine("SET IDENTITY_INSERT reviews ON;");
            sb.AppendLine("INSERT INTO reviews(id, book_id, content) VALUES");

            for (int id = 2000; id <= 2100; id++)
            {
                string line = $"    ({id}, 1, 'Bulk review {id}')";
                if (id < 2100)
                {
                    line += ",";
                }
                else
                {
                    line += ";";
                }

                sb.AppendLine(line);
            }

            sb.AppendLine("SET IDENTITY_INSERT reviews OFF;");
            string seedReviewsSql = sb.ToString();

            string cleanupReviewsSql = "DELETE FROM reviews WHERE id BETWEEN 2000 AND 2100;";

            try
            {
                // Seed additional data for this test only.
                await _queryExecutor.ExecuteQueryAsync<object>(
                    seedReviewsSql,
                    dataSourceName: string.Empty,
                    parameters: null,
                    dataReaderHandler: null);

                string graphQLQueryName = "books";
                string graphQLQuery = @"query {
                    books(filter: { id: { eq: 1 } }) {
                        items {
                            id
                            title
                            websiteplacement {
                                price
                            }
                            reviews(first: 100) {
                                items {
                                    id
                                }
                                endCursor
                                hasNextPage
                            }
                            authors {
                                items {
                                    name
                                }
                            }
                        }
                    }
                }";

                JsonElement actual = await ExecuteGraphQLRequestAsync(
                    graphQLQuery,
                    graphQLQueryName,
                    isAuthenticated: true,
                    clientRoleHeader: "authenticated");

                JsonElement book = actual.GetProperty("items")[0];
                JsonElement websiteplacement = book.GetProperty("websiteplacement");
                JsonElement authorsConnection = book.GetProperty("authors");
                JsonElement reviewsConnection = book.GetProperty("reviews");
                JsonElement reviewItems = reviewsConnection.GetProperty("items");

                // First page should contain exactly 100 reviews when more than 100 exist.
                Assert.AreEqual(100, reviewItems.GetArrayLength(), "Expected first page of reviews to contain 100 items.");

                bool hasNextPage = reviewsConnection.GetProperty("hasNextPage").GetBoolean();
                Assert.IsTrue(hasNextPage, "Expected hasNextPage to be true when more than 100 reviews exist.");

                string endCursor = reviewsConnection.GetProperty("endCursor").GetString();
                Assert.IsFalse(string.IsNullOrEmpty(endCursor), "Expected endCursor to be populated when hasNextPage is true.");

                // Decode the opaque cursor and verify it encodes the id of the
                // last review on the first page.
                int lastReviewIdOnPage = reviewItems[reviewItems.GetArrayLength() - 1].GetProperty("id").GetInt32();

                string decodedCursorJson = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(endCursor));
                using JsonDocument cursorDoc = JsonDocument.Parse(decodedCursorJson);
                JsonElement cursorArray = cursorDoc.RootElement;

                bool foundIdFieldInCursor = false;
                foreach (JsonElement field in cursorArray.EnumerateArray())
                {
                    if (field.GetProperty("FieldName").GetString() == "id")
                    {
                        int cursorId = field.GetProperty("FieldValue").GetInt32();
                        Assert.AreEqual(lastReviewIdOnPage, cursorId, "endCursor should encode the id of the last review on the first page.");
                        foundIdFieldInCursor = true;
                        break;
                    }
                }

                Assert.IsTrue(foundIdFieldInCursor, "endCursor payload should include a pagination field for id.");

                // Also validate that sibling navigation properties under RBAC are
                // materialized as part of the same query and that their results
                // match the outcome of equivalent SQL JSON queries.
                Assert.AreEqual(JsonValueKind.Object, websiteplacement.ValueKind, "Expected websiteplacement object to be materialized.");

                JsonElement authorsItems = authorsConnection.GetProperty("items");
                Assert.IsTrue(authorsItems.GetArrayLength() > 0, "Expected authors collection to be materialized with at least one author.");

                // Compare the full nested tree (id, title, websiteplacement, reviews.items, authors.items)
                // against an equivalent SQL JSON query. Shape the SQL JSON to match the GraphQL
                // "book" object so we can use the actual result directly for comparison.
                string fullTreeSql = @"
                    SELECT
                        [b].[id] AS [id],
                        [b].[title] AS [title],
                        JSON_QUERY((
                            SELECT TOP 1 [wp].[price] AS [price]
                            FROM [dbo].[book_website_placements] AS [wp]
                            WHERE [wp].[book_id] = [b].[id]
                            ORDER BY [wp].[id] ASC
                            FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
                        )) AS [websiteplacement],
                        JSON_QUERY((
                            SELECT
                                JSON_QUERY((
                                    SELECT TOP 100 [r].[id] AS [id]
                                    FROM [dbo].[reviews] AS [r]
                                    WHERE [r].[book_id] = [b].[id]
                                    ORDER BY [r].[id] ASC
                                    FOR JSON PATH, INCLUDE_NULL_VALUES
                                )) AS [items]
                            FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
                        )) AS [reviews],
                        JSON_QUERY((
                            SELECT
                                JSON_QUERY((
                                    SELECT [a].[name] AS [name]
                                    FROM [dbo].[authors] AS [a]
                                    INNER JOIN [dbo].[book_author_link] AS [bal]
                                        ON [bal].[author_id] = [a].[id]
                                    WHERE [bal].[book_id] = [b].[id]
                                    ORDER BY [a].[id] ASC
                                    FOR JSON PATH, INCLUDE_NULL_VALUES
                                )) AS [items]
                            FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
                        )) AS [authors]
                    FROM [dbo].[books] AS [b]
                    WHERE [b].[id] = 1
                    FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER";

                string expectedFullTreeJson = await GetDatabaseResultAsync(fullTreeSql);

                // Use the actual GraphQL "book" object for comparison, trimming pagination metadata
                // (endCursor, hasNextPage) that cannot be reproduced via SQL.
                JsonNode actualBookNode = JsonNode.Parse(book.ToString());
                if (actualBookNode is JsonObject bookObject &&
                    bookObject["reviews"] is JsonObject reviewsObject)
                {
                    reviewsObject.Remove("endCursor");
                    reviewsObject.Remove("hasNextPage");
                }

                string actualComparableJson = actualBookNode.ToJsonString();

                SqlTestHelper.PerformTestEqualJsonStrings(
                    expectedFullTreeJson,
                    actualComparableJson);
            }
            finally
            {
                // Clean up the seeded reviews so other tests relying on the base
                // fixture data remain unaffected.
                await _queryExecutor.ExecuteQueryAsync<object>(
                    cleanupReviewsSql,
                    dataSourceName: string.Empty,
                    parameters: null,
                    dataReaderHandler: null);
            }
        }

        /// <summary>
        /// Test query on One-To-One relationship when the fields defining
        /// the relationship in the entity include fields that are mapped in
        /// that same entity.
        /// <summary>
        [TestMethod]
        public async Task OneToOneJoinQueryWithMappedFieldNamesInRelationship()
        {
            string msSqlQuery = @"
                SELECT TOP 100 [table0].[species] AS [fancyName]
                    ,JSON_QUERY([table1_subq].[data]) AS [fungus]
                FROM [dbo].[trees] AS [table0]
                OUTER APPLY (
                    SELECT TOP 1 [table1].[habitat] AS [habitat]
                    FROM [dbo].[fungi] AS [table1]
                    WHERE [table1].[habitat] = [table0].[species]
                    ORDER BY [table1].[habitat] ASC
                    FOR JSON PATH
                        ,INCLUDE_NULL_VALUES
                        ,WITHOUT_ARRAY_WRAPPER
                    ) AS [table1_subq]([data])
                WHERE 1 = 1
                FOR JSON PATH
                    ,INCLUDE_NULL_VALUES";

            await OneToOneJoinQueryWithMappedFieldNamesInRelationship(msSqlQuery);
        }

        [TestMethod]
        public async Task QueryWithSingleColumnPrimaryKey()
        {
            string msSqlQuery = @"
                SELECT title FROM books
                WHERE id = 2 FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
            ";

            await QueryWithSingleColumnPrimaryKey(msSqlQuery);
        }

        [TestMethod]
        public virtual async Task QueryWithEmptyStringResult()
        {
            string graphQLQueryName = "book_by_pk";
            string graphQLQuery = @"{
                book_by_pk(id: 21) {
                    title
                }
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);

            string title = actual.GetProperty("title").GetString();
            Assert.AreEqual("", title);
        }

        [TestMethod]
        public async Task QueryWithSingleColumnPrimaryKeyAndMappings()
        {
            string msSqlQuery = @"
                SELECT [__column1] AS [column1] FROM GQLMappings
                WHERE [__column1] = 1 FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
            ";

            await QueryWithSingleColumnPrimaryKeyAndMappings(msSqlQuery);
        }

        [TestMethod]
        public async Task QueryWithMultipleColumnPrimaryKey()
        {
            string msSqlQuery = @"
                SELECT TOP 1 content FROM reviews
                WHERE id = 568 AND book_id = 1 FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER
            ";

            await QueryWithMultipleColumnPrimaryKey(msSqlQuery);
        }

        [TestMethod]
        public async Task QueryWithNullableForeignKey()
        {
            string msSqlQuery = @"
                SELECT
                  TOP 1 [table0].[title] AS [title],
                  JSON_QUERY ([table1_subq].[data]) AS [myseries]
                FROM
                  [dbo].[comics] AS [table0] OUTER APPLY (
                    SELECT
                      TOP 1 [table1].[name] AS [name]
                    FROM
                      [dbo].[series] AS [table1]
                    WHERE
                      [table0].[series_id] = [table1].[id]
                    ORDER BY
                      [table1].[id] ASC FOR JSON PATH,
                      INCLUDE_NULL_VALUES,
                      WITHOUT_ARRAY_WRAPPER
                  ) AS [table1_subq]([data])
                WHERE
                  [table0].[id] = 1
                ORDER BY
                  [table0].[id] ASC FOR JSON PATH,
                  INCLUDE_NULL_VALUES,
                  WITHOUT_ARRAY_WRAPPER";

            await QueryWithNullableForeignKey(msSqlQuery);
        }

        /// <summary>
        /// Get all instances of a type with nullable interger fields
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableIntFields()
        {
            string msSqlQuery = $"SELECT TOP 100 id, title, issue_number FROM [foo].[magazines] ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestQueryingTypeWithNullableIntFields(msSqlQuery);
        }

        /// <summary>
        /// Test where data in the db has a nullable datetime field. The query should successfully return the date in the published_date field if present, else return null.
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableDateTimeFields()
        {
            string msSqlQuery = $"SELECT datetime_types FROM type_table ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestQueryingTypeWithNullableDateTimeFields(msSqlQuery);
        }

        /// <summary>
        /// Get all instances of a type with nullable string fields
        /// </summary>
        [TestMethod]
        public async Task TestQueryingTypeWithNullableStringFields()
        {
            string msSqlQuery = $"SELECT TOP 100 id, username FROM website_users ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestQueryingTypeWithNullableStringFields(msSqlQuery);
        }

        /// <summary>
        /// Test to check graphQL support for aliases(arbitrarily set by user while making request).
        /// book_id and book_title are aliases used for corresponding query fields.
        /// The response for the query will contain the alias instead of raw db column.
        /// </summary>
        [TestMethod]
        public async Task TestAliasSupportForGraphQLQueryFields()
        {
            string msSqlQuery = $"SELECT TOP 2 id AS book_id, title AS book_title FROM books ORDER by id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestAliasSupportForGraphQLQueryFields(msSqlQuery);
        }

        /// <summary>
        /// Test to check graphQL support for aliases(arbitrarily set by user while making request).
        /// book_id is an alias, while title is the raw db field.
        /// The response for the query will use the alias where it is provided in the query.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMixOfRawDbFieldFieldAndAlias()
        {
            string msSqlQuery = $"SELECT TOP 2 id AS book_id, title AS title FROM books ORDER by id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestSupportForMixOfRawDbFieldFieldAndAlias(msSqlQuery);
        }

        /// <summary>
        /// Tests orderBy on a list query
        /// </summary>
        [TestMethod]
        public async Task TestOrderByInListQuery()
        {
            string msSqlQuery = $"SELECT TOP 100 id, title FROM books ORDER BY title DESC, id ASC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestOrderByInListQuery(msSqlQuery);
        }

        /// <summary>
        /// Use multiple order options and order an entity with a composite pk
        /// </summary>
        [TestMethod]
        public async Task TestOrderByInListQueryOnCompPkType()
        {
            string msSqlQuery = $"SELECT TOP 100 id, content FROM reviews ORDER BY content ASC, id DESC, book_id ASC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestOrderByInListQueryOnCompPkType(msSqlQuery);
        }

        /// <summary>
        /// Tests null fields in orderBy are ignored
        /// meaning that null pk columns are included in the ORDER BY clause
        /// as ASC by default while null non-pk columns are completely ignored
        /// </summary>
        [TestMethod]
        public async Task TestNullFieldsInOrderByAreIgnored()
        {
            string msSqlQuery = $"SELECT TOP 100 id, title FROM books ORDER BY title DESC, id ASC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestNullFieldsInOrderByAreIgnored(msSqlQuery);
        }

        /// <summary>
        /// Tests that an orderBy with only null fields results in default pk sorting
        /// </summary>
        [TestMethod]
        public async Task TestOrderByWithOnlyNullFieldsDefaultsToPkSorting()
        {
            string msSqlQuery = $"SELECT TOP 100 id, title FROM books ORDER BY id ASC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestOrderByWithOnlyNullFieldsDefaultsToPkSorting(msSqlQuery);
        }

        [TestMethod]
        public async Task TestSettingOrderByOrderUsingVariable()
        {
            string msSqlQuery = $"SELECT TOP 4 id, title FROM books ORDER BY id DESC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestSettingOrderByOrderUsingVariable(msSqlQuery);
        }

        [TestMethod]
        public async Task TestSettingComplexArgumentUsingVariables()
        {
            string msSqlQuery = $"SELECT TOP 100 id, title FROM books ORDER BY id ASC FOR JSON PATH, INCLUDE_NULL_VALUES";
            await base.TestSettingComplexArgumentUsingVariables(msSqlQuery);
        }

        [TestMethod]
        public async Task TestQueryWithExplicitlyNullArguments()
        {
            string msSqlQuery = $"SELECT id, title FROM books ORDER BY id asc FOR JSON PATH, INCLUDE_NULL_VALUES";
            await TestQueryWithExplicitlyNullArguments(msSqlQuery);
        }

        [TestMethod]
        public async Task TestQueryOnBasicView()
        {
            string msSqlQuery = $"SELECT TOP 5 id, title FROM books_view_all ORDER BY id FOR JSON PATH, INCLUDE_NULL_VALUES";
            await base.TestQueryOnBasicView(msSqlQuery);
        }

        /// <summary>
        /// Test to execute stored-procedure in graphQL that returns a single row
        /// </summary>
        [TestMethod]
        public async Task TestStoredProcedureQueryForGettingSingleRow()
        {
            string msSqlQuery = $"EXEC dbo.get_publisher_by_id @id=1234";
            await TestStoredProcedureQueryForGettingSingleRow(msSqlQuery);
        }

        /// <summary>
        /// Test to execute stored-procedure in graphQL that returns a list(multiple rows)
        /// </summary>
        [TestMethod]
        public async Task TestStoredProcedureQueryForGettingMultipleRows()
        {
            string msSqlQuery = $"EXEC dbo.get_books";
            await TestStoredProcedureQueryForGettingMultipleRows(msSqlQuery);
        }

        /// <summary>
        /// Test to execute stored-procedure in graphQL that counts the total number of rows
        /// </summary>
        [TestMethod]
        public async Task TestStoredProcedureQueryForGettingTotalNumberOfRows()
        {
            string msSqlQuery = $"EXEC dbo.count_books";
            await TestStoredProcedureQueryForGettingTotalNumberOfRows(msSqlQuery);
        }

        /// <summary>
        /// Test to execute stored-procedure in graphQL that contains null in the result set.
        /// </summary>
        [TestMethod]
        public async Task TestStoredProcedureQueryWithResultsContainingNull()
        {
            string msSqlQuery = $"EXEC dbo.get_authors_history_by_first_name @firstName='Aaron'";
            await TestStoredProcedureQueryWithResultsContainingNull(msSqlQuery);
        }

        [TestMethod]
        public async Task TestQueryOnCompositeView()
        {
            string msSqlQuery = $"SELECT TOP 5 id, name FROM books_publishers_view_composite ORDER BY id FOR JSON PATH, INCLUDE_NULL_VALUES";
            await base.TestQueryOnCompositeView(msSqlQuery);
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
                DatabaseType.MSSQL,
                TestCategory.MSSQL);
        }

        /// <inheritdoc/>>
        [TestMethod]
        public async Task QueryAgainstSPWithOnlyTypenameInSelectionSet()
        {
            string dbQuery = "select count(*) as count from books";
            await QueryAgainstSPWithOnlyTypenameInSelectionSet(dbQuery);
        }

        /// <summary>
        /// Checks failure on providing arguments with no default in runtimeconfig.
        /// In this test, there is no default value for the argument 'id' in runtimeconfig, nor is it specified in the query.
        /// GraphQL validation should reject the request because required argument 'id' is missing.
        /// </summary>
        [TestMethod]
        public async Task TestStoredProcedureQueryWithNoDefaultInConfig()
        {
            string graphQLQueryName = "executeGetPublisher";
            string graphQLQuery = @"{
                executeGetPublisher {
                    name
                }
            }";

            JsonElement result = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            SqlTestHelper.TestForErrorInGraphQLResponse(result.ToString(), message: "The argument `id` is required.");
        }

        /// <summary>
        /// A table with a geometry column, which the data provider can't read, is queryable without that column.
        /// </summary>
        [TestMethod]
        public async Task QueryTableWithUnsupportedColumnType()
        {
            string graphQLQuery = @"{
                geometryTypes(orderBy: { id: ASC }) {
                    items {
                        id
                        name
                    }
                }
            }";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, "geometryTypes", isAuthenticated: false);
            string expected = await GetDatabaseResultAsync(
                "SELECT [id], [name] FROM geometry_type_table ORDER BY [id] FOR JSON PATH, INCLUDE_NULL_VALUES");
            SqlTestHelper.PerformTestEqualJsonStrings(expected, actual.GetProperty("items").ToString());

            graphQLQuery = @"{
                geometryType_by_pk(id: 1) {
                    geom
                }
            }";

            JsonElement error = await ExecuteGraphQLRequestAsync(graphQLQuery, "geometryType_by_pk", isAuthenticated: false);
            SqlTestHelper.TestForErrorInGraphQLResponse(
                error.ToString(),
                message: "The field `geom` does not exist on the type `GeometryType`.");
        }

        /// <summary>
        /// Test to check GraphQL support for aggregations with aliases.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForAggregationsWithAliases()
        {
            string msSqlQuery = @"
                SELECT
                    MAX(categoryid) AS max,
                    MAX(price) AS max_price,
                    MIN(price) AS min_price,
                    AVG(price) AS avg_price,
                    SUM(price) AS sum_price
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForAggregationsWithAliases(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for aggregations with aliases and groupby.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByAggregationsWithAliases()
        {
            string msSqlQuery = @"
                SELECT
                    MAX(categoryid) AS max,
                    MAX(price) AS max_price,
                    MIN(price) AS min_price,
                    AVG(price) AS avg_price,
                    SUM(price) AS sum_price,
                    COUNT(categoryid) AS count
                FROM stocks_price
                GROUP BY categoryid
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForGroupByAggregationsWithAliases(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for min aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMinAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    MIN(price) AS min_price
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForMinAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for Max aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForMaxAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    MAX(price) AS max_price
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForMaxAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for avg aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForAvgAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    AVG(price) AS avg_price
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForAvgAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for sum aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForSumAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    SUM(price) AS sum_price
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForSumAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForCountAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    COUNT(categoryid) AS count_categoryid
                FROM stocks_price
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForCountAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for having filter.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForHavingAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    MAX(id) AS max
                FROM publishers
                HAVING MAX(id) > 2346
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForHavingAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByHavingAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    SUM(price) AS sum_price
                FROM stocks_price
                GROUP BY categoryid, pieceid
                HAVING SUM(price) > 50
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForGroupByHavingAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByHavingFieldsAggregation()
        {
            string msSqlQuery = @"
                SELECT
                    categoryid,
                    pieceid,
                    SUM(price) AS sum_price,
                    COUNT(pieceid) AS count_piece
                FROM stocks_price
                GROUP BY categoryid, pieceid
                HAVING SUM(price) > 50 AND COUNT(pieceid) <= 100
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForGroupByHavingFieldsAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for count aggregations.
        /// This test verifies that the SQL query results are correctly mapped to the expected GraphQL format.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByNoAggregation()
        {
            // ORDER BY makes explicit the row order that groupBy defaults to (declared groupBy field order) absent an orderBy argument.
            string msSqlQuery = @"
                SELECT
                    categoryid,
                    pieceid
                FROM stocks_price
                GROUP BY categoryid, pieceid
                ORDER BY categoryid, pieceid
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            // Execute the test for the SQL query
            await TestSupportForGroupByNoAggregation(msSqlQuery);
        }

        /// <summary>
        /// Test to check GraphQL support for groupBy with aggregations on an entity whose columns are
        /// mapped (aliased) in the runtime config (e.g. backing column '__column1' exposed as 'column1').
        /// Regression test: previously the SELECT clause referenced the exposed field name instead of the
        /// backing column name, causing the query to fail because the exposed name is not a real database column.
        /// This verifies that both the group-by field and the aggregation resolve to the backing column,
        /// while the result is projected back under the exposed (mapped) names.
        /// </summary>
        [TestMethod]
        public async Task TestSupportForGroupByAggregationWithMappedColumns()
        {
            string graphQLQueryName = "gQLmappings";
            string graphQLQuery = @"
    {
        gQLmappings {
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

            string msSqlQuery = @"
                SELECT
                    __column1 AS column1,
                    MAX(__column1) AS max_column1,
                    COUNT(__column1) AS count_column1
                FROM GQLmappings
                GROUP BY __column1
                FOR JSON PATH, INCLUDE_NULL_VALUES";

            JsonElement actual = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            JsonElement groupByArray = actual.GetProperty(QueryBuilder.GROUP_BY_FIELD_NAME);

            string expected = await GetDatabaseResultAsync(msSqlQuery);
            JsonDocument expectedDocument = JsonDocument.Parse(expected);
            JsonElement expectedArray = expectedDocument.RootElement;
            SqlTestHelper.AssertNumericAggregations(groupByArray, expectedArray);
        }

        /// <summary>
        /// End-to-end regression test for aggregations over a mapped (aliased) column.
        /// Runs a real GraphQL request against the database and asserts the exact returned values
        /// (rather than comparing against a re-generated SQL query). The 'gQLmappings' entity exposes
        /// backing column '__column1' as 'column1', seeded with values {1, 3, 4, 5}.
        /// This proves the aggregation functions resolve to the backing column while the result is
        /// projected back under the exposed alias.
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
        /// End-to-end regression test for a groupBy that selects only the mapped (aliased) field
        /// (no aggregations). This specifically exercises ProcessGroupByFieldSelections in
        /// SqlQueryStructure: the GROUP BY must reference the backing column '__column1' while the
        /// projected 'fields' object must use the exposed alias 'column1'. Asserts the exact grouped
        /// values {1, 3, 4, 5}.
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
        /// End-to-end regression test combining a groupBy on the mapped (aliased) field with an
        /// aggregation on the same mapped field. Because '__column1' (exposed as 'column1') is the
        /// primary key, each value forms its own group with a count of 1. Asserts the exact shape and
        /// values, verifying both the grouped 'fields' projection and the aggregation use the mapped
        /// name in the response while targeting the backing column in SQL.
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
        /// Regression test for orderBy on a mapped (aliased) column within a groupBy query.
        /// The orderBy validation resolves the exposed field to its backing column and requires it to be
        /// present in GroupByMetadata.Fields (keyed by backing column). This verifies that ordering a
        /// groupBy result by a mapped column is accepted (not incorrectly rejected with
        /// "OrderBy field '...' must be present in the groupBy fields.") and that the DESC order is
        /// actually applied to the returned groups.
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
        /// End-to-end regression test for a field-level HAVING filter on an aggregation over a mapped
        /// (aliased) column, without selecting the grouped fields. Groups by the mapped 'column1'
        /// (backing '__column1', PK values {1, 3, 4, 5}); HAVING max(column1) &gt; 3 keeps only groups 4
        /// and 5. Verifies the HAVING clause targets the backing column and the response projects only
        /// the requested aggregation under its alias.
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
        /// End-to-end regression test combining grouped fields, multiple aggregations, and a field-level
        /// HAVING filter on a mapped (aliased) column (no ordering). Groups by the mapped 'column1'
        /// (backing '__column1', PK values {1, 3, 4, 5}); HAVING max(column1) &gt; 3 keeps groups 4 and 5.
        /// Verifies the grouped 'fields' projection, the non-filtered aggregation, and the HAVING-filtered
        /// aggregation all use the mapped name in the response while targeting the backing column in SQL.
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
        /// End-to-end regression test exercising every groupBy dimension together on a mapped (aliased)
        /// column: grouping by the mapped field, selecting the mapped field, multiple aggregations on the
        /// mapped field, a field-level HAVING filter on one aggregation, and an orderBy on the mapped field.
        /// The 'gQLmappings' entity exposes backing '__column1' as 'column1' (PK, values {1, 3, 4, 5}), so
        /// each value forms its own group. HAVING max(column1) &gt; 3 keeps only groups 4 and 5, and
        /// orderBy DESC returns them as 5 then 4. This proves the backing column is used consistently in
        /// GROUP BY, HAVING and ORDER BY while the response projects the mapped names.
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

        /// <summary>
        /// Test to check that an exception is thrown when both items and groupBy are present in the same query.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidQueryWithItemsAndGroupBy()
        {
            string graphQLQueryName = "stocks_prices";
            string graphQLQuery = @"
    {
        stocks_prices {
            items {
                price
            }
            groupBy {
                aggregations {
                    sum_price: sum(field: price)
                }
            }
        }
    }";

            JsonElement result = await ExecuteGraphQLRequestAsync(graphQLQuery, graphQLQueryName, isAuthenticated: false);
            if (result[0].TryGetProperty("message", out JsonElement message))
            {
                Assert.IsTrue(message.ToString() == "Cannot have both groupBy and items in the same query", "Requesting groupby and items in same query should fail.");
            }
        }

        [TestMethod]
        public override async Task TestNoAggregationOptionsForTableWithoutNumericFields()
        {
            await base.TestNoAggregationOptionsForTableWithoutNumericFields();
        }

        /// <summary>
        /// Tests that the entity description is present as a GraphQL comment in the generated schema for MSSQL.
        /// </summary>
        [TestMethod]
        public void TestEntityDescriptionInGraphQLSchema()
        {
            Entity entity = CreateEntityWithDescription("This is a test entity description for MSSQL.");
            RuntimeConfig config = CreateRuntimeConfig(entity);
            List<JsonDocument> jsonArray = [
                JsonDocument.Parse("{ \"id\": 1, \"name\": \"Test\" }")
            ];

            string actualSchema = Core.Generator.SchemaGenerator.Generate(jsonArray, "TestEntity", config);
            string expectedComment = "\"\"\"This is a test entity description for MSSQL.\"\"\"";
            Assert.IsTrue(actualSchema.Contains(expectedComment, StringComparison.Ordinal), "Entity description should be present as a GraphQL comment for MSSQL.");
        }

        /// <summary>
        /// Description = null should not emit GraphQL description block.
        /// </summary>
        [TestMethod]
        public void TestEntityDescription_Null_NotInGraphQLSchema()
        {
            Entity entity = CreateEntityWithDescription(null);
            RuntimeConfig config = CreateRuntimeConfig(entity);
            string schema = Core.Generator.SchemaGenerator.Generate(
                [JsonDocument.Parse("{\"id\":1}")],
                "TestEntity",
                config);

            Assert.IsFalse(schema.Contains("Test entity description null", StringComparison.Ordinal), "Null description must not appear in schema.");
            Assert.IsTrue(schema.Contains("type TestEntity", StringComparison.Ordinal), "Type definition should still exist.");
        }

        /// <summary>
        /// Description = "" (empty) should not emit GraphQL description block.
        /// </summary>
        [TestMethod]
        public void TestEntityDescription_Empty_NotInGraphQLSchema()
        {
            Entity entity = CreateEntityWithDescription(string.Empty);
            RuntimeConfig config = CreateRuntimeConfig(entity);
            string schema = Core.Generator.SchemaGenerator.Generate(
                [JsonDocument.Parse("{\"id\":1}")],
                "TestEntity",
                config);

            Assert.IsFalse(schema.Contains("\"\"\"\"\"\"", StringComparison.Ordinal), "Empty description triple quotes should not be emitted.");
            Assert.IsTrue(schema.Contains("type TestEntity", StringComparison.Ordinal), "Type definition should still exist.");
        }

        /// <summary>
        /// Description = whitespace should not emit GraphQL description block.
        /// </summary>
        [TestMethod]
        public void TestEntityDescription_Whitespace_NotInGraphQLSchema()
        {
            Entity entity = CreateEntityWithDescription("   \t  ");
            RuntimeConfig config = CreateRuntimeConfig(entity);
            string schema = Core.Generator.SchemaGenerator.Generate(
                [JsonDocument.Parse("{\"id\":1}")],
                "TestEntity",
                config);

            Assert.IsFalse(schema.Contains("\"\"\"", StringComparison.Ordinal), "Whitespace-only description should not produce a GraphQL description block.");
            Assert.IsTrue(schema.Contains("type TestEntity", StringComparison.Ordinal), "Type definition should still exist.");
        }

        private static Entity CreateEntityWithDescription(string description)
        {
            EntitySource source = new("TestTable", EntitySourceType.Table, null, null);
            EntityGraphQLOptions gqlOptions = new("TestEntity", "TestEntities", true);
            EntityRestOptions restOptions = new(null, "/test", true);
            return new(
                source,
                gqlOptions,
                null,
                restOptions,
                [],
                null,
                null,
                null,
                false,
                null,
                Description: description
            );
        }

        private static RuntimeConfig CreateRuntimeConfig(Entity entity)
        {
            Dictionary<string, Entity> entityDict = new() { { "TestEntity", entity } };
            RuntimeEntities entities = new(entityDict);
            return new(
                "",
                new DataSource(DatabaseType.MSSQL, "", null),
                entities,
                null
            );
        }

        #endregion
    }
}
