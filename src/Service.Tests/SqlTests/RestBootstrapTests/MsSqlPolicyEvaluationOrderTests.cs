// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Humanizer;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.RestBootstrapTests
{
    /// <summary>
    /// SQL Server does not guarantee the evaluation order of AND-ed predicates. These tests validate that
    /// request filters are only applied to rows permitted by the database policy, so that rows outside the
    /// policy cannot change the outcome of a request.
    /// </summary>
    [TestClass, TestCategory(TestCategory.MSSQL)]
    public class MsSqlPolicyEvaluationOrderTests : SqlTestBase
    {
        private const string TABLE = "policy_order_items";
        private const string VIEW = "policy_order_view";
        private const string KEYED_VIEW = "policy_order_keyed_view";
        private const string PARENT = "policy_order_parent";
        private const string LINK_TABLE = "policy_order_links";
        private const string POLICY = "@item.tenant eq 1 or @item.label eq 'public'";

        // The row with id 2 is excluded by the policy, and its computed column cannot be evaluated.
        private const string CREATE_TABLE_QUERY =
            $"CREATE TABLE {TABLE} (id int PRIMARY KEY, tenant int NOT NULL, label nvarchar(20) NOT NULL, " +
            "note nvarchar(20) NOT NULL, num AS CONVERT(int, note)); " +
            $"INSERT {TABLE} (id, tenant, label, note) VALUES (1, 1, 'public', '7'), (2, 2, 'private', 'text'); " +
            $"CREATE TABLE {PARENT} (id int PRIMARY KEY); INSERT {PARENT} VALUES (1), (2); " +
            $"CREATE TABLE {LINK_TABLE} (parent_id int NOT NULL, item_num int NOT NULL, PRIMARY KEY (parent_id, item_num)); INSERT {LINK_TABLE} VALUES (1, 7);";

        private const string CREATE_VIEW_QUERY =
            $"EXEC('CREATE VIEW {VIEW} AS SELECT id, tenant, label, CONVERT(int, note) AS num FROM {TABLE}');" +
            $"EXEC('CREATE VIEW {KEYED_VIEW} AS SELECT id, tenant, label, CONVERT(int, note) AS num FROM {TABLE}');";

        private const string DROP_QUERY =
            $"DROP VIEW IF EXISTS {VIEW}; DROP VIEW IF EXISTS {KEYED_VIEW}; DROP TABLE IF EXISTS {TABLE};" +
            $"DROP TABLE IF EXISTS {PARENT}; DROP TABLE IF EXISTS {LINK_TABLE};";

        [TestInitialize]
        public async Task TestInitialize()
        {
            DatabaseEngine = TestCategory.MSSQL;
            await InitializeTestFixture(
                customQueries: new List<string> { DROP_QUERY, CREATE_TABLE_QUERY, CREATE_VIEW_QUERY },
                customEntities: new List<string[]>
                {
                    new[] { TABLE, TABLE },
                    new[] { VIEW, VIEW },
                    new[] { KEYED_VIEW, KEYED_VIEW },
                    new[] { PARENT, PARENT }
                },
                configureRuntime: ConfigurePolicy);
        }

        [TestCleanup]
        public async Task TestCleanup()
        {
            await _queryExecutor.ExecuteQueryAsync<object>(
                DROP_QUERY,
                parameters: null,
                dataReaderHandler: null,
                dataSourceName: string.Empty);
        }

        [DataTestMethod]
        [DataRow(TABLE, "?$filter=num ge 0", DisplayName = "Table filtered on computed column")]
        [DataRow(TABLE, "?$filter=num ge 0&$orderby=num&$first=1", DisplayName = "Table filtered, ordered and paginated")]
        [DataRow(VIEW, "?$filter=num ge 0", DisplayName = "View filtered on expression column")]
        public async Task RestFilterOnlyEvaluatesPermittedRows(string entity, string queryString)
        {
            await SetupAndRunRestApiTest(
                primaryKeyRoute: string.Empty,
                queryString: queryString,
                entityNameOrPath: entity,
                sqlQuery: $"SELECT * FROM {entity} WHERE id = 1 FOR JSON PATH, INCLUDE_NULL_VALUES",
                expectedStatusCode: HttpStatusCode.OK);
        }

        [DataTestMethod]
        [DataRow(TABLE, "num: { gte: 0 }", DisplayName = "Table filtered on computed column")]
        [DataRow(VIEW, "num: { gte: 0 }", DisplayName = "View filtered on expression column")]
        [DataRow(KEYED_VIEW, "num: { eq: 7 }", DisplayName = "View looked up by expression key")]
        public async Task GraphQLFilterOnlyEvaluatesPermittedRows(string entity, string filter)
        {
            string queryName = entity.Pluralize();
            JsonElement result = await ExecuteGraphQLRequestAsync(
                $"{{ {queryName}(filter: {{ {filter} }}) {{ items {{ id }} }} }}",
                queryName,
                isAuthenticated: false);

            SqlTestHelper.PerformTestEqualJsonStrings("[{\"id\":1}]", result.GetProperty("items").ToString());
        }

        [TestMethod]
        public async Task GraphQLManyToManyJoinOnlyEvaluatesPermittedRows()
        {
            string queryName = PARENT.Pluralize();
            JsonElement result = await ExecuteGraphQLRequestAsync(
                $"{{ {queryName} {{ items {{ children {{ items {{ id }} }} }} }} }}",
                queryName,
                isAuthenticated: false);

            SqlTestHelper.PerformTestEqualJsonStrings("[{\"children\":{\"items\":[{\"id\":1}]}},{\"children\":{\"items\":[]}}]", result.GetProperty("items").ToString());
        }

        [TestMethod]
        public async Task GraphQLNestedFilterOnlyEvaluatesPermittedRows()
        {
            string queryName = PARENT.Pluralize();
            JsonElement result = await ExecuteGraphQLRequestAsync(
                $"{{ {queryName}(filter: {{ owned: {{ num: {{ gte: 0 }} }} }}) {{ items {{ id }} }} }}",
                queryName,
                isAuthenticated: false);

            SqlTestHelper.PerformTestEqualJsonStrings("[{\"id\":1}]", result.GetProperty("items").ToString());
        }

        private static RuntimeConfig ConfigurePolicy(RuntimeConfig config)
        {
            Dictionary<string, Entity> entities = new(config.Entities.Entities);
            EntityAction read = new(EntityActionOperation.Read, Fields: null, Policy: new EntityActionPolicy(Database: POLICY));

            foreach (string name in new[] { TABLE, VIEW, KEYED_VIEW })
            {
                Entity entity = entities[name];

                if (name != TABLE)
                {
                    string key = name == VIEW ? "id" : "num";
                    entity = entity with { Source = entity.Source with { Type = EntitySourceType.View, KeyFields = new[] { key } } };
                }

                entities[name] = entity with
                {
                    Permissions = new[] { new EntityPermission(AuthorizationResolver.ROLE_ANONYMOUS, new[] { read }) }
                };
            }

            EntityRelationship children = new(
                Cardinality.Many,
                TargetEntity: TABLE,
                SourceFields: new[] { "id" },
                TargetFields: new[] { "num" },
                LinkingObject: LINK_TABLE,
                LinkingSourceFields: new[] { "parent_id" },
                LinkingTargetFields: new[] { "item_num" });
            EntityRelationship owned = new(
                Cardinality.Many,
                TargetEntity: TABLE,
                SourceFields: new[] { "id" },
                TargetFields: new[] { "tenant" },
                LinkingObject: null,
                LinkingSourceFields: null,
                LinkingTargetFields: null);
            entities[PARENT] = entities[PARENT] with
            {
                Permissions = new[] { new EntityPermission(AuthorizationResolver.ROLE_ANONYMOUS, new[] { new EntityAction(EntityActionOperation.Read, null, new()) }) },
                Relationships = new Dictionary<string, EntityRelationship> { ["children"] = children, ["owned"] = owned }
            };

            return config with { Entities = new RuntimeEntities(entities) };
        }
    }
}
