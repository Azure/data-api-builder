// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.SqlTests.RestApiTests.Insert
{
    /// <summary>
    /// Database backed tests for the Create database policy on inserts which supply no column values.
    /// </summary>
    public abstract class EmptyInsertPolicyTestBase : SqlTestBase
    {
        private const string ALLOWED_ENTITY = "EmptyInsertAllowed";
        private const string DENIED_ENTITY = "EmptyInsertDenied";

        protected static Task InitializeEmptyInsertFixtureAsync()
        {
            return InitializeTestFixture(configureRuntime: config =>
            {
                Dictionary<string, Entity> entities = new(config.Entities)
                {
                    { ALLOWED_ENTITY, CreateEntity(ALLOWED_ENTITY, createPolicy: "1 eq 1") },
                    { DENIED_ENTITY, CreateEntity(DENIED_ENTITY, createPolicy: "1 eq 0") }
                };

                return config with { Entities = new(entities) };
            });
        }

        [TestMethod]
        public async Task RestEmptyInsertFollowsCreatePolicy()
        {
            int initialCount = await GetRowCountAsync();

            HttpResponseMessage denied = await HttpClient.PostAsJsonAsync($"api/{DENIED_ENTITY}", new { });

            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
            StringAssert.Contains(await denied.Content.ReadAsStringAsync(), "DatabasePolicyFailure");
            Assert.AreEqual(initialCount, await GetRowCountAsync());

            HttpResponseMessage allowed = await HttpClient.PostAsJsonAsync($"api/{ALLOWED_ENTITY}", new { });

            Assert.AreEqual(HttpStatusCode.Created, allowed.StatusCode);
            Assert.AreEqual(initialCount + 1, await GetRowCountAsync());
        }

        [TestMethod]
        public async Task GraphQLEmptyInsertFollowsCreatePolicy()
        {
            int initialCount = await GetRowCountAsync();

            string denied = await ExecuteCreateMutationAsync(DENIED_ENTITY);

            StringAssert.Contains(denied, "DatabasePolicyFailure");
            Assert.AreEqual(initialCount, await GetRowCountAsync());

            string allowed = await ExecuteCreateMutationAsync(ALLOWED_ENTITY);

            Assert.IsFalse(allowed.Contains("\"errors\""), allowed);
            Assert.AreEqual(initialCount + 1, await GetRowCountAsync());
        }

        private static async Task<string> ExecuteCreateMutationAsync(string entityName)
        {
            string query = $"mutation {{ create{entityName}(item: {{}}) {{ id }} }}";
            HttpResponseMessage response = await HttpClient.PostAsJsonAsync("graphql", new { query });
            return await response.Content.ReadAsStringAsync();
        }

        private static async Task<int> GetRowCountAsync()
        {
            string body = await HttpClient.GetStringAsync($"api/{ALLOWED_ENTITY}?$first=1000");
            return JsonDocument.Parse(body).RootElement.GetProperty("value").GetArrayLength();
        }

        private static Entity CreateEntity(string name, string createPolicy)
        {
            return new Entity(
                Source: new("default_with_function_table", EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new(name, $"{name}Items"),
                Permissions: new[]
                {
                    new EntityPermission(
                        Role: AuthorizationResolver.ROLE_ANONYMOUS,
                        Actions: new EntityAction[]
                        {
                            new(EntityActionOperation.Create, Fields: null, Policy: new(Database: createPolicy)),
                            new(EntityActionOperation.Read, Fields: null, Policy: new())
                        })
                },
                Relationships: null,
                Mappings: null);
        }
    }

    [TestClass, TestCategory(TestCategory.MSSQL)]
    public class MsSqlEmptyInsertPolicyTests : EmptyInsertPolicyTestBase
    {
        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.MSSQL;
            await InitializeEmptyInsertFixtureAsync();
        }
    }

    [TestClass, TestCategory(TestCategory.POSTGRESQL)]
    public class PostgreSqlEmptyInsertPolicyTests : EmptyInsertPolicyTestBase
    {
        [ClassInitialize]
        public static async Task SetupAsync(TestContext context)
        {
            DatabaseEngine = TestCategory.POSTGRESQL;
            await InitializeEmptyInsertFixtureAsync();
        }
    }
}
