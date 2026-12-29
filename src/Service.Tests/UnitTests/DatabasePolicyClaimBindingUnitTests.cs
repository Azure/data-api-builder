// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config.DatabasePrimitives;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Parsers;
using Azure.DataApiBuilder.Core.Resolvers;
using Azure.DataApiBuilder.Core.Services;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.Tests.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.OData.UriParser;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    /// <summary>
    /// Tests the complete database-policy claim binding path from an authenticated claim
    /// through OData AST creation and SQL/Cosmos query parameter collection.
    /// </summary>
    [TestClass]
    public class DatabasePolicyClaimBindingUnitTests
    {
        private const string ENTITY_NAME = AuthorizationHelpers.TEST_ENTITY;
        private const string ROLE_NAME = AuthorizationHelpers.TEST_ROLE;
        private const EntityActionOperation OPERATION = EntityActionOperation.Read;

        /// <summary>Verifies a configured policy with no parsed filter is audited and rejected in production.</summary>
        [DataTestMethod]
        [DataRow(HostMode.Development, "@item.&$top=1", DisplayName = "Development empty filter with top logs a warning")]
        [DataRow(HostMode.Production, "@item.&$top=1", DisplayName = "Production empty filter with top logs an error and fails")]
        [DataRow(HostMode.Development, "@item.&$skip=1", DisplayName = "Development empty filter with skip logs a warning")]
        [DataRow(HostMode.Production, "@item.&$skip=1", DisplayName = "Production empty filter with skip logs an error and fails")]
        [DataRow(HostMode.Development, "@item.&$orderby=id", DisplayName = "Development empty filter with orderby logs a warning")]
        [DataRow(HostMode.Production, "@item.&$orderby=id", DisplayName = "Production empty filter with orderby logs an error and fails")]
        [DataRow(HostMode.Development, "@item.&$select=id", DisplayName = "Development empty filter with select logs a warning")]
        [DataRow(HostMode.Production, "@item.&$select=id", DisplayName = "Production empty filter with select logs an error and fails")]
        [DataRow(HostMode.Development, "@item.&$top=1&$skip=1", DisplayName = "Development empty filter with multiple options logs a warning")]
        [DataRow(HostMode.Production, "@item.&$top=1&$skip=1", DisplayName = "Production empty filter with multiple options logs an error and fails")]
        public void ProcessAuthorizationPolicies_NullParsedPolicy_AuditsAccordingToHostMode(HostMode hostMode, string policy)
        {
            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                entityName: ENTITY_NAME, roleName: ROLE_NAME, operation: OPERATION, databasePolicy: policy);
            config = config with
            {
                Runtime = config.Runtime! with { Host = config.Runtime.Host! with { Mode = hostMode } }
            };
            Mock<ILogger<IAuthorizationResolver>> logger = new();
            AuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(config, logger.Object);
            DefaultHttpContext context = new();
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = ROLE_NAME;
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            TestSqlQueryStructure structure = new(metadataProvider.Object, resolver);

            ResolvedDatabasePolicy resolvedPolicy = resolver.ResolveDBPolicy(ENTITY_NAME, ROLE_NAME, OPERATION, context);
            Assert.IsFalse(string.IsNullOrWhiteSpace(resolvedPolicy.Policy));
            Assert.IsNull(AuthorizationPolicyHelpers.GetDBPolicyClauseForQueryStructure(
                resolvedPolicy,
                ENTITY_NAME,
                $"{ENTITY_NAME}.{metadataProvider.Object.EntityToDatabaseObject[ENTITY_NAME].FullName}",
                metadataProvider.Object));

            if (hostMode == HostMode.Production)
            {
                DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                    AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(OPERATION, structure, context, resolver, metadataProvider.Object));
                Assert.AreEqual(HttpStatusCode.Forbidden, exception.StatusCode);
                Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DatabasePolicyFailure, exception.SubStatusCode);
            }
            else
            {
                AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(OPERATION, structure, context, resolver, metadataProvider.Object);
            }

            var log = logger.Invocations.Single(invocation => invocation.Method.Name == nameof(ILogger.Log));
            Assert.AreEqual(hostMode == HostMode.Development ? LogLevel.Warning : LogLevel.Error, log.Arguments[0]);
            Dictionary<string, object?> audit = ((IEnumerable<KeyValuePair<string, object?>>)log.Arguments[2])
                .ToDictionary(property => property.Key, property => property.Value);
            Assert.AreEqual(ENTITY_NAME, audit["Entity"]);
            Assert.AreEqual(ROLE_NAME, audit["Role"]);
            Assert.AreEqual(OPERATION, audit["Operation"]);
            Assert.AreEqual(policy, audit["PolicyText"]);
            Assert.AreEqual(false, audit["DbPolicyApplied"]);
            Assert.AreEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policy))), audit["PredicateHash"]);
            Assert.IsFalse(string.IsNullOrWhiteSpace((string)audit["Reason"]!));
            AssertParameterValues(structure);
        }

        /// <summary>Verifies unconfigured and valid policies remain unaffected by the parsed-filter guard.</summary>
        [DataTestMethod]
        [DataRow(HostMode.Development, null, DisplayName = "Development missing policy is allowed")]
        [DataRow(HostMode.Production, null, DisplayName = "Production missing policy is allowed")]
        [DataRow(HostMode.Development, "", DisplayName = "Development empty policy is allowed")]
        [DataRow(HostMode.Production, "", DisplayName = "Production empty policy is allowed")]
        [DataRow(HostMode.Development, "@item.intCol eq 1", DisplayName = "Development valid policy is applied")]
        [DataRow(HostMode.Production, "@item.intCol eq 1", DisplayName = "Production valid policy is applied")]
        public void ProcessAuthorizationPolicies_UnconfiguredOrValidPolicy_DoesNotAudit(HostMode hostMode, string policy)
        {
            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                entityName: ENTITY_NAME, roleName: ROLE_NAME, operation: OPERATION, databasePolicy: policy);
            config = config with
            {
                Runtime = config.Runtime! with { Host = config.Runtime.Host! with { Mode = hostMode } }
            };
            Mock<ILogger<IAuthorizationResolver>> logger = new();
            AuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(config, logger.Object);
            DefaultHttpContext context = new();
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = ROLE_NAME;
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            TestSqlQueryStructure structure = new(metadataProvider.Object, resolver);

            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(OPERATION, structure, context, resolver, metadataProvider.Object);

            logger.VerifyNoOtherCalls();
            if (!string.IsNullOrEmpty(policy))
            {
                Assert.AreEqual("([intCol] = @param0)", structure.GetDbPolicyForOperation(OPERATION));
                AssertParameterValues(structure, 1);
            }
            else
            {
                Assert.IsTrue(string.IsNullOrEmpty(structure.GetDbPolicyForOperation(OPERATION)));
                AssertParameterValues(structure);
            }
        }

        /// <summary>
        /// Verifies that encoded and literal syntax remains claim data throughout the complete
        /// SQL and Cosmos policy pipelines.
        /// </summary>
        [DataTestMethod]
        [DataRow("alice%27 or 1 eq 1 or %27", DisplayName = "Percent-encoded quote")]
        [DataRow("alice%2527 or 1 eq 1 or %2527", DisplayName = "Double-encoded quote")]
        [DataRow("alice%252527 or 1 eq 1 or %27", DisplayName = "Mixed nested encodings")]
        [DataRow("alice' or 1 eq 1 or '", DisplayName = "Literal quote")]
        [DataRow("50% complete", DisplayName = "Legitimate percent character")]
        public void StringClaim_RemainsBoundParameterAcrossSqlAndCosmos(string claimValue)
        {
            const string policy = "@item.textCol eq @claims.value";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", claimValue, ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("([textCol] = @param0)", sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, claimValue);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual("(c.textCol = @param0)", cosmosPredicate);
            AssertParameterValues(cosmosStructure, claimValue);
        }

        /// <summary>
        /// Verifies a policy on the root Cosmos model uses the container alias directly instead
        /// of producing an invalid path with an empty column segment, such as <c>c..textCol</c>.
        /// </summary>
        [TestMethod]
        public void CosmosRootPolicyPath_DoesNotAppendEmptyColumnSegment()
        {
            const string claimValue = "Mars";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                "@item.textCol eq @claims.value",
                new Claim("value", claimValue, ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            EntityDbPolicyCosmosModel rootPath = new(
                Path: CosmosQueryStructure.COSMOSDB_CONTAINER_DEFAULT_ALIAS,
                EntityName: "PlanetAlias");
            EntityDbPolicyCosmosModel nestedPath = new(
                Path: CosmosQueryStructure.COSMOSDB_CONTAINER_DEFAULT_ALIAS,
                EntityName: "Character",
                ColumnName: "character");

            string rootPrefix = AuthorizationPolicyHelpers.GetCosmosPolicyPathPrefix(rootPath);
            string predicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor(rootPrefix, cosmosStructure));

            Assert.AreEqual("c", rootPrefix);
            Assert.AreEqual("c.character", AuthorizationPolicyHelpers.GetCosmosPolicyPathPrefix(nestedPath));
            Assert.AreEqual("(c.textCol = @param0)", predicate);
            AssertParameterValues(cosmosStructure, claimValue);
        }

        /// <summary>
        /// Verifies aliases in root and unary Boolean positions are replaced throughout the AST
        /// and generate executable, parameterized predicates for both SQL and Cosmos DB.
        /// </summary>
        [DataTestMethod]
        [DataRow("@claims.value", "true", "(@param0 = @param1)", DisplayName = "Root Boolean claim")]
        [DataRow("not @claims.value", "false", "(NOT (@param0 = @param1) )", DisplayName = "Unary Boolean claim")]
        public void BooleanClaim_InRootOrUnaryPosition_IsResolvedAcrossSqlAndCosmos(
            string policy,
            string claimValue,
            string expectedPredicate)
        {
            bool expectedValue = bool.Parse(claimValue);
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", claimValue, ClaimValueTypes.Boolean));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual(expectedPredicate, sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, expectedValue, true);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual(expectedPredicate, cosmosPredicate);
            AssertParameterValues(cosmosStructure, expectedValue, true);
        }

        /// <summary>
        /// Verifies aliases remain resolved when Boolean predicates are nested under logical operators.
        /// </summary>
        [TestMethod]
        public void BooleanClaims_InNestedLogicalExpression_AreResolvedAcrossSqlAndCosmos()
        {
            const string policy = "@claims.first and not @claims.second";
            const string expectedPredicate = "((@param0 = @param1) AND (NOT (@param2 = @param3) ))";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("first", "true", ClaimValueTypes.Boolean),
                new Claim("second", "false", ClaimValueTypes.Boolean));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual(expectedPredicate, sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, true, true, false, true);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual(expectedPredicate, cosmosPredicate);
            AssertParameterValues(cosmosStructure, true, true, false, true);
        }

        /// <summary>
        /// Verifies ordinary comparison predicates are not rewritten as comparisons to Boolean true.
        /// </summary>
        [TestMethod]
        public void StaticComparisonPolicy_RemainsValidAcrossSqlAndCosmos()
        {
            const string policy = "@item.intCol ne 6 and @item.doubleCol gt 0";
            const string expectedSqlPredicate = "(([intCol] != @param0) AND ([doubleCol] > @param1))";
            const string expectedCosmosPredicate = "((c.intCol != @param0) AND (c.doubleCol > @param1))";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(policy);
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual(expectedSqlPredicate, sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, 6, 0d);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual(expectedCosmosPredicate, cosmosPredicate);
            AssertParameterValues(cosmosStructure, 6, 0d);
        }

        /// <summary>
        /// Verifies a bare Boolean claim can be combined with an ordinary comparison without
        /// rewriting the comparison predicate as "predicate equals true".
        /// </summary>
        [TestMethod]
        public void BooleanClaim_CombinedWithComparison_OnlyNormalizesBareClaim()
        {
            const string policy = "@item.intCol ne 6 and @claims.allowed";
            const string expectedSqlPredicate = "(([intCol] != @param0) AND (@param1 = @param2))";
            const string expectedCosmosPredicate = "((c.intCol != @param0) AND (@param1 = @param2))";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("allowed", "true", ClaimValueTypes.Boolean));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual(expectedSqlPredicate, sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, 6, true, true);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual(expectedCosmosPredicate, cosmosPredicate);
            AssertParameterValues(cosmosStructure, 6, true, true);
        }

        /// <summary>
        /// Verifies string claims are promoted to the target column's numeric type before
        /// SQL and Cosmos parameters are created.
        /// </summary>
        [TestMethod]
        public void StringClaim_IsPromotedToNumericColumnType()
        {
            const string policy = "@item.intCol eq @claims.value";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", "42", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("([intCol] = @param0)", sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, 42);
            Assert.AreEqual(DbType.Int32, sqlStructure.Parameters["@param0"].DbType);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual("(c.intCol = @param0)", cosmosPredicate);
            AssertParameterValues(cosmosStructure, 42);
        }

        /// <summary>
        /// Verifies null claims remain typed null AST constants and do not create provider parameters.
        /// </summary>
        [TestMethod]
        public void NullClaim_ProducesNullPredicateWithoutParameter()
        {
            const string policy = "@item.textCol eq @claims.value";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", "null", JsonClaimValueTypes.JsonNull));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("([textCol] IS NULL)", sqlStructure.GetDbPolicyForOperation(OPERATION));
            Assert.AreEqual(0, sqlStructure.Parameters.Count);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual("(c.textCol IS NULL)", cosmosPredicate);
            Assert.AreEqual(0, cosmosStructure.Parameters.Count);
        }

        /// <summary>
        /// Verifies non-finite floating-point claims fail before either query structure can
        /// collect a provider parameter.
        /// </summary>
        [DataTestMethod]
        [DataRow("NaN")]
        [DataRow("Infinity")]
        [DataRow("-Infinity")]
        [DataRow("1e9999")]
        public void NonFiniteDoubleClaim_FailsBeforeParameterCollection(string claimValue)
        {
            const string policy = "@item.doubleCol eq @claims.value";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", claimValue, ClaimValueTypes.Double));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                    OPERATION,
                    sqlStructure,
                    context,
                    resolver,
                    metadataProvider.Object));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.UnsupportedClaimValueType, exception.SubStatusCode);
            Assert.AreEqual(0, sqlStructure.Parameters.Count);
        }

        /// <summary>
        /// Verifies resolved policies own a read-only snapshot, including the shared empty value.
        /// </summary>
        [TestMethod]
        public void ResolvedPolicyClaimValues_AreImmutableSnapshots()
        {
            Dictionary<string, object?> source = new() { ["@claim"] = "original" };
            ResolvedDatabasePolicy policy = new("value eq @claim", source);
            source["@claim"] = "modified";

            Assert.AreEqual("original", policy.ClaimValues["@claim"]);
            Assert.IsInstanceOfType<IDictionary<string, object?>>(ResolvedDatabasePolicy.Empty.ClaimValues);
            IDictionary<string, object?> emptyValues = (IDictionary<string, object?>)ResolvedDatabasePolicy.Empty.ClaimValues;
            Assert.ThrowsException<NotSupportedException>(() => emptyValues.Add("@claim", "value"));
        }

        /// <summary>
        /// Verifies a delimited contains policy folds the claim and delimiters into one bound
        /// parameter: a LIKE pattern for SQL and a CONTAINS search value for Cosmos DB.
        /// </summary>
        [TestMethod]
        public void DelimitedContainsClaim_IsBoundAsSingleParameterAcrossSqlAndCosmos()
        {
            const string policy = "contains(@item.textCol, concat(concat('|', @claims.value), '|'))";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", "123456", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("([textCol] LIKE @param0 ESCAPE '\\')", sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, "%|123456|%");
            Assert.AreEqual(-1, sqlStructure.Parameters["@param0"].Length);

            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);
            string cosmosPredicate = filterClause.Expression.Accept(
                new ODataASTCosmosVisitor("c", cosmosStructure));

            Assert.AreEqual("CONTAINS(c.textCol, @param0)", cosmosPredicate);
            AssertParameterValues(cosmosStructure, "|123456|");
        }

        /// <summary>
        /// Verifies LIKE wildcards and quotes in a claim are escaped and stay inside the bound
        /// parameter for each supported string function.
        /// </summary>
        [DataTestMethod]
        [DataRow("contains", "%50\\%\\_\\[x\\]' or 1 eq 1%", DisplayName = "contains")]
        [DataRow("startswith", "50\\%\\_\\[x\\]' or 1 eq 1%", DisplayName = "startswith")]
        [DataRow("endswith", "%50\\%\\_\\[x\\]' or 1 eq 1", DisplayName = "endswith")]
        public void StringFunctionClaim_EscapesLikeWildcards(string function, string expectedPattern)
        {
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                $"{function}(@item.textCol, @claims.value)",
                new Claim("value", "50%_[x]' or 1 eq 1", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("([textCol] LIKE @param0 ESCAPE '\\')", sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, expectedPattern);
        }

        /// <summary>
        /// Verifies MySQL uses its own escape character in both the pattern and the predicate.
        /// </summary>
        [DataTestMethod]
        [DataRow("contains", @"%50!%!_![x!]!!\%", DisplayName = "contains")]
        [DataRow("startswith", @"50!%!_![x!]!!\%", DisplayName = "startswith")]
        [DataRow("endswith", @"%50!%!_![x!]!!\", DisplayName = "endswith")]
        public void StringFunctionClaim_UsesExplicitEscapeCharacterForMySql(string function, string expectedPattern)
        {
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                $"{function}(@item.textCol, @claims.value)",
                new Claim("value", @"50%_[x]!\", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider(DatabaseType.MySQL);

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual("(`textCol` LIKE @param0 ESCAPE '!')", sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, expectedPattern);
        }

        /// <summary>
        /// Verifies the SQL Server read path adds ESCAPE to GraphQL LIKE predicates without
        /// adding a second one to policy and $filter predicates that already have it.
        /// </summary>
        [DataTestMethod]
        [DataRow(@"([title] LIKE @param10)", @"([title] LIKE @param10 ESCAPE '\')", DisplayName = "No ESCAPE")]
        [DataRow(@"([title] LIKE @param10 ESCAPE '\')", @"([title] LIKE @param10 ESCAPE '\')", DisplayName = "Existing ESCAPE")]
        [DataRow(
            @"([textCol] LIKE @param0 ESCAPE '\') AND ([title] NOT LIKE @param1)",
            @"([textCol] LIKE @param0 ESCAPE '\') AND ([title] NOT LIKE @param1 ESCAPE '\')",
            DisplayName = "Mixed")]
        public void MsSqlLikeEscape_IsAddedOnce(string predicate, string expected)
        {
            Assert.AreEqual(expected, MsSqlQueryBuilder.AddEscapeToLikeClauses(predicate));
        }

        /// <summary>
        /// Verifies a string function combined with a comparison is not rewritten as a comparison
        /// to Boolean true.
        /// </summary>
        [TestMethod]
        public void ContainsClaim_CombinedWithComparison_RemainsPredicate()
        {
            const string policy = "@item.intCol ne 6 and contains(@item.textCol, @claims.value)";
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", "abc", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();

            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);
            AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                OPERATION,
                sqlStructure,
                context,
                resolver,
                metadataProvider.Object);

            Assert.AreEqual(
                "(([intCol] != @param0) AND ([textCol] LIKE @param1 ESCAPE '\\'))",
                sqlStructure.GetDbPolicyForOperation(OPERATION));
            AssertParameterValues(sqlStructure, 6, "%abc%");
        }

        /// <summary>
        /// Verifies unsupported string function shapes fail closed before any parameter is collected.
        /// </summary>
        [DataTestMethod]
        [DataRow("contains(@claims.value, 'x')", "value", DisplayName = "Claim as searched value")]
        [DataRow("contains(@item.textCol, @item.textCol)", "value", DisplayName = "Field as search value")]
        [DataRow("contains(@item.textCol, @claims.value)", null, DisplayName = "Null claim")]
        [DataRow("contains(@item.textCol, @claims.value)", "", DisplayName = "Empty claim")]
        [DataRow("startswith(@item.textCol, @claims.value)", "", DisplayName = "Empty claim with startswith")]
        [DataRow("contains(@item.textCol, '')", "value", DisplayName = "Empty constant")]
        [DataRow("tolower(@item.textCol) eq @claims.value", "value", DisplayName = "Unsupported function")]
        [DataRow("contains(@item.textCol, @claims.value) eq true", "value", DisplayName = "Function compared to a value")]
        [DataRow("(not contains(@item.textCol, @claims.value)) eq true", "value", DisplayName = "Negated function compared to a value")]
        [DataRow("true eq (not contains(@item.textCol, @claims.value))", "value", DisplayName = "Value compared to a negated function")]
        [DataRow("(contains(@item.textCol, @claims.value) and @item.intCol eq 1) eq true", "value", DisplayName = "Function inside and compared to a value")]
        [DataRow("(@item.intCol eq 1 or not contains(@item.textCol, @claims.value)) ne false", "value", DisplayName = "Negated function inside or compared to a value")]
        public void UnsupportedStringFunctionPolicy_FailsClosed(string policy, string? claimValue)
        {
            Claim claim = claimValue is null
                ? new Claim("value", "null", JsonClaimValueTypes.JsonNull)
                : new Claim("value", claimValue, ClaimValueTypes.String);
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(policy, claim);
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);

            Assert.ThrowsException<DataApiBuilderException>(() =>
                AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                    OPERATION,
                    sqlStructure,
                    context,
                    resolver,
                    metadataProvider.Object));
            Assert.AreEqual(0, sqlStructure.Parameters.Count);
        }

        /// <summary>
        /// Verifies rejected string function policies fail the authorization check for Cosmos DB.
        /// </summary>
        [DataTestMethod]
        [DataRow("contains(@claims.value, 'x')", "value", DisplayName = "Claim as searched value")]
        [DataRow("contains(@item.textCol, @item.textCol)", "value", DisplayName = "Field as search value")]
        [DataRow("contains(@item.textCol, @claims.value)", null, DisplayName = "Null claim")]
        [DataRow("contains(@item.textCol, @claims.value)", "", DisplayName = "Empty claim")]
        [DataRow("contains(@item.textCol, @claims.value) eq true", "value", DisplayName = "Function compared to a value")]
        [DataRow("(not contains(@item.textCol, @claims.value)) eq true", "value", DisplayName = "Negated function compared to a value")]
        [DataRow("true eq (not contains(@item.textCol, @claims.value))", "value", DisplayName = "Value compared to a negated function")]
        [DataRow("(contains(@item.textCol, @claims.value) and @item.intCol eq 1) eq true", "value", DisplayName = "Function inside and compared to a value")]
        [DataRow("(@item.intCol eq 1 or not contains(@item.textCol, @claims.value)) ne false", "value", DisplayName = "Negated function inside or compared to a value")]
        public void UnsupportedStringFunctionPolicy_FailsAuthorizationForCosmos(string policy, string? claimValue)
        {
            Claim claim = claimValue is null
                ? new Claim("value", "null", JsonClaimValueTypes.JsonNull)
                : new Claim("value", claimValue, ClaimValueTypes.String);
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(policy, claim);
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            FilterClause filterClause = ResolveFilterClause(resolver, context, metadataProvider.Object);
            TestQueryStructure cosmosStructure = new(metadataProvider.Object, resolver);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                AuthorizationPolicyHelpers.GetCosmosPolicyPredicate(filterClause, "c", cosmosStructure));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed, exception.SubStatusCode);
            Assert.AreEqual(0, cosmosStructure.Parameters.Count);
        }

        /// <summary>
        /// Verifies string functions are rejected for DWSQL.
        /// </summary>
        [TestMethod]
        public void StringFunctionPolicy_IsRejectedForDwSql()
        {
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                "not contains(@item.textCol, @claims.value)",
                new Claim("value", "_", ClaimValueTypes.String));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider(DatabaseType.DWSQL);
            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                    OPERATION,
                    sqlStructure,
                    context,
                    resolver,
                    metadataProvider.Object));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed, exception.SubStatusCode);
        }

        /// <summary>
        /// Verifies a numeric claim in a string function gives a clear error.
        /// </summary>
        [DataTestMethod]
        [DataRow("contains(@item.textCol, @claims.value)", ClaimValueTypes.Integer32, DisplayName = "Integer32 search value")]
        [DataRow("contains(@item.textCol, @claims.value)", ClaimValueTypes.Integer64, DisplayName = "Integer64 search value")]
        [DataRow("contains(@item.textCol, concat(concat('|', @claims.value), '|'))", ClaimValueTypes.Integer32, DisplayName = "Integer32 in concat")]
        [DataRow("contains(@item.textCol, concat(concat('|', @claims.value), '|'))", ClaimValueTypes.Integer64, DisplayName = "Integer64 in concat")]
        public void NumericClaimInStringFunction_FailsWithClearError(string policy, string claimType)
        {
            (AuthorizationResolver resolver, DefaultHttpContext context) = CreateAuthorizationContext(
                policy,
                new Claim("value", "123456", claimType));
            Mock<ISqlMetadataProvider> metadataProvider = CreateMetadataProvider();
            TestSqlQueryStructure sqlStructure = new(metadataProvider.Object, resolver);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                AuthorizationPolicyHelpers.ProcessAuthorizationPolicies(
                    OPERATION,
                    sqlStructure,
                    context,
                    resolver,
                    metadataProvider.Object));

            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.AuthorizationCheckFailed, exception.SubStatusCode);
            StringAssert.Contains(exception.Message, "must be strings");
            Assert.AreEqual(0, sqlStructure.Parameters.Count);
        }

        private static FilterClause ResolveFilterClause(
            AuthorizationResolver resolver,
            DefaultHttpContext context,
            ISqlMetadataProvider metadataProvider)
        {
            ResolvedDatabasePolicy resolvedPolicy = resolver.ResolveDBPolicy(
                ENTITY_NAME,
                ROLE_NAME,
                OPERATION,
                context);

            return AuthorizationPolicyHelpers.GetDBPolicyClauseForQueryStructure(
                resolvedPolicy,
                ENTITY_NAME,
                $"{ENTITY_NAME}.{metadataProvider.EntityToDatabaseObject[ENTITY_NAME].FullName}",
                metadataProvider)!;
        }

        private static (AuthorizationResolver Resolver, DefaultHttpContext Context) CreateAuthorizationContext(
            string policy,
            params Claim[] claims)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: ENTITY_NAME,
                roleName: ROLE_NAME,
                operation: OPERATION,
                databasePolicy: policy);
            AuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            ClaimsIdentity identity = new(
                claims,
                authenticationType: "TestAuth",
                nameType: ClaimTypes.Name,
                roleType: ClaimTypes.Role);
            DefaultHttpContext context = new()
            {
                User = new ClaimsPrincipal(identity)
            };
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = ROLE_NAME;

            return (resolver, context);
        }

        private static Mock<ISqlMetadataProvider> CreateMetadataProvider(DatabaseType databaseType = DatabaseType.MSSQL)
        {
            SourceDefinition sourceDefinition = new();
            sourceDefinition.Columns.Add("id", new ColumnDefinition(typeof(int)) { DbType = DbType.Int32 });
            sourceDefinition.Columns.Add("flag", new ColumnDefinition(typeof(bool)) { DbType = DbType.Boolean });
            sourceDefinition.Columns.Add("textCol", new ColumnDefinition(typeof(string)) { DbType = DbType.String });
            sourceDefinition.Columns.Add("intCol", new ColumnDefinition(typeof(int)) { DbType = DbType.Int32 });
            sourceDefinition.Columns.Add("doubleCol", new ColumnDefinition(typeof(double)) { DbType = DbType.Double });
            sourceDefinition.PrimaryKey.Add("id");

            DatabaseObject databaseObject = new DatabaseTable(schemaName: "dbo", tableName: "PolicyTable");
            Dictionary<string, DatabaseObject> entities = new()
            {
                [ENTITY_NAME] = databaseObject
            };

            Mock<ISqlMetadataProvider> metadataProvider = new();
            metadataProvider.SetupGet(provider => provider.EntityToDatabaseObject).Returns(entities);
            metadataProvider.Setup(provider => provider.GetEntityNamesAndDbObjects()).Returns(entities);
            metadataProvider.Setup(provider => provider.GetLinkingEntities())
                .Returns(new Dictionary<string, Entity>());
            metadataProvider.Setup(provider => provider.GetSourceDefinition(ENTITY_NAME)).Returns(sourceDefinition);
            metadataProvider.Setup(provider => provider.GetDatabaseType()).Returns(databaseType);
            IQueryBuilder queryBuilder = databaseType switch
            {
                DatabaseType.DWSQL => new DwSqlQueryBuilder(),
                DatabaseType.MySQL => new MySqlQueryBuilder(),
                _ => new MsSqlQueryBuilder()
            };
            metadataProvider.Setup(provider => provider.GetQueryBuilder()).Returns(queryBuilder);

            string? exposedName;
            metadataProvider
                .Setup(provider => provider.TryGetExposedColumnName(It.IsAny<string>(), It.IsAny<string>(), out exposedName))
                .Callback(new ColumnNameCallback((string _, string column, out string? name) => name = column))
                .Returns(true);

            string? backingName;
            metadataProvider
                .Setup(provider => provider.TryGetBackingColumn(It.IsAny<string>(), It.IsAny<string>(), out backingName))
                .Callback(new ColumnNameCallback((string _, string column, out string? name) => name = column))
                .Returns(true);

            ODataParser parser = new();
            parser.BuildModel(metadataProvider.Object);
            metadataProvider.Setup(provider => provider.GetODataParser()).Returns(parser);
            return metadataProvider;
        }

        private static void AssertParameterValues(BaseQueryStructure structure, params object?[] expectedValues)
        {
            object?[] actualValues = structure.Parameters.Values
                .Select(parameter => parameter.Value)
                .ToArray();
            CollectionAssert.AreEqual(expectedValues, actualValues);
        }

        private delegate void ColumnNameCallback(string entity, string column, out string? name);

        private sealed class TestSqlQueryStructure : BaseSqlQueryStructure
        {
            public TestSqlQueryStructure(
                ISqlMetadataProvider metadataProvider,
                IAuthorizationResolver authorizationResolver)
                : base(
                    metadataProvider,
                    authorizationResolver,
                    gQLFilterParser: null!,
                    entityName: ENTITY_NAME)
            {
            }
        }

        private sealed class TestQueryStructure : BaseQueryStructure
        {
            public TestQueryStructure(
                ISqlMetadataProvider metadataProvider,
                IAuthorizationResolver authorizationResolver)
                : base(
                    metadataProvider,
                    authorizationResolver,
                    gQLFilterParser: null!,
                    entityName: ENTITY_NAME)
            {
            }
        }
    }
}
