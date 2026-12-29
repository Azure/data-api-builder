// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Service.Tests.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySqlConnector;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    /// <summary>
    /// Runs MySQL LIKE predicates against the database with and without NO_BACKSLASH_ESCAPES.
    /// </summary>
    [TestClass, TestCategory(TestCategory.MYSQL)]
    public class MySqlLikeEscapeTests
    {
        /// <summary>
        /// Verifies wildcards and escape characters in a search value only match themselves.
        /// </summary>
        [DataTestMethod]
        [DataRow("Contains", "1_3", "|1_3|", "|1x3|", DisplayName = "contains underscore")]
        [DataRow("Contains", "5%0", "a5%0b", "a5xx0b", DisplayName = "contains percent")]
        [DataRow("StartsWith", "_a", "_abc", "xabc", DisplayName = "startswith underscore")]
        [DataRow("EndsWith", "c_", "abc_", "abcx", DisplayName = "endswith underscore")]
        [DataRow("Contains", "a!_b", "a!_b", "a_b", DisplayName = "contains escape character")]
        [DataRow("Contains", @"a\_b", @"a\_b", "a_b", DisplayName = "contains backslash")]
        public async Task LikePredicate_MatchesLiteralWildcards(string match, string search, string matching, string notMatching)
        {
            foreach (bool noBackslashEscapes in new[] { false, true })
            {
                Assert.IsTrue(await IsMatchAsync(match, search, matching, noBackslashEscapes), $"NO_BACKSLASH_ESCAPES: {noBackslashEscapes}");
                Assert.IsFalse(await IsMatchAsync(match, search, notMatching, noBackslashEscapes), $"NO_BACKSLASH_ESCAPES: {noBackslashEscapes}");
            }
        }

        private static async Task<bool> IsMatchAsync(string match, string search, string value, bool noBackslashEscapes)
        {
            MySqlConnectionStringBuilder connectionString = new(ConfigurationTests.GetConnectionStringFromEnvironmentConfig(TestCategory.MYSQL))
            {
                Pooling = false
            };
            await using MySqlConnection connection = new(connectionString.ConnectionString);
            await connection.OpenAsync();

            await using MySqlCommand command = connection.CreateCommand();
            command.CommandText = $"SET SESSION sql_mode = '{(noBackslashEscapes ? "NO_BACKSLASH_ESCAPES" : string.Empty)}'";
            await command.ExecuteNonQueryAsync();

            IQueryBuilder queryBuilder = new MySqlQueryBuilder();
            string pattern = SqlLikePattern.Create(Enum.Parse<LikeMatch>(match), search, queryBuilder.LikeEscapeCharacter);
            command.CommandText = $"SELECT {queryBuilder.BuildLikePredicate("@value", "@pattern")}";
            command.Parameters.AddWithValue("@value", value);
            command.Parameters.AddWithValue("@pattern", pattern);
            return Convert.ToBoolean(await command.ExecuteScalarAsync());
        }
    }
}
