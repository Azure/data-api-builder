// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Auth;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Service.Exceptions;
using Azure.DataApiBuilder.Service.Tests.Authentication.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Azure.DataApiBuilder.Service.Tests.Authorization
{
    [TestClass]
    public class AuthorizationResolverUnitTests
    {
        private const string TEST_ENTITY = "SampleEntity";
        private const string TEST_ROLE = "Writer";
        private const EntityActionOperation TEST_OPERATION = EntityActionOperation.Create;
        private const string TEST_AUTHENTICATION_TYPE = "TestAuth";
        private const string TEST_CLAIMTYPE_NAME = "TestName";

        [DataTestMethod]
        [DataRow(EntityActionOperation.Create)]
        [DataRow(EntityActionOperation.All)]
        public void MySqlCreatePolicyIsRejectedDuringPermissionSetup(EntityActionOperation operation)
        {
            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                operation: operation, databasePolicy: "@item.col1 eq 1", dbType: DatabaseType.MySQL);

            DataApiBuilderException error = Assert.ThrowsException<DataApiBuilderException>(
                () => AuthorizationHelpers.InitAuthorizationResolver(config));
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.ConfigValidationError, error.SubStatusCode);
            StringAssert.Contains(error.Message, "The Create action");
        }

        /// <summary>Verifies empty resolved policies emit an audit log and fail closed only in production.</summary>
        [DataTestMethod]
        [DataRow(HostMode.Development, EntityActionOperation.Read, "@item.", DisplayName = "Empty Predicate in Development read logs a warning")]
        [DataRow(HostMode.Development, EntityActionOperation.Update, "@item.", DisplayName = "Empty Predicate in Development update logs a warning")]
        [DataRow(HostMode.Development, EntityActionOperation.Delete, "@item.", DisplayName = "Empty Predicate in Development delete logs a warning")]
        [DataRow(HostMode.Production, EntityActionOperation.Read, "@item.", DisplayName = "Empty Predicate in Production read logs an error and fails")]
        [DataRow(HostMode.Production, EntityActionOperation.Update, "@item.", DisplayName = "Empty Predicate in Production update logs an error and fails")]
        [DataRow(HostMode.Production, EntityActionOperation.Delete, "@item.", DisplayName = "Empty Predicate in Production delete logs an error and fails")]
        [DataRow(HostMode.Development, EntityActionOperation.Read, "@item. @item.", DisplayName = "Empty Predicate in Development whitespace predicate logs a warning")]
        [DataRow(HostMode.Production, EntityActionOperation.Read, "@item. @item.", DisplayName = "Empty Predicate in Production whitespace predicate logs an error and fails")]
        public void ResolveDBPolicy_EmptyPredicate_AuditsAccordingToHostMode(
            HostMode hostMode, EntityActionOperation operation, string configuredPolicy)
        {
            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                roleName: TEST_ROLE, operation: operation, databasePolicy: configuredPolicy);
            config = config with
            {
                Runtime = config.Runtime! with { Host = config.Runtime.Host! with { Mode = hostMode } }
            };
            Mock<ILogger<IAuthorizationResolver>> logger = new();
            AuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(config, logger.Object);
            DefaultHttpContext context = new();
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = TEST_ROLE;

            if (hostMode == HostMode.Development)
            {
                ResolvedDatabasePolicy resolved = resolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, operation, context);
                Assert.IsTrue(string.IsNullOrWhiteSpace(resolved.Policy));
                Assert.AreEqual(0, resolved.ClaimValues.Count);
            }
            else
            {
                DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                    resolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, operation, context));
                Assert.AreEqual(HttpStatusCode.Forbidden, exception.StatusCode);
                Assert.AreEqual(DataApiBuilderException.SubStatusCodes.DatabasePolicyFailure, exception.SubStatusCode);
                Assert.AreEqual(DataApiBuilderException.AUTHORIZATION_FAILURE, exception.Message);
            }

            var log = logger.Invocations.Single(invocation => invocation.Method.Name == nameof(ILogger.Log));
            Assert.AreEqual(hostMode == HostMode.Development ? LogLevel.Warning : LogLevel.Error, log.Arguments[0]);
            Dictionary<string, object?> audit = ((IEnumerable<KeyValuePair<string, object?>>)log.Arguments[2])
                .ToDictionary(property => property.Key, property => property.Value);
            Assert.AreEqual(TEST_ENTITY, audit["Entity"]);
            Assert.AreEqual(TEST_ROLE, audit["Role"]);
            Assert.AreEqual(operation, audit["Operation"]);
            Assert.AreEqual(configuredPolicy, audit["PolicyText"]);
            Assert.AreEqual(false, audit["DbPolicyApplied"]);
            Assert.AreEqual(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configuredPolicy))),
                audit["PredicateHash"]);
            StringAssert.Contains((string)audit["Reason"]!, "compiled to an empty predicate");
        }

        /// <summary>Verifies valid or unconfigured policies do not produce false fail-open audit logs.</summary>
        [DataTestMethod]
        [DataRow(HostMode.Development, null, "", DisplayName = "ResolveDBPolicy Development missing policy does not log")]
        [DataRow(HostMode.Production, null, "", DisplayName = "ResolveDBPolicy Production missing policy does not log")]
        [DataRow(HostMode.Development, "", "", DisplayName = "ResolveDBPolicy Development empty policy does not log")]
        [DataRow(HostMode.Production, "", "", DisplayName = "ResolveDBPolicy Production empty policy does not log")]
        [DataRow(HostMode.Development, "   ", "", DisplayName = "ResolveDBPolicy Development whitespace configuration does not log")]
        [DataRow(HostMode.Production, "   ", "", DisplayName = "ResolveDBPolicy Production whitespace configuration does not log")]
        [DataRow(HostMode.Development, "@item.col1 eq 1", "col1 eq 1", DisplayName = "ResolveDBPolicy Development valid policy does not log")]
        [DataRow(HostMode.Production, "@item.col1 eq 1", "col1 eq 1", DisplayName = "ResolveDBPolicy Production valid policy does not log")]
        public void ResolveDBPolicy_ValidOrUnconfiguredPolicy_DoesNotAudit(
            HostMode hostMode, string? configuredPolicy, string expectedPolicy)
        {
            RuntimeConfig config = AuthorizationHelpers.InitRuntimeConfig(
                roleName: TEST_ROLE, operation: EntityActionOperation.Read, databasePolicy: configuredPolicy);
            config = config with
            {
                Runtime = config.Runtime! with { Host = config.Runtime.Host! with { Mode = hostMode } }
            };
            Mock<ILogger<IAuthorizationResolver>> logger = new();
            AuthorizationResolver resolver = AuthorizationHelpers.InitAuthorizationResolver(config, logger.Object);
            DefaultHttpContext context = new();
            context.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER] = TEST_ROLE;

            ResolvedDatabasePolicy resolved = resolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, EntityActionOperation.Read, context);

            Assert.AreEqual(expectedPolicy, resolved.Policy);
            Assert.AreEqual(0, resolved.ClaimValues.Count);
            logger.VerifyNoOtherCalls();
        }

        [TestMethod]
        public void GetRolesForOperation_NullEntityNameThrows()
        {
            Assert.ThrowsException<ArgumentNullException>(() =>
                IAuthorizationResolver.GetRolesForOperation(null!, EntityActionOperation.Read, null));
        }

        #region Role Context Tests
        /// <summary>
        /// When the client role header is present, validates result when
        /// Role is in ClaimsPrincipal.Roles -> VALID
        /// Role is NOT in ClaimsPrincipal.Roles -> INVALID
        /// </summary>
        [DataTestMethod]
        [DataRow("Reader", true, true)]
        [DataRow("Reader", false, false)]
        public void ValidRoleContext_Simple(string clientRoleHeaderValue, bool userIsInRole, bool expected)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig();
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            context.SetupGet(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(clientRoleHeaderValue);
            context.Setup(x => x.User.IsInRole(clientRoleHeaderValue)).Returns(userIsInRole);
            context.Setup(x => x.User.Identity!.IsAuthenticated).Returns(true);

            Assert.AreEqual(authZResolver.IsValidRoleContext(context.Object), expected);
        }

        [TestMethod("Role header has no value")]
        public void RoleHeaderEmpty()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig();
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            context.SetupGet(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(StringValues.Empty);
            bool expected = false;

            Assert.AreEqual(authZResolver.IsValidRoleContext(context.Object), expected);
        }

        [TestMethod("Role header has multiple values")]
        public void RoleHeaderDuplicated()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig();
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            StringValues multipleValuesForHeader = new(new string[] { "Reader", "Writer" });
            context.SetupGet(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(multipleValuesForHeader);
            context.Setup(x => x.User.IsInRole("Reader")).Returns(true);
            bool expected = false;
            Assert.AreEqual(authZResolver.IsValidRoleContext(context.Object), expected);
        }

        [TestMethod("Role header is missing")]
        public void NoRoleHeader_RoleContextTest()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig();
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            context.SetupGet(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(StringValues.Empty);
            bool expected = false;

            Assert.AreEqual(authZResolver.IsValidRoleContext(context.Object), expected);
        }
        #endregion

        #region Role and Operation on Entity Tests

        /// <summary>
        /// Tests the AreRoleAndOperationDefinedForEntity stage of authorization.
        /// Request operation is defined for role -> VALID
        /// Request operation not defined for role (role has 0 defined operations)
        ///     Ensures method short circuits in circumstances role is not defined -> INVALID
        /// Request operation does not match an operation defined for role (role has >=1 defined operation) -> INVALID
        /// </summary>
        [DataTestMethod]
        [DataRow("Writer", EntityActionOperation.Create, "Writer", EntityActionOperation.Create, true)]
        [DataRow("Reader", EntityActionOperation.Create, "Reader", EntityActionOperation.None, false)]
        [DataRow("Writer", EntityActionOperation.Create, "Writer", EntityActionOperation.Update, false)]
        public void AreRoleAndOperationDefinedForEntityTest(
            string configRole,
            EntityActionOperation configOperation,
            string roleName,
            EntityActionOperation operation,
            bool expected)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: configRole,
                operation: configOperation);
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Mock Request Values
            Assert.AreEqual(expected, authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY, roleName, operation));
        }

        /// <summary>
        /// Test that wildcard operation are expanded to explicit operations.
        /// Verifies that internal data structure are created correctly.
        /// </summary>
        [TestMethod("Wildcard operation is expanded to all valid operations")]
        public void TestWildcardOperation()
        {
            List<string> expectedRoles = new() { AuthorizationHelpers.TEST_ROLE };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.All);

            // Override the permission operations to be a list of operations for wildcard
            // instead of a list of objects created by readAction, updateAction
            Entity entity = runtimeConfig.Entities[AuthorizationHelpers.TEST_ENTITY];
            entity = entity with { Permissions = new[] { new EntityPermission(AuthorizationHelpers.TEST_ROLE, new EntityAction[] { new(EntityActionOperation.All, null, new(null, null)) }) } };
            runtimeConfig = runtimeConfig with { Entities = new(new Dictionary<string, Entity> { { AuthorizationHelpers.TEST_ENTITY, entity } }) };

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // There should not be a wildcard operation in AuthorizationResolver.EntityPermissionsMap
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.All));

            // The wildcard operation should be expanded to all the explicit operations.
            foreach (EntityActionOperation operation in EntityAction.ValidPermissionOperations)
            {
                Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                    AuthorizationHelpers.TEST_ENTITY,
                    AuthorizationHelpers.TEST_ROLE,
                    operation));

                IEnumerable<string> actualRolesForCol1 = authZResolver.GetRolesForField(AuthorizationHelpers.TEST_ENTITY, "col1", operation);

                CollectionAssert.AreEquivalent(expectedRoles, actualRolesForCol1.ToList());

                IEnumerable<string> actualRolesForOperation = IAuthorizationResolver.GetRolesForOperation(
                    AuthorizationHelpers.TEST_ENTITY,
                    operation,
                    authZResolver.EntityPermissionsMap);
                CollectionAssert.AreEquivalent(expectedRoles, actualRolesForOperation.ToList());
            }

            // Validate that the authorization check fails because the operations are invalid.
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY, TEST_ROLE, EntityActionOperation.Insert));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY, TEST_ROLE, EntityActionOperation.Upsert));
        }

        /// <summary>
        /// Verify that the internal data structure is created correctly when we have
        /// Two roles for the same entity with different permission.
        /// readOnlyRole - Read permission only for col1 and no policy.
        /// readAndUpdateRole - read and update permission for col1 and no policy.
        /// </summary>
        [TestMethod]
        public void TestRoleAndOperationCombination()
        {
            const string READ_ONLY_ROLE = "readOnlyRole";
            const string READ_AND_UPDATE_ROLE = "readAndUpdateRole";

            EntityActionFields fieldsForRole = new(
                Include: new HashSet<string> { "col1" },
                Exclude: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: fieldsForRole,
                Policy: new(null, null));

            EntityAction updateAction = new(
                Action: EntityActionOperation.Update,
                Fields: fieldsForRole,
                Policy: new(null, null));

            EntityPermission readOnlyPermission = new(
                Role: READ_ONLY_ROLE,
                Actions: new[] { readAction });

            EntityPermission readAndUpdatePermission = new(
            Role: READ_AND_UPDATE_ROLE,
            Actions: new[] { readAction, updateAction });

            EntityPermission[] permissions = new EntityPermission[] { readOnlyPermission, readAndUpdatePermission };

            RuntimeConfig runtimeConfig = BuildTestRuntimeConfig(permissions, TEST_ENTITY);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Verify that read only role has permission for read and nothing else.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_ONLY_ROLE,
                EntityActionOperation.Read));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_ONLY_ROLE,
                EntityActionOperation.Update));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_ONLY_ROLE,
                EntityActionOperation.Create));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_ONLY_ROLE,
                EntityActionOperation.Delete));

            // Verify that read only role has permission for read/update and nothing else.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_AND_UPDATE_ROLE,
                EntityActionOperation.Read));
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_AND_UPDATE_ROLE,
                EntityActionOperation.Update));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_AND_UPDATE_ROLE,
                EntityActionOperation.Create));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                READ_AND_UPDATE_ROLE,
                EntityActionOperation.Delete));

            List<string> expectedRolesForRead = new() { READ_ONLY_ROLE, READ_AND_UPDATE_ROLE };
            List<string> expectedRolesForUpdate = new() { READ_AND_UPDATE_ROLE };

            IEnumerable<string> actualReadRolesForCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1",
                EntityActionOperation.Read);
            CollectionAssert.AreEquivalent(expectedRolesForRead, actualReadRolesForCol1.ToList());
            IEnumerable<string> actualUpdateRolesForCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1",
                EntityActionOperation.Update);
            CollectionAssert.AreEquivalent(expectedRolesForUpdate, actualUpdateRolesForCol1.ToList());

            IEnumerable<string> actualRolesForRead = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Read,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForRead, actualRolesForRead.ToList());
            IEnumerable<string> actualRolesForUpdate = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Update,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForUpdate, actualRolesForUpdate.ToList());
        }

        /// <summary>
        /// Test to validate that the permissions for the system role "authenticated" are derived the permissions of
        /// the system role "anonymous" when authenticated role is not defined, but anonymous role is defined.
        /// </summary>
        [TestMethod]
        public void TestAuthenticatedRoleWhenAnonymousRoleIsDefined()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationResolver.ROLE_ANONYMOUS,
                operation: EntityActionOperation.Create);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            foreach (EntityActionOperation operation in EntityAction.ValidPermissionOperations)
            {
                if (operation is EntityActionOperation.Create)
                {
                    // Create operation should be defined for anonymous role.
                    Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                        AuthorizationHelpers.TEST_ENTITY,
                        AuthorizationResolver.ROLE_ANONYMOUS,
                        operation));

                    // Create operation should be defined for authenticated role as well,
                    // because it is defined for anonymous role.
                    Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                        AuthorizationHelpers.TEST_ENTITY,
                        AuthorizationResolver.ROLE_AUTHENTICATED,
                        operation));
                }
                else
                {
                    // Check that no other operation is defined for the authenticated role to ensure
                    // the authenticated role's permissions match that of the anonymous role's permissions.
                    Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                        AuthorizationHelpers.TEST_ENTITY,
                        AuthorizationResolver.ROLE_AUTHENTICATED,
                        operation));
                    Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                        AuthorizationHelpers.TEST_ENTITY,
                        AuthorizationResolver.ROLE_ANONYMOUS,
                        operation));
                }
            }

            // With role inheritance, named roles inherit from authenticated (which inherited from anonymous).
            // Assert that an arbitrary named role now effectively has the Create operation via inheritance.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE, EntityActionOperation.Create));

            // Assert that the create operation has both anonymous, authenticated roles.
            List<string> expectedRolesForCreate = new() { AuthorizationResolver.ROLE_AUTHENTICATED, AuthorizationResolver.ROLE_ANONYMOUS };
            IEnumerable<string> actualRolesForCreate = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Create,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForCreate, actualRolesForCreate.ToList());

            // Assert that the col1 field with create operation has both anonymous, authenticated roles.
            List<string> expectedRolesForCreateCol1 = new() {
                AuthorizationResolver.ROLE_ANONYMOUS,
                AuthorizationResolver.ROLE_AUTHENTICATED };
            IEnumerable<string> actualRolesForCreateCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1", EntityActionOperation.Create);
            CollectionAssert.AreEquivalent(expectedRolesForCreateCol1, actualRolesForCreateCol1.ToList());

            // Assert that the col1 field with read operation has no role.
            List<string> expectedRolesForReadCol1 = new();
            IEnumerable<string> actualRolesForReadCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1", EntityActionOperation.Read);
            CollectionAssert.AreEquivalent(expectedRolesForReadCol1, actualRolesForReadCol1.ToList());
        }

        /// <summary>
        /// Test to validate that the no permissions for authenticated role are derived when
        /// both anonymous and authenticated role are not defined.
        /// </summary>
        [TestMethod]
        public void TestAuthenticatedRoleWhenAnonymousRoleIsNotDefined()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Create operation should be defined for test role.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create));

            // Create operation should not be defined for authenticated role,
            // because neither authenticated nor anonymous role is defined.
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationResolver.ROLE_AUTHENTICATED,
                EntityActionOperation.Create));

            // Assert that the Create operation has only test_role.
            List<string> expectedRolesForCreate = new() { AuthorizationHelpers.TEST_ROLE };
            IEnumerable<string> actualRolesForCreate = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Create,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForCreate, actualRolesForCreate.ToList());

            // Since neither anonymous nor authenticated role is defined for the entity,
            // Create operation would only have the test_role.
            List<string> expectedRolesForCreateCol1 = new() { AuthorizationHelpers.TEST_ROLE };
            IEnumerable<string> actualRolesForCreateCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1", EntityActionOperation.Create);
            CollectionAssert.AreEquivalent(expectedRolesForCreateCol1, actualRolesForCreateCol1.ToList());
        }

        /// <summary>
        /// Test to validate that when anonymous and authenticated role are both defined, then
        /// the authenticated role does not derive permissions from anonymous role's permissions.
        /// </summary>
        [TestMethod]
        public void TestAuthenticatedRoleWhenBothAnonymousAndAuthenticatedAreDefined()
        {
            EntityActionFields fieldsForRole = new(
                Include: new HashSet<string> { "col1" },
                Exclude: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: fieldsForRole,
                Policy: new());

            EntityAction updateAction = new(
                Action: EntityActionOperation.Update,
                Fields: fieldsForRole,
                Policy: new());

            EntityPermission authenticatedPermission = new(
                Role: AuthorizationResolver.ROLE_AUTHENTICATED,
                Actions: new[] { readAction });

            EntityPermission anonymousPermission = new(
            Role: AuthorizationResolver.ROLE_ANONYMOUS,
            Actions: new[] { readAction, updateAction });

            EntityPermission[] permissions = new EntityPermission[] { authenticatedPermission, anonymousPermission };
            const string entityName = TEST_ENTITY;
            RuntimeConfig runtimeConfig = BuildTestRuntimeConfig(permissions, entityName);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Assert that for the role authenticated, only the Read operation is allowed.
            // The Update operation is not allowed even though update is allowed for the role anonymous.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY,
                AuthorizationResolver.ROLE_AUTHENTICATED, EntityActionOperation.Read));
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY,
                AuthorizationResolver.ROLE_ANONYMOUS, EntityActionOperation.Update));
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY,
                AuthorizationResolver.ROLE_AUTHENTICATED, EntityActionOperation.Delete));

            // Assert that the read operation has both anonymous and authenticated role.
            List<string> expectedRolesForRead = new() {
                AuthorizationResolver.ROLE_ANONYMOUS,
                AuthorizationResolver.ROLE_AUTHENTICATED };
            IEnumerable<string> actualRolesForRead = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Read,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForRead, actualRolesForRead.ToList());

            // Assert that the update operation has only anonymous role.
            List<string> expectedRolesForUpdate = new() { AuthorizationResolver.ROLE_ANONYMOUS };
            IEnumerable<string> actualRolesForUpdate = IAuthorizationResolver.GetRolesForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                EntityActionOperation.Update,
                authZResolver.EntityPermissionsMap);
            CollectionAssert.AreEquivalent(expectedRolesForUpdate, actualRolesForUpdate.ToList());

            // Assert that the col1 field with Read operation has both anonymous and authenticated roles.
            List<string> expectedRolesForReadCol1 = new() {
                AuthorizationResolver.ROLE_ANONYMOUS,
                AuthorizationResolver.ROLE_AUTHENTICATED };
            IEnumerable<string> actualRolesForReadCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1", EntityActionOperation.Read);
            CollectionAssert.AreEquivalent(expectedRolesForReadCol1, actualRolesForReadCol1.ToList());

            // Assert that the col1 field with Update operation has only anonymous roles.
            List<string> expectedRolesForUpdateCol1 = new() { AuthorizationResolver.ROLE_ANONYMOUS };
            IEnumerable<string> actualRolesForUpdateCol1 = authZResolver.GetRolesForField(
                AuthorizationHelpers.TEST_ENTITY,
                "col1", EntityActionOperation.Update);
            CollectionAssert.AreEquivalent(expectedRolesForUpdateCol1, actualRolesForUpdateCol1.ToList());
        }

        /// <summary>
        /// Validates role inheritance for named roles: when a named role is not configured for an entity
        /// but 'authenticated' is configured (or inherited from 'anonymous'), the named role inherits
        /// the permissions of 'authenticated'.
        /// Inheritance chain: named-role → authenticated → anonymous → none.
        /// </summary>
        [TestMethod]
        public void TestNamedRoleInheritsFromAuthenticatedRole()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationResolver.ROLE_AUTHENTICATED,
                operation: EntityActionOperation.Read);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Named role (TEST_ROLE = "Writer") is not configured but should inherit from 'authenticated'.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Read));

            // Named role should NOT have operations that 'authenticated' does not have.
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create));
        }

        /// <summary>
        /// Validates that when neither 'anonymous' nor 'authenticated' is configured for an entity,
        /// a named role that is also not configured inherits nothing (rule 5).
        /// </summary>
        [TestMethod]
        public void TestNamedRoleInheritsNothingWhenNoSystemRolesDefined()
        {
            const string CONFIGURED_NAMED_ROLE = "admin";
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: CONFIGURED_NAMED_ROLE,
                operation: EntityActionOperation.Create);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // The configured 'admin' role has Create permission.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                CONFIGURED_NAMED_ROLE,
                EntityActionOperation.Create));

            // TEST_ROLE ("Writer") is not configured and neither anonymous nor authenticated is configured,
            // so it inherits nothing (rule 5).
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create));
        }

        /// <summary>
        /// Validates that a named role inherits from 'authenticated', which in turn has already
        /// inherited from 'anonymous' at setup time (when anonymous is configured but authenticated is not).
        /// Inheritance chain: named-role → authenticated (inherited from anonymous).
        /// </summary>
        [TestMethod]
        public void TestNamedRoleInheritsFromAnonymousViaAuthenticated()
        {
            // Only 'anonymous' is configured; 'authenticated' will inherit from it at setup time.
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationResolver.ROLE_ANONYMOUS,
                operation: EntityActionOperation.Read);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Named role ("Writer") should inherit Read via: Writer → authenticated → anonymous.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Read));

            // Named role should NOT have operations that anonymous does not have.
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create));
        }

        /// <summary>
        /// SECURITY: Validates that a named role that IS explicitly configured for an entity
        /// does NOT inherit broader permissions from 'authenticated'. This prevents privilege
        /// escalation when a config author intentionally restricts a named role's permissions.
        /// Example: authenticated has CRUD, but 'restricted' is configured with only Read.
        /// A request from 'restricted' for Create must be denied.
        /// </summary>
        [TestMethod]
        public void TestExplicitlyConfiguredNamedRoleDoesNotInheritBroaderPermissions()
        {
            // 'authenticated' gets Read + Create; 'restricted' gets only Read.
            EntityActionFields fieldsForRole = new(
                Include: new HashSet<string> { "col1" },
                Exclude: new());

            EntityAction readAction = new(
                Action: EntityActionOperation.Read,
                Fields: fieldsForRole,
                Policy: new(null, null));

            EntityAction createAction = new(
                Action: EntityActionOperation.Create,
                Fields: fieldsForRole,
                Policy: new(null, null));

            EntityPermission authenticatedPermission = new(
                Role: AuthorizationResolver.ROLE_AUTHENTICATED,
                Actions: new[] { readAction, createAction });

            EntityPermission restrictedPermission = new(
                Role: "restricted",
                Actions: new[] { readAction });

            EntityPermission[] permissions = new[] { authenticatedPermission, restrictedPermission };
            RuntimeConfig runtimeConfig = BuildTestRuntimeConfig(permissions, AuthorizationHelpers.TEST_ENTITY);
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // 'restricted' is explicitly configured, so it should use its OWN permissions only.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                "restricted",
                EntityActionOperation.Read),
                "Explicitly configured 'restricted' role should have Read permission.");

            // CRITICAL: 'restricted' must NOT inherit Create from 'authenticated'.
            Assert.IsFalse(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                "restricted",
                EntityActionOperation.Create),
                "Explicitly configured 'restricted' role must NOT inherit Create from 'authenticated'.");

            // Verify 'authenticated' still has Create (sanity check).
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationResolver.ROLE_AUTHENTICATED,
                EntityActionOperation.Create),
                "'authenticated' should retain its own Create permission.");
        }

        /// <summary>
        /// Tests for IsRoleAllowedByDirective covering the full role inheritance chain at the
        /// GraphQL @authorize directive gate.
        /// Unconfigured named roles inherit: named-role inherits from 'authenticated'; 'authenticated'
        /// inherits from 'anonymous'. Any unconfigured non-anonymous role is allowed when 'authenticated'
        /// OR 'anonymous' is listed in the directive roles.
        /// Explicitly configured named roles use strict matching only to prevent privilege escalation.
        /// </summary>
        [DataTestMethod]
        [DataRow(null, "admin", false, DisplayName = "Null directive roles — deny all")]
        [DataRow(new string[0], "admin", false, DisplayName = "Empty directive roles — deny all")]
        [DataRow(new[] { "admin" }, "admin", true, DisplayName = "Explicit match — allowed")]
        [DataRow(new[] { "admin" }, "other", false, DisplayName = "No match, no system roles — denied")]
        [DataRow(new[] { "authenticated" }, "Writer", true, DisplayName = "Unconfigured named role inherits from authenticated")]
        [DataRow(new[] { "authenticated" }, "anonymous", false, DisplayName = "anonymous does NOT inherit from authenticated")]
        [DataRow(new[] { "anonymous" }, "authenticated", true, DisplayName = "authenticated inherits from anonymous")]
        [DataRow(new[] { "anonymous" }, "Writer", true, DisplayName = "Unconfigured named role inherits from anonymous via authenticated")]
        [DataRow(new[] { "anonymous" }, "anonymous", true, DisplayName = "anonymous explicit match when anonymous listed")]
        [DataRow(new[] { "ANONYMOUS" }, "authenticated", true, DisplayName = "Case-insensitive: ANONYMOUS directive allows authenticated")]
        [DataRow(new[] { "AUTHENTICATED" }, "Writer", true, DisplayName = "Case-insensitive: AUTHENTICATED directive allows unconfigured named role")]
        public void TestIsRoleAllowedByDirective(string[]? directiveRoles, string clientRole, bool expected)
        {
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(
                AuthorizationHelpers.InitRuntimeConfig(
                    entityName: AuthorizationHelpers.TEST_ENTITY,
                    roleName: AuthorizationResolver.ROLE_ANONYMOUS,
                    operation: EntityActionOperation.Read));

            bool actual = authZResolver.IsRoleAllowedByDirective(clientRole, directiveRoles);
            Assert.AreEqual(expected, actual);
        }

        /// <summary>
        /// Tests that explicitly configured named roles use strict directive matching.
        /// A role that is explicitly configured for any entity (even with restricted permissions)
        /// will NOT inherit from system roles at the @authorize directive level, preventing
        /// unintended access to operations outside its configured permission scope.
        /// </summary>
        [DataTestMethod]
        [DataRow(new[] { "authenticated" }, "Writer", false, DisplayName = "Configured role does NOT inherit from authenticated when not in directive")]
        [DataRow(new[] { "anonymous" }, "Writer", false, DisplayName = "Configured role does NOT inherit from anonymous when not in directive")]
        [DataRow(new[] { "Writer" }, "Writer", true, DisplayName = "Configured role passes when explicitly listed in directive")]
        [DataRow(new[] { "anonymous", "authenticated" }, "Writer", false, DisplayName = "Configured role denied even when both system roles in directive")]
        public void TestIsRoleAllowedByDirective_ExplicitlyConfiguredRoleUsesStrictMatching(
            string[] directiveRoles, string clientRole, bool expected)
        {
            // Configure 'Writer' as an explicitly restricted role (read-only) on the test entity.
            // Even though 'authenticated' or 'anonymous' may be in the directive, 'Writer' should
            // not inherit because it is an explicitly configured role with its own permission scope.
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(
                AuthorizationHelpers.InitRuntimeConfig(
                    entityName: AuthorizationHelpers.TEST_ENTITY,
                    roleName: "Writer",
                    operation: EntityActionOperation.Read));

            bool actual = authZResolver.IsRoleAllowedByDirective(clientRole, directiveRoles);
            Assert.AreEqual(expected, actual);
        }

        /// <summary>
        /// Test to validate the AreRoleAndOperationDefinedForEntity method for the case insensitivity of roleName.
        /// For eg. The role Writer is equivalent to wrIter, wRITer, WRITER etc.
        /// </summary>
        /// <param name="configRole">The role configured on the entity.</param>
        /// <param name="operation">The operation configured for the configRole.</param>
        /// <param name="roleNameToCheck">The roleName which is to be checked for the permission.</param>
        [DataTestMethod]
        [DataRow("Writer", EntityActionOperation.Create, "wRiTeR", DisplayName = "role wRiTeR checked against Writer")]
        [DataRow("Reader", EntityActionOperation.Read, "READER", DisplayName = "role READER checked against Reader")]
        [DataRow("Writer", EntityActionOperation.Create, "WrIter", DisplayName = "role WrIter checked against Writer")]
        public void AreRoleAndOperationDefinedForEntityTestForDifferentlyCasedRole(
            string configRole,
            EntityActionOperation operation,
            string roleNameToCheck
            )
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: configRole,
                operation: operation);
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Assert that the roleName is case insensitive.
            Assert.IsTrue(authZResolver.AreRoleAndOperationDefinedForEntity(AuthorizationHelpers.TEST_ENTITY, roleNameToCheck, operation));
        }
        #endregion

        #region Column Tests

        /// <summary>
        /// Tests the authorization stage: Columns defined for operation
        /// Columns are allowed for role
        /// Columns are not allowed for role
        /// Wildcard included and/or excluded columns handling
        /// and assumes request validation has already occurred
        /// </summary>
        [TestMethod("Explicit include columns with no exclusion")]
        public void ExplicitIncludeColumn()
        {
            HashSet<string> includedColumns = new() { "col1", "col2", "col3" };
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: includedColumns
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                includedColumns));

            // Not allow column.
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                new List<string> { "col4" }));

            // Mix of allow and not allow. Should result in not allow.
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                new List<string> { "col3", "col4" }));

            // Column does not exist 
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                new List<string> { "col5", "col6" }));
        }

        /// <summary>
        /// Test to validate that for wildcard operation, the authorization stage for column check
        /// would pass if the operation is one among create, read, update, delete and the columns are accessible.
        /// Similarly if the column is in accessible, then we should not have access.
        /// </summary>
        [TestMethod("Explicit include and exclude columns")]
        public void ExplicitIncludeAndExcludeColumns()
        {
            HashSet<string> includeColumns = new() { "col1", "col2" };
            HashSet<string> excludeColumns = new() { "col3" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: includeColumns,
                excludedCols: excludeColumns
                );

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                includeColumns));

            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                excludeColumns));

            // Not exist column in the inclusion or exclusion list
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                new List<string> { "col4" }));

            // Mix of allow and not allow. Should result in not allow.
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                EntityActionOperation.Create,
                new List<string> { "col1", "col3" }));
        }

        /// <summary>
        /// Exclusion has precedence over inclusion. So for this test case,
        /// col1 will be excluded even if it is in the inclusion list.
        /// </summary>
        [TestMethod("Same column in exclusion and inclusion list")]
        public void ColumnExclusionWithSameColumnInclusion()
        {
            HashSet<string> includedColumns = new() { "col1", "col2" };
            HashSet<string> excludedColumns = new() { "col1", "col4" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: includedColumns,
                excludedCols: excludedColumns
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Col2 should be included.
            //
            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                new List<string> { "col2" }));

            // Col1 should NOT to included since it is in exclusion list.
            //
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                new List<string> { "col1" }));

            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                excludedColumns));
        }

        /// <summary>
        /// Test that wildcard inclusion will include all the columns in the table.
        /// </summary>
        [TestMethod("Wildcard included columns")]
        public void WildcardColumnInclusion()
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: new HashSet<string> { AuthorizationResolver.WILDCARD }
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            List<string> includedColumns = new() { "col1", "col2", "col3", "col4" };

            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedColumns));
        }

        /// <summary>
        /// Test that wildcard inclusion will include all column except column specify in exclusion.
        /// Exclusion has priority over inclusion.
        /// </summary>
        [TestMethod("Wildcard include columns with some column exclusion")]
        public void WildcardColumnInclusionWithExplicitExclusion()
        {
            List<string> includedColumns = new() { "col1", "col2" };
            HashSet<string> excludedColumns = new() { "col3", "col4" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: new HashSet<string> { AuthorizationResolver.WILDCARD },
                excludedCols: excludedColumns
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedColumns));
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                excludedColumns));
        }

        /// <summary>
        /// Reproduces the real-world Book entity scenario: a single role with MULTIPLE actions
        /// (read with no field restriction, create/update excluding a column, delete with no
        /// field restriction) all defined in one EntityPermission.Actions array - unlike
        /// AuthorizationHelpers.InitRuntimeConfig which only ever builds a single action per role.
        /// </summary>
        [TestMethod("Multiple actions per role - column exclusion on create/update only")]
        public void MultipleActionsPerRole_ColumnExclusionOnCreateAndUpdate()
        {
            EntityActionFields createUpdateFields = new(Exclude: new() { "col3" });
            EntityAction readAction = new(Action: EntityActionOperation.Read, Fields: null, Policy: new(null, null));
            EntityAction createAction = new(Action: EntityActionOperation.Create, Fields: createUpdateFields, Policy: new(null, null));
            EntityAction updateAction = new(Action: EntityActionOperation.Update, Fields: createUpdateFields, Policy: new(null, null));
            EntityAction deleteAction = new(Action: EntityActionOperation.Delete, Fields: null, Policy: new(null, null));

            EntityPermission permissionForEntity = new(
                Role: AuthorizationHelpers.TEST_ROLE,
                Actions: new EntityAction[] { readAction, createAction, updateAction, deleteAction });

            Entity sampleEntity = new(
                Source: new EntitySource(AuthorizationHelpers.TEST_ENTITY, EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Array.Empty<SupportedHttpVerb>()),
                GraphQL: new(AuthorizationHelpers.TEST_ENTITY, AuthorizationHelpers.TEST_ENTITY),
                Permissions: new EntityPermission[] { permissionForEntity },
                Relationships: null,
                Mappings: null);

            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(DatabaseType.MSSQL, "", new()),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(
                        Cors: null,
                        Authentication: new("AppService", null))),
                Entities: new(new Dictionary<string, Entity> { { AuthorizationHelpers.TEST_ENTITY, sampleEntity } }));

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Read should allow all columns (no exclusion for read).
            Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Read,
                new List<string> { "col1", "col3" }),
                "Read should allow all columns since no fields are excluded for the read action.");

            // Create should DENY col3 since it is excluded for create.
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                new List<string> { "col1", "col3" }),
                "Create should deny col3 since it is excluded for the create action.");

            // Update should DENY col3 since it is excluded for update.
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Update,
                new List<string> { "col1", "col3" }),
                "Update should deny col3 since it is excluded for the update action.");

            // Round-trip the config through JSON serialization/deserialization (as happens when DAB
            // loads a real config file from disk) to rule out any bug specific to the JSON converters
            // (e.g. shared/aliased Fields.Exclude HashSet instances across sibling actions).
            string json = runtimeConfig.ToJson();
            Assert.IsTrue(
                RuntimeConfigLoader.TryParseConfig(json, out RuntimeConfig? roundTrippedConfig),
                "Round-tripped config should parse successfully.");
            AuthorizationResolver roundTrippedResolver = AuthorizationHelpers.InitAuthorizationResolver(roundTrippedConfig!);

            Assert.IsTrue(roundTrippedResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Read,
                new List<string> { "col1", "col3" }),
                "After round-trip, read should still allow all columns.");

            Assert.IsFalse(roundTrippedResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                new List<string> { "col1", "col3" }),
                "After round-trip, create should still deny excluded col3.");

            Assert.IsFalse(roundTrippedResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Update,
                new List<string> { "col1", "col3" }),
                "After round-trip, update should still deny excluded col3.");
        }

        /// <summary>
        /// Parses the EXACT real-world Book entity config structure from JSON (entity-level "fields"
        /// array listing only id/title, plus a multi-action role that excludes publisher_id for
        /// create/update) and asserts that Fields.Exclude survives deserialization for each action.
        /// This isolates whether the bug is in the JSON config converters (EntityActionConverter /
        /// EntityActionFields) independent of any database/metadata provider.
        /// </summary>
        [TestMethod("Real config JSON: Fields.Exclude survives parse for multi-action role")]
        public void RealConfigJson_FieldsExcludeSurvivesParse()
        {
            string configJson = @"{
              ""$schema"": ""https://github.com/Azure/data-api-builder/releases/download/v0.10.23/dab.draft.schema.json"",
              ""data-source"": {
                ""database-type"": ""mssql"",
                ""connection-string"": ""Server=localhost;Database=master;""
              },
              ""runtime"": {
                ""rest"": { ""enabled"": true, ""path"": ""/api"", ""request-body-strict"": true },
                ""graphql"": { ""enabled"": true, ""path"": ""/graphql"" },
                ""host"": { ""mode"": ""development"", ""authentication"": { ""provider"": ""StaticWebApps"" } }
              },
              ""entities"": {
                ""Book"": {
                  ""source"": { ""object"": ""books"", ""type"": ""table"" },
                  ""fields"": [
                    { ""name"": ""id"", ""alias"": ""id"", ""primary-key"": false },
                    { ""name"": ""title"", ""alias"": ""title"", ""primary-key"": false }
                  ],
                  ""permissions"": [
                    {
                      ""role"": ""test_role_with_excluded_fields_on_mutation"",
                      ""actions"": [
                        { ""action"": ""read"" },
                        { ""action"": ""create"", ""fields"": { ""exclude"": [ ""publisher_id"" ] } },
                        { ""action"": ""update"", ""fields"": { ""exclude"": [ ""publisher_id"" ] } },
                        { ""action"": ""delete"" }
                      ]
                    }
                  ]
                }
              }
            }";

            Assert.IsTrue(
                RuntimeConfigLoader.TryParseConfig(configJson, out RuntimeConfig? config),
                "Config should parse successfully.");
            Assert.IsNotNull(config);

            Entity bookEntity = config!.Entities["Book"];
            EntityPermission permission =
                bookEntity.Permissions.Single(p => p.Role == "test_role_with_excluded_fields_on_mutation");

            EntityAction createAction =
                permission.Actions.Single(a => a.Action == EntityActionOperation.Create);
            EntityAction updateAction =
                permission.Actions.Single(a => a.Action == EntityActionOperation.Update);

            Assert.IsNotNull(createAction.Fields, "Create action Fields should not be null after parsing.");
            Assert.IsNotNull(updateAction.Fields, "Update action Fields should not be null after parsing.");

            Assert.IsTrue(
                createAction.Fields!.Exclude.Contains("publisher_id"),
                $"Create action Exclude should contain publisher_id. Actual: [{string.Join(",", createAction.Fields.Exclude)}]");
            Assert.IsTrue(
                updateAction.Fields!.Exclude.Contains("publisher_id"),
                $"Update action Exclude should contain publisher_id. Actual: [{string.Join(",", updateAction.Fields.Exclude)}]");
        }

        /// <summary>
        /// Test that all columns should be excluded if the exclusion contains wildcard character.
        /// </summary>
        [TestMethod("Wildcard column exclusion")]
        public void WildcardColumnExclusion()
        {
            HashSet<string> excludedColumns = new() { "col1", "col2", "col3", "col4" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                excludedCols: new HashSet<string> { AuthorizationResolver.WILDCARD }
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                excludedColumns));
        }

        /// <summary>
        /// For this test, exclusion has precedence over inclusion. So all columns will be excluded
        /// because wildcard is specified in the exclusion list.
        /// </summary>
        [TestMethod("Wildcard column exclusion with some explicit columns inclusion")]
        public void WildcardColumnExclusionWithExplicitColumnInclusion()
        {
            HashSet<string> includedColumns = new() { "col1", "col2" };
            HashSet<string> excludedColumns = new() { "col3", "col4" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedCols: includedColumns,
                excludedCols: new HashSet<string> { AuthorizationResolver.WILDCARD }
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                includedColumns));
            Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                AuthorizationHelpers.TEST_ENTITY,
                AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create,
                excludedColumns));
        }

        /// <summary>
        /// Test to validate that for wildcard operation, the authorization stage for column check
        /// would pass if the operation is one among create, read, update, delete and the columns are accessible.
        /// Similarly if the column is in accessible, then we should not have access.
        /// </summary>
        [TestMethod("Explicit include and exclude columns with wildcard operation")]
        public void CheckIncludeAndExcludeColumnForWildcardOperation()
        {
            HashSet<string> includeColumns = new() { "col1", "col2" };
            HashSet<string> excludeColumns = new() { "col3" };

            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.All,
                includedCols: includeColumns,
                excludedCols: excludeColumns
                );

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            foreach (EntityActionOperation operation in EntityAction.ValidPermissionOperations)
            {
                // Validate that the authorization check passes for valid CRUD operations
                // because columns are accessible or inaccessible.
                Assert.IsTrue(authZResolver.AreColumnsAllowedForOperation(
                    AuthorizationHelpers.TEST_ENTITY,
                    AuthorizationHelpers.TEST_ROLE,
                    operation,
                    includeColumns));
                Assert.IsFalse(authZResolver.AreColumnsAllowedForOperation(
                    AuthorizationHelpers.TEST_ENTITY,
                    AuthorizationHelpers.TEST_ROLE,
                    operation,
                    excludeColumns));
            }
        }

        /// <summary>
        /// Test to validate that when Field property is missing from the operation, all the columns present in
        /// the table are treated as accessible. Since we are not explicitly specifying the includeCols/excludedCols
        /// parameters when initializing the RuntimeConfig, Field will be nullified.
        /// </summary>
        [DataTestMethod]
        [DataRow(true, "col1", "col2", DisplayName = "Accessible fields col1,col2")]
        [DataRow(true, "col3", "col4", DisplayName = "Accessible fields col3,col4")]
        [DataRow(false, "col5", DisplayName = "Inaccessible field col5")]
        public void AreColumnsAllowedForOperationWithMissingFieldProperty(bool expected, params string[] columnsToCheck)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationHelpers.TEST_ROLE,
                operation: EntityActionOperation.Create
            );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            // Assert that the expected result and the returned result are equal.
            // The entity is expected to have "col1", "col2", "col3", "col4" fields accessible on it.
            Assert.AreEqual(expected,
                authZResolver.AreColumnsAllowedForOperation(
                    AuthorizationHelpers.TEST_ENTITY,
                    AuthorizationHelpers.TEST_ROLE,
                    EntityActionOperation.Create,
                    new List<string>(columnsToCheck)));
        }

        /// <summary>
        /// Test to validate that the column permissions for authenticated role are derived from anonymous role
        /// when the authenticated role is not defined, but anonymous role is defined.
        /// </summary>
        [DataRow(new string[] { "col1", "col2", "col3" }, new string[] { "col4" },
            new string[] { "col2", "col3" }, true, DisplayName = "fields in include check")]
        [DataRow(new string[] { "col2", "col4" }, new string[] { "col1", "col3" },
            new string[] { "col1", "col4" }, false, DisplayName = "fields in exclude check")]
        [DataRow(new string[] { "col1" }, new string[] { "col2" },
            new string[] { "col2" }, false, DisplayName = "fields in include/exclude mix check")]
        [DataTestMethod]
        public void TestAuthenticatedRoleForColumnPermissionsWhenAnonymousRoleIsDefined(
            string[] includeCols,
            string[] excludeCols,
            string[] columnsToCheck,
            bool expected)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: AuthorizationResolver.ROLE_ANONYMOUS,
                operation: EntityActionOperation.All,
                includedCols: new HashSet<string>(includeCols),
                excludedCols: new HashSet<string>(excludeCols));

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            foreach (EntityActionOperation operation in EntityAction.ValidPermissionOperations)
            {
                Assert.AreEqual(expected, authZResolver.AreColumnsAllowedForOperation(
                    AuthorizationHelpers.TEST_ENTITY,
                    AuthorizationResolver.ROLE_AUTHENTICATED,
                    operation,
                    new List<string>(columnsToCheck)));
            }
        }

        /// <summary>
        /// Test to validate the AreColumnsAllowedForOperation method for case insensitivity of roleName.
        /// For eg. The role CREATOR is equivalent to creator, cReAtOR etc.
        /// </summary>
        /// <param name="operation">The operation configured on the entity.</param>
        /// <param name="configRole">The role configured on the entity.</param>
        /// <param name="columnsToInclude">Columns accessible for the given role and operation.</param>
        /// <param name="columnsToExclude">Columns inaccessible for the given role and operation.</param>
        /// <param name="roleName">The roleName to be tested, differs in casing with configRole.</param>
        /// <param name="columnsToCheck">Columns to be checked for access.</param>
        /// <param name="expected">Expected boolean result for the relevant method call.</param>
        [DataTestMethod]
        [DataRow(EntityActionOperation.All, "Writer", new string[] { "col1", "col2" }, new string[] { "col3" }, "WRITER",
            new string[] { "col1", "col2" }, true, DisplayName = "Case insensitive role writer")]
        [DataRow(EntityActionOperation.Read, "Reader", new string[] { "col1", "col3", "col4" }, new string[] { "col3" }, "reADeR",
            new string[] { "col1", "col3" }, false, DisplayName = "Case insensitive role reader")]
        [DataRow(EntityActionOperation.Create, "Creator", new string[] { "col1", "col2" }, new string[] { "col3", "col4" }, "CREator",
            new string[] { "col1", "col2" }, true, DisplayName = "Case insensitive role creator")]
        public void AreColumnsAllowedForOperationWithRoleWithDifferentCasing(
            EntityActionOperation operation,
            string configRole,
            string[] columnsToInclude,
            string[] columnsToExclude,
            string roleName,
            string[] columnsToCheck,
            bool expected)
        {
            RuntimeConfig runtimeConfig = AuthorizationHelpers.InitRuntimeConfig(
                entityName: AuthorizationHelpers.TEST_ENTITY,
                roleName: configRole,
                operation: operation,
                includedCols: new(columnsToInclude),
                excludedCols: new(columnsToExclude)
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            List<EntityActionOperation> operations = AuthorizationResolver.GetAllOperationsForObjectType(operation, EntitySourceType.Table).ToList();

            foreach (EntityActionOperation testOperation in operations)
            {
                // Assert that the expected result and the returned result are equal.
                Assert.AreEqual(expected,
                    authZResolver.AreColumnsAllowedForOperation(
                        AuthorizationHelpers.TEST_ENTITY,
                        roleName,
                        testOperation,
                        new List<string>(columnsToCheck)));
            }
        }
        #endregion

        #region Tests to validate Database policy parsing
        /// <summary>
        /// Validates the policy parsing logic by asserting that the parsed policy matches the expectedParsedPolicy.
        /// </summary>
        /// <param name="policy">The policy to be parsed.</param>
        /// <param name="expectedParsedPolicy">The policy which is expected to be generated after parsing.</param>
        [DataTestMethod]
        [DataRow("@claims.user_email ne @item.col1 and @claims.contact_no eq @item.col2 and not(@claims.name eq @item.col3)",
            "@dabClaim0 ne col1 and @dabClaim1 eq col2 and not(@dabClaim2 eq col3)",
            DisplayName = "Valid policy parsing test for string and int64 claimvaluetypes.")]
        [DataRow("(@claims.isemployee eq @item.col1 and @item.col2 ne @claims.user_email) or" +
            "('David' ne @item.col3 and @claims.contact_no ne @item.col3)", "(@dabClaim0 eq col1 and col2 ne @dabClaim1) or" +
            "('David' ne col3 and @dabClaim2 ne col3)", DisplayName = "Valid policy parsing test for constant string and int64 claimvaluetypes.")]
        [DataRow("(@item.rating gt @claims.emprating) and (@claims.isemployee eq true)",
            "(rating gt @dabClaim0) and (@dabClaim1 eq true)", DisplayName = "Valid policy parsing test for double and boolean claimvaluetypes.")]
        [DataRow("@item.rating eq @claims.emprating)", "rating eq @dabClaim0)", DisplayName = "Valid policy parsing test for double claimvaluetype.")]
        public void ParseValidDbPolicy(string policy, string expectedParsedPolicy)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1", "col2", "col3" },
                databasePolicy: policy
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();

            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("user_email", "xyz@microsoft.com", ClaimValueTypes.String));
            identity.AddClaim(new Claim("name", "Aaron", ClaimValueTypes.String));
            identity.AddClaim(new Claim("contact_no", "1234", ClaimValueTypes.Integer64));
            identity.AddClaim(new Claim("isemployee", "true", ClaimValueTypes.Boolean));
            identity.AddClaim(new Claim("emprating", "4.2", ClaimValueTypes.Double));
            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);
            Assert.AreEqual(parsedPolicy.Policy, expectedParsedPolicy);
        }

        /// <summary>
        /// Validates that "@item." and "@claims." are only interpreted outside of string literals,
        /// so that the values a policy compares against are preserved exactly as configured.
        /// </summary>
        [DataTestMethod]
        [DataRow("@item.col1 eq 'literal/@item.col2'", "col1 eq 'literal/@item.col2'", 0,
            DisplayName = "Field prefix inside a string literal is preserved")]
        [DataRow("@item.col1 eq 'literal/@claims.userId'", "col1 eq 'literal/@claims.userId'", 0,
            DisplayName = "Claim reference inside a string literal is preserved")]
        [DataRow("@item.col1 eq 'it''s @item.col2' and @item.col2 eq @claims.userId",
            "col1 eq 'it''s @item.col2' and col2 eq @dabClaim0", 1,
            DisplayName = "Escaped quote inside a string literal")]
        [DataRow("@item.col1 eq '''@item.col2''' or @claims.userId eq @item.col2",
            "col1 eq '''@item.col2''' or @dabClaim0 eq col2", 1,
            DisplayName = "Literal wrapped in escaped quotes")]
        [DataRow("@item.col1 eq '' and @item.col2 eq @claims.userId", "col1 eq '' and col2 eq @dabClaim0", 1,
            DisplayName = "Empty string literal")]
        [DataRow("@item.col1 eq 'unterminated @item.col2", "col1 eq 'unterminated @item.col2", 0,
            DisplayName = "Unterminated literal is left for the parser to reject")]
        public void DbPolicy_StringLiteralsArePreserved(string policy, string expectedPolicy, int expectedClaimCount)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1", "col2" },
                databasePolicy: policy);
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("userId", "user", ClaimValueTypes.String));
            context.Setup(x => x.User).Returns(new ClaimsPrincipal(identity));
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);

            Assert.AreEqual(expectedPolicy, parsedPolicy.Policy);
            Assert.AreEqual(expectedClaimCount, parsedPolicy.ClaimValues.Count);
        }

        /// <summary>
        /// A policy containing text that used to be decoded or rewritten logs an error,
        /// which stays visible under the production default log level.
        /// </summary>
        [DataTestMethod]
        [DataRow("@item.col1 ne 'a%26b'", 1, DisplayName = "Percent-encoded sequence is flagged")]
        [DataRow("@item.col1 ne 'a+b'", 1, DisplayName = "Plus sign is flagged")]
        [DataRow("@item.col1 ne '@item.col2'", 1, DisplayName = "Quoted field reference is flagged")]
        [DataRow("@item.col1 ne 'x/@claims.userId'", 1, DisplayName = "Quoted claim reference is flagged")]
        [DataRow("@item.col1 ne 'a&b'", 0, DisplayName = "Literal character is not flagged")]
        [DataRow("@item.col1 ne '100%'", 0, DisplayName = "Lone percent sign is not flagged")]
        [DataRow("@item.col1 eq 'a' and @item.col2 eq 'b'", 0, DisplayName = "Reference between literals is not flagged")]
        public void DbPolicy_TextPreviouslyRewrittenIsLogged(string policy, int expectedLogs)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1", "col2" },
                databasePolicy: policy);
            Mock<ILogger<IAuthorizationResolver>> logger = new();

            AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig, logger.Object);

            Assert.AreEqual(expectedLogs, logger.Invocations.Count(invocation =>
                invocation.Method.Name == nameof(ILogger.Log) && (LogLevel)invocation.Arguments[0] == LogLevel.Error));
        }

        /// <summary>
        /// Validates that a string claim is kept out of database authorization policy text and
        /// associated with an inert OData parameter alias. This prevents claim contents from
        /// being reinterpreted as policy syntax during URI parsing.
        /// </summary>
        /// <param name="claimValue">The raw claim value (as it appears in the JWT) to substitute.</param>
        [DataTestMethod]
        [DataRow(
            "alice' or 1 eq 1 or '",
            DisplayName = "Literal quote injection remains outside policy text")]
        [DataRow(
            "O'Brien",
            DisplayName = "Legitimate single-quote-bearing value remains unchanged")]
        [DataRow(
            "alice%27 or 1 eq 1 or %27",
            DisplayName = "Encoded quote injection remains outside policy text")]
        [DataRow(
            "alice%2527 or 1 eq 1 or %2527",
            DisplayName = "Double-encoded quote injection remains outside policy text")]
        [DataRow(
            "50% complete",
            DisplayName = "Legitimate percent characters remain unchanged")]
        public void DbPolicy_StringClaim_UsesTypedParameterAlias(string claimValue)
        {
            const string policyDefinition = "@item.col1 eq @claims.userId";

            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1" },
                databasePolicy: policyDefinition);
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();

            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("userId", claimValue, ClaimValueTypes.String));
            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);

            Assert.AreEqual("col1 eq @dabClaim0", parsedPolicy.Policy);
            Assert.AreEqual(claimValue, parsedPolicy.ClaimValues["@dabClaim0"]);
        }

        /// <summary>
        /// Tests authorization policy processing mechanism by validating value type compatibility
        /// of claims present in HttpContext.User.Claims.
        /// </summary>
        /// <param name="claimValueType">Claim.ValueType which is a string, by definition.</param>
        /// <param name="claimValue">Claim.Value which is a string, by definition.</param>
        /// <param name="supportedValueType">Whether Claim.ValueType is supported by DAB engine</param>
        /// <seealso cref="https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/blob/9ddad8fc51ed2732622323612acad83f6629d5ba/src/Microsoft.IdentityModel.JsonWebTokens/Json/JsonClaimSet.cs#L76-L124"/>
        /// <seealso cref="https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/blob/59d1307a260829c0f8609a183a962aceaeffba89/src/Microsoft.IdentityModel.Tokens/TokenUtilities.cs#L82-L112"/>
        #pragma warning disable format
        [DataTestMethod]
        [DataRow(ClaimValueTypes.String,        "StringLiteral",                      true, DisplayName = "string")]
        [DataRow(ClaimValueTypes.Boolean,       "true",                               true, DisplayName = "bool")]
        [DataRow(ClaimValueTypes.Integer,       "65535",                              true, DisplayName = "short")]
        [DataRow(ClaimValueTypes.Integer,       "-2147483648",                        true, DisplayName = "int - Scenario 1")]
        [DataRow(ClaimValueTypes.Integer32,     "2147483647",                         true, DisplayName = "int - Scenario 2")]
        [DataRow(ClaimValueTypes.Integer64,     "9223372036854775807",                true, DisplayName = "long")]
        [DataRow(ClaimValueTypes.UInteger32,    "4294967295",                         true, DisplayName = "uint")]
        [DataRow(ClaimValueTypes.UInteger64,    "18446744073709551615",               true, DisplayName = "ulong")]
        [DataRow(ClaimValueTypes.Double,        "12.34",                              true, DisplayName = "decimal")]
        [DataRow(ClaimValueTypes.Double,        "12.345",                             true, DisplayName = "double")]
        [DataRow(JsonClaimValueTypes.JsonNull,  "null",                               true, DisplayName = "Json null literal")]
        [DataRow(ClaimValueTypes.DateTime,      "2022-11-30T22:57:57.5847834Z",       false, DisplayName = "DateTime")]
        [DataRow(JsonClaimValueTypes.Json,      "{\"\"ext1\"\":\"\"ext1Value\"\"}",   false, DisplayName = "Json object")]
        [DataRow(JsonClaimValueTypes.JsonArray, "[{\"\"ext1\"\":\"\"ext1Value\"\"}]", false, DisplayName = "Json array")]
        #pragma warning restore format
        public void DbPolicy_ClaimValueTypeParsing(string claimValueType, string claimValue, bool supportedValueType)
        {
            string expectedPolicy = "@dabClaim0 eq col1";
            string policyDefinition = "@claims.testClaim eq @item.col1";

            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1" },
                databasePolicy: policyDefinition);

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();

            //Add identity to the request context.
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("testClaim", claimValue, claimValueType));

            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            try
            {
                ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);
                Assert.IsTrue(supportedValueType);
                Assert.AreEqual(expectedPolicy, parsedPolicy.Policy);

                object? typedClaimValue = parsedPolicy.ClaimValues["@dabClaim0"];
                if (claimValueType == JsonClaimValueTypes.JsonNull)
                {
                    Assert.IsNull(typedClaimValue);
                }
                else
                {
                    Assert.AreEqual(
                        claimValue.ToLowerInvariant(),
                        Convert.ToString(typedClaimValue, System.Globalization.CultureInfo.InvariantCulture)?.ToLowerInvariant());
                }
            }
            catch (DataApiBuilderException ex)
            {
                Assert.IsFalse(supportedValueType, message: ex.Message);
                Assert.AreEqual(
                    $"The claim value for claim: testClaim belonging to the user has an unsupported data type.",
                    actual: ex.Message,
                    message: "Test expected to fail- a claim value for claim belonging to the user had datatype " +
                    "which is not currently supported by DAB.");
            }
        }

        /// <summary>
        /// A claim whose value does not match its declared primitive type must fail before
        /// policy parsing and must never be interpreted as OData syntax.
        /// </summary>
        [DataTestMethod]
        [DataRow(ClaimValueTypes.Integer, "1 or 1 eq 1", DisplayName = "Invalid primitive claim fails: malformed integer")]
        [DataRow(ClaimValueTypes.Double, "NaN", DisplayName = "Invalid primitive claim fails: NaN")]
        [DataRow(ClaimValueTypes.Double, "Infinity", DisplayName = "Invalid primitive claim fails: positive infinity")]
        [DataRow(ClaimValueTypes.Double, "-Infinity", DisplayName = "Invalid primitive claim fails: negative infinity")]
        [DataRow(ClaimValueTypes.Double, "1e9999", DisplayName = "Invalid primitive claim fails: exponent overflow")]
        public void DbPolicy_InvalidPrimitiveClaim_FailsClosed(string claimValueType, string claimValue)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1" },
                databasePolicy: "@claims.testClaim eq @item.col1");
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("testClaim", claimValue, claimValueType));
            context.Setup(x => x.User).Returns(new ClaimsPrincipal(identity));
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            DataApiBuilderException exception = Assert.ThrowsException<DataApiBuilderException>(() =>
                authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object));

            Assert.AreEqual(HttpStatusCode.Forbidden, exception.StatusCode);
            Assert.AreEqual(DataApiBuilderException.SubStatusCodes.UnsupportedClaimValueType, exception.SubStatusCode);
            Assert.AreEqual(
                "The claim value for claim: testClaim belonging to the user is invalid for its declared data type.",
                exception.Message);
        }

        /// <summary>
        /// Test to validate that we are correctly throwing an appropriate exception when the user request
        /// lacks a claim required by the policy.
        /// </summary>
        /// <param name="policy">The policy to be parsed.</param>
        [DataTestMethod]
        [DataRow("@claims.user_email eq @item.col1 and @claims.emprating eq @item.rating",
            DisplayName = "'emprating' claim missing from request")]
        [DataRow("@claims.user_email eq @item.col1 and not ( true eq @claims.isemployee or @claims.name eq 'Aaron')",
            DisplayName = "'name' claim missing from request")]
        public void ParseInvalidDbPolicyWithUserNotPossessingAllClaims(string policy)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1", "col2", "col3" },
                databasePolicy: policy
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();

            //Add identity to the readAction, updateAction
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("user_email", "xyz@microsoft.com", ClaimValueTypes.String));
            identity.AddClaim(new Claim("isemployee", "true", ClaimValueTypes.Boolean));
            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            try
            {
                authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);
            }
            catch (DataApiBuilderException ex)
            {
                Assert.AreEqual(HttpStatusCode.Forbidden, ex.StatusCode);
                Assert.AreEqual("User does not possess all the claims required to perform this operation.", ex.Message);
            }
        }

        /// <summary>
        /// HappyPath: Duplicate claim types resolved into:
        /// key -> claimType (name)
        /// value -> scalar as string
        /// Database policies do not support operators like "in" or "contains" so when a
        /// list of claims (count > 1) exists, return the first value in the list of claims.
        /// While not ideal behavior, this is *not* a breaking change and an "improvement" since historically,
        /// DAB would fail the request if a user had >1 role AND dab config defined a db policy
        /// to include the token '@claims.role'. While this test validates the expected behavior of
        /// not failing the request, the value resolved for `@claims.groups` is the first claim encountered
        /// (when there are multiple claim instances like when 'groups' is a JSON array in the JWT token.
        /// </summary>
        [TestMethod]
        public void ParsePolicyWithDuplicateUserClaims()
        {
            // Arrange
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: TEST_ROLE,
                operation: TEST_OPERATION,
                includedCols: new HashSet<string> { "col1", "col2", "col3" },
                databasePolicy: "@claims.scope eq @item.col2 and @claims.groups eq @item.col3"
                );
            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);
            Mock<HttpContext> context = new();

            // Add identity to the readAction, updateAction.
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim(type: "scope", value: "profile", ClaimValueTypes.String));
            identity.AddClaim(new Claim(type: "scope", value: "openid", ClaimValueTypes.String));
            identity.AddClaim(new Claim(type: "scope", value: "openid", ClaimValueTypes.String));
            identity.AddClaim(new Claim(type: "groups", value: "1111", ClaimValueTypes.String));
            identity.AddClaim(new Claim(type: "groups", value: "2222", ClaimValueTypes.String));
            identity.AddClaim(new Claim(type: "groups", value: "3333", ClaimValueTypes.String));

            // Add roles claim that matches client role header value. (x-ms-api-role)
            identity.AddClaim(new Claim(type: AuthenticationOptions.ROLE_CLAIM_TYPE, value: TEST_ROLE, ClaimValueTypes.String));

            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            // Act
            ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, TEST_ROLE, TEST_OPERATION, context.Object);

            // Assert
            string expectedPolicy = "@dabClaim0 eq col2 and @dabClaim1 eq col3";
            Assert.AreEqual(expected: expectedPolicy, actual: parsedPolicy.Policy);
            Assert.AreEqual("profile", parsedPolicy.ClaimValues["@dabClaim0"]);
            Assert.AreEqual("1111", parsedPolicy.ClaimValues["@dabClaim1"]);
        }

        // Indirectly tests the AuthorizationResolver private method:
        // GetDBPolicyForRequest(string entityName, string roleName, string operation)
        // by calling public method ResolveDBPolicy(TEST_ENTITY, clientRole, requestOperation, context.Object)
        // The result of executing that method will determine whether execution behaves as expected.
        // When string.Empty is returned,
        // then no policy is found for the provided entity, role, and operation combination, therefore,
        // no predicates need to be added to the database query generated for the request.
        // When a value is returned as a result, the execution behaved as expected.
        [DataTestMethod]
        [DataRow("anonymous", "anonymous", EntityActionOperation.Read, EntityActionOperation.Read, "id eq 1", true,
            DisplayName = "Fetch Policy for existing system role - anonymous")]
        [DataRow("authenticated", "authenticated", EntityActionOperation.Update, EntityActionOperation.Update, "id eq 1", true,
            DisplayName = "Fetch Policy for existing system role - authenticated")]
        [DataRow("anonymous", "anonymous", EntityActionOperation.Read, EntityActionOperation.Read, null, false,
            DisplayName = "Fetch Policy for existing role, no policy object defined in config.")]
        [DataRow("anonymous", "authenticated", EntityActionOperation.Read, EntityActionOperation.Read, "id eq 1", false,
            DisplayName = "Fetch Policy for non-configured role")]
        [DataRow("anonymous", "anonymous", EntityActionOperation.Read, EntityActionOperation.Create, "id eq 1", false,
            DisplayName = "Fetch Policy for non-configured operation")]
        public void GetDBPolicyTest(
            string clientRole,
            string configuredRole,
            EntityActionOperation requestOperation,
            EntityActionOperation configuredOperation,
            string policy,
            bool expectPolicy)
        {
            RuntimeConfig runtimeConfig = InitRuntimeConfig(
                entityName: TEST_ENTITY,
                roleName: configuredRole,
                operation: configuredOperation,
                databasePolicy: policy
                );

            AuthorizationResolver authZResolver = AuthorizationHelpers.InitAuthorizationResolver(runtimeConfig);

            Mock<HttpContext> context = new();

            // Add identity to the readAction, updateAction.
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaim(new Claim("user_email", "xyz@microsoft.com", ClaimValueTypes.String));
            ClaimsPrincipal principal = new(identity);
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(clientRole);

            ResolvedDatabasePolicy parsedPolicy = authZResolver.ResolveDBPolicy(TEST_ENTITY, clientRole, requestOperation, context.Object);
            string errorMessage = "ResolveDBPolicy returned unexpected value.";
            if (expectPolicy)
            {
                Assert.AreEqual(actual: parsedPolicy.Policy, expected: policy, message: errorMessage);
            }
            else
            {
                Assert.AreEqual(actual: parsedPolicy.Policy, expected: string.Empty, message: errorMessage);
            }
        }

        /// <summary>
        /// Test to validate the AuthorizationResolver.GetAllAuthenticatedUserClaims() successfully adds role claim to the resolvedClaims dictionary.
        /// Only one "roles" claim is added to the dictionary resolvedClaims and only one Claim is added to the list maintained
        /// for the key "roles" where the value corresponds to the X-MS-API-ROLE header.
        /// e.g [key: "roles"] -> [value: List (Claim) { Claim(type: "roles", value: "{x-ms-api-role value") }]
        /// The role claim will be sourced by DAB when the user is not already a member of a system role(authenticated/anonymous),
        /// or the role claim will be sourced from a user's access token issued by an identity provider.
        /// </summary>
        [TestMethod]
        public void ValidateClientRoleHeaderClaimIsAddedToResolvedClaims()
        {
            Mock<HttpContext> context = new();

            //Add identity object to the Mock context object.
            ClaimsIdentity identityWithClientRoleHeaderClaim = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            Claim clientRoleHeaderClaim = new(AuthenticationOptions.ROLE_CLAIM_TYPE, TEST_ROLE);
            identityWithClientRoleHeaderClaim.AddClaim(clientRoleHeaderClaim);

            // Add identity object with role claim which is not equal to the clientRoleHeader.
            ClaimsIdentity identityWithoutClientRoleHeaderClaim = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            Claim readerRoleClaim = new(AuthenticationOptions.ROLE_CLAIM_TYPE, "Reader");
            identityWithClientRoleHeaderClaim.AddClaim(readerRoleClaim);

            ClaimsPrincipal principal = new();
            principal.AddIdentity(identityWithoutClientRoleHeaderClaim);
            principal.AddIdentity(identityWithClientRoleHeaderClaim);

            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            // Execute the method to be tested - GetAllUserClaims().
            Dictionary<string, List<Claim>> resolvedClaims = AuthorizationResolver.GetAllAuthenticatedUserClaims(context.Object);

            // Assert that only the role claim corresponding to clientRoleHeader is added to the claims dictionary.
            // Assert
            Assert.AreEqual(resolvedClaims.ContainsKey(AuthenticationOptions.ROLE_CLAIM_TYPE), true, message: "Only the claim, roles, should be present.");
            Assert.AreEqual(resolvedClaims[AuthenticationOptions.ROLE_CLAIM_TYPE].Count, 1, message: "Only one claim should be present to represent the client role header context.");
            Assert.AreEqual(resolvedClaims[AuthenticationOptions.ROLE_CLAIM_TYPE].First().Value, TEST_ROLE, message: "The roles claim should have the value:" + TEST_ROLE);
        }

        /// <summary>
        /// Validates that AuthorizationResolver.GetProcessedUserClaims(...)
        /// -> returns a dictionary (string, string) where each key is a claim's name and each value is a claim's value.
        /// -> Resolves scope/scp claims to a single string value with scopes delimited by spaces.
        /// -> Resolves multiple instances of a claim into a JSON array mirroring the format
        /// of the claim in the original JWT token. The JSON array's type depends on the value type
        /// present in the original JWT token.
        /// </summary>
        [TestMethod]
        public async Task TestClaimsParsingToJson()
        {
            // Arrange
            Dictionary<string, object> distributedClaimSources = new()
            {
                ["src1"] = new { endpoint = "https://graph.microsoft.com/v1.0/users/{userID}/getMemberObjects" }
            };

            // Without this change, newest Microsoft.IdentityModel (8+) package will throw an error:
            // System.ArgumentException: IDX11025: Cannot serialize object of type: '<>f__AnonymousType0`1[System.String]' into property: 'src1'.
            // https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/issues/2397
            JsonElement serializedDistributedClaims = JsonSerializer.SerializeToElement(distributedClaimSources);

            Dictionary<string, object?> claimsCollection = new()
            {
                { "scp", "scope1 scope2 scope3" },
                { "groups", "src1" },
                { "_claim_sources", serializedDistributedClaims },
                { "wids", new List<string>() { "d74b8d81-39eb-4201-bd9f-9f1c4011e3c9", "18d14519-c4da-4ad4-936d-9a2de69d33cf", "9e513fc0-e8af-43b1-a6c7-949edb1967a3" } },
                { "int_array", new List<int>() { 1, 2, 3 } },
                { "bool_array", new List<bool>() { true, false, true } },
                { "roles", new List<string> { "anonymous", "authenticated", TEST_ROLE } },
                { "nullValuedClaim",  null},
                { "iat", 1706816426 }
            };

            ClaimsPrincipal principal = await CreateClaimsPrincipal(userClaims: claimsCollection);

            Mock<HttpContext> context = new();
            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            // Act
            Dictionary<string, string> claimsInRequestContext = AuthorizationResolver.GetProcessedUserClaims(context.Object);

            // Assert
            // The only role that should be present is the role set in the client role header. The claims collection
            // configured in the 'arrange' section of this test must include that role in the list of role claims.
            // DAB historically only sent a single role into MS SQL's session context, so changing this behavior
            // is a breaking change.
            Assert.AreEqual(expected: true, claimsInRequestContext.ContainsKey(AuthenticationOptions.ROLE_CLAIM_TYPE), message: "The 'roles' claim must be present.");
            Assert.AreEqual(expected: TEST_ROLE, claimsInRequestContext[AuthenticationOptions.ROLE_CLAIM_TYPE], message: "The roles claim should have the value:" + TEST_ROLE);

            // Ensure JSON arrays are reconstructed correctly aligning to the JWT token claim's value type
            Assert.AreEqual(expected: @"[""d74b8d81-39eb-4201-bd9f-9f1c4011e3c9"",""18d14519-c4da-4ad4-936d-9a2de69d33cf"",""9e513fc0-e8af-43b1-a6c7-949edb1967a3""]", claimsInRequestContext["wids"]);
            Assert.AreEqual(expected: "[1,2,3]", actual: claimsInRequestContext["int_array"]);
            Assert.AreEqual(expected: "[true,false,true]", actual: claimsInRequestContext["bool_array"]);
            Assert.AreEqual(expected: @"src1", actual: claimsInRequestContext["groups"]);
            Assert.AreEqual(expected: @"{""src1"":{""endpoint"":""https://graph.microsoft.com/v1.0/users/{userID}/getMemberObjects""}}", actual: claimsInRequestContext["_claim_sources"]);
            Assert.AreEqual(expected: "1706816426", actual: claimsInRequestContext["iat"]);
            Assert.AreEqual(expected: "", actual: claimsInRequestContext["nullValuedClaim"]);
        }

        [TestMethod]
        public void GetProcessedUserClaims_MultipleClaimsPreserveArrayValueTypes()
        {
            List<Claim> claims = new()
            {
                new("booleans", "true", ClaimValueTypes.Boolean),
                new("booleans", "false", ClaimValueTypes.Boolean),
                new("integers", "-1", ClaimValueTypes.Integer),
                new("integers", "2", ClaimValueTypes.Integer),
                new("integer32s", "-3", ClaimValueTypes.Integer32),
                new("integer32s", "4", ClaimValueTypes.Integer32),
                new("uinteger32s", "5", ClaimValueTypes.UInteger32),
                new("uinteger32s", "6", ClaimValueTypes.UInteger32),
                new("integer64s", "-7", ClaimValueTypes.Integer64),
                new("integer64s", "8", ClaimValueTypes.Integer64),
                new("uinteger64s", "9", ClaimValueTypes.UInteger64),
                new("uinteger64s", "10", ClaimValueTypes.UInteger64),
                new("doubles", "11", ClaimValueTypes.Double),
                new("doubles", "12", ClaimValueTypes.Double),
                new("strings", "first", ClaimValueTypes.String),
                new("strings", "second", ClaimValueTypes.String),
                new("jsonNulls", "null", JsonClaimValueTypes.JsonNull),
                new("jsonNulls", "null", JsonClaimValueTypes.JsonNull),
                new("jsonObjects", "{\"id\":1}", JsonClaimValueTypes.Json),
                new("jsonObjects", "{\"id\":2}", JsonClaimValueTypes.Json),
                new("customs", "alpha", ClaimValueTypes.DateTime),
                new("customs", "beta", ClaimValueTypes.DateTime)
            };
            ClaimsIdentity identity = new(claims, TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            DefaultHttpContext context = new() { User = new ClaimsPrincipal(identity) };

            Dictionary<string, string> processedClaims = AuthorizationResolver.GetProcessedUserClaims(context);

            Assert.AreEqual("[true,false]", processedClaims["booleans"]);
            Assert.AreEqual("[-1,2]", processedClaims["integers"]);
            Assert.AreEqual("[-3,4]", processedClaims["integer32s"]);
            Assert.AreEqual("[5,6]", processedClaims["uinteger32s"]);
            Assert.AreEqual("[-7,8]", processedClaims["integer64s"]);
            Assert.AreEqual("[9,10]", processedClaims["uinteger64s"]);
            Assert.AreEqual("[11,12]", processedClaims["doubles"]);
            Assert.AreEqual("[\"first\",\"second\"]", processedClaims["strings"]);
            Assert.AreEqual("[\"null\",\"null\"]", processedClaims["jsonNulls"]);
            Assert.AreEqual("[\"{\\u0022id\\u0022:1}\",\"{\\u0022id\\u0022:2}\"]", processedClaims["jsonObjects"]);
            Assert.AreEqual("[\"alpha\",\"beta\"]", processedClaims["customs"]);
            Assert.AreEqual(0, AuthorizationResolver.GetProcessedUserClaims(null).Count);
        }

        /// <summary>
        /// JWT token JSON payloads may not be flat and may contain nested JSON objects or arrays.
        /// This test validates that when dotnet's JWT processing code flattens the JWT token payload
        /// into Claim objects, the AuthorizationResolver.GetProcessedUserClaims(...) method correctly
        /// returns a dictionary where key=claimType and value= scalar value or serialized JSON array.
        /// This test enforces that DAB only processes one 'roles' claim whose value matches the x-ms-api-role
        /// header, which protects against regression.
        /// </summary>
        [TestMethod]
        public void UniqueClaimsResolvedForDbPolicy_SessionCtx_Usage()
        {
            // Arrange
            Mock<HttpContext> context = new();

            // Creat list of claims for testing
            List<Claim> claims = new()
            {
                new("scp", "openid"),
                new("sub", "Aa_0RISCzzZ-abC1De2fGHIjKLMNo123pQ4rStUVWXY"),
                new("oid", "55296aad-ea7f-4c44-9a4c-bb1e8d43a005"),
                new(AuthenticationOptions.ROLE_CLAIM_TYPE, TEST_ROLE),
                new(AuthenticationOptions.ROLE_CLAIM_TYPE, "ROLE2"),
                new(AuthenticationOptions.ROLE_CLAIM_TYPE, "ROLE3")
            };

            //Add identity object to the Mock context object.
            ClaimsIdentity identity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            identity.AddClaims(claims);

            ClaimsPrincipal principal = new();
            principal.AddIdentity(identity);

            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            // Act
            Dictionary<string, string> claimsInRequestContext = AuthorizationResolver.GetProcessedUserClaims(context.Object);

            // Assert
            Assert.AreEqual(expected: claims.Count - 1, actual: claimsInRequestContext.Count, message: "Unexpected number of claims. Expected a count of unique claim types.");
            Assert.AreEqual(expected: "openid", actual: claimsInRequestContext["scp"], message: "Expected the scp claim to be present.");
            Assert.AreEqual(expected: "Aa_0RISCzzZ-abC1De2fGHIjKLMNo123pQ4rStUVWXY", actual: claimsInRequestContext["sub"], message: "Expected the sub claim to be present.");
            Assert.AreEqual(expected: "55296aad-ea7f-4c44-9a4c-bb1e8d43a005", actual: claimsInRequestContext["oid"], message: "Expected the oid claim to be present.");
            Assert.AreEqual(claimsInRequestContext[AuthenticationOptions.ROLE_CLAIM_TYPE], actual: TEST_ROLE, message: "The roles claim should have the value:" + TEST_ROLE);
            Assert.AreEqual(expected: "[\"" + TEST_ROLE + "\",\"ROLE2\",\"ROLE3\"]", actual: claimsInRequestContext[AuthenticationOptions.ORIGINAL_ROLE_CLAIM_TYPE], message: "Original roles should be preserved in a new context");
        }

        /// <summary>
        /// Validates that AuthorizationResolver.GetProcessedUserClaims(httpContext) does not resolve claims sourced from
        /// an unauthenticated ClaimsIdentity object within a ClaimsPrincipal.
        /// While no scenarios currently inject an unauthenticated ClaimsIdentity object into a ClaimsPrincipal,
        /// any scenarios that do so will have their unauthenticated ClaimsIdentity claims ignored.
        /// </summary>
        [TestMethod]
        public void ValidateUnauthenticatedUserClaimsAreNotResolvedWhenProcessingUserClaims()
        {
            // Arrange
            Mock<HttpContext> context = new();

            // Create authenticated ClaimsIdentity object with list of claims.
            List<Claim> authenticatedUserclaims = new()
            {
                new("scp", "openid", ClaimValueTypes.String),
                new("oid", "55296aad-ea7f-4c44-9a4c-bb1e8d43a005", ClaimValueTypes.String),
                new(AuthenticationOptions.ROLE_CLAIM_TYPE, TEST_ROLE, ClaimValueTypes.String),
            };

            //Add identity object to the Mock context object.
            ClaimsIdentity authenticatedIdentity = new(TEST_AUTHENTICATION_TYPE, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            authenticatedIdentity.AddClaims(authenticatedUserclaims);

            // Create unauthenticated ClaimsIdentity object with list of claims.
            List<Claim> unauthenticatedClaims = new()
            {
                new("scp", "invalidScope", ClaimValueTypes.String),
                new("oid", "1337", ClaimValueTypes.String),
                new(AuthenticationOptions.ROLE_CLAIM_TYPE, "Don't_Parse_This_Role",ClaimValueTypes.String)
            };

            // ClaimsIdentity is unauthenticated because the authenticationType is null.
            ClaimsIdentity unauthenticatedIdentity = new(authenticationType: null, TEST_CLAIMTYPE_NAME, AuthenticationOptions.ROLE_CLAIM_TYPE);
            unauthenticatedIdentity.AddClaims(unauthenticatedClaims);

            //Add identities object to the Mock context object.
            ClaimsPrincipal principal = new();
            principal.AddIdentity(authenticatedIdentity);
            principal.AddIdentity(unauthenticatedIdentity);

            context.Setup(x => x.User).Returns(principal);
            context.Setup(x => x.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER]).Returns(TEST_ROLE);

            // Act
            Dictionary<string, string> resolvedClaims = AuthorizationResolver.GetProcessedUserClaims(context.Object);

            // Assert
            Assert.AreEqual(expected: authenticatedUserclaims.Count + 1, actual: resolvedClaims.Count, message: "Only " + (authenticatedUserclaims.Count + 1) + " claims should be present.");
            Assert.AreEqual(expected: "openid", actual: resolvedClaims["scp"], message: "Unexpected scp claim returned.");

            bool didResolveUnauthenticatedRoleClaim = resolvedClaims[AuthenticationOptions.ROLE_CLAIM_TYPE] == "Don't_Parse_This_Role";
            Assert.AreEqual(expected: false, actual: didResolveUnauthenticatedRoleClaim, message: "Unauthenticated roles claim erroneously resolved.");

            bool didResolveUnauthenticatedOidClaim = resolvedClaims["oid"] == "1337";
            Assert.AreEqual(expected: false, actual: didResolveUnauthenticatedRoleClaim, message: "Unauthenticated oid claim erroneously resolved.");
        }

        [DataTestMethod]
        [DataRow(null, "", DisplayName = "No policy")]
        [DataRow("@item.id eq @claims.userId and @item.owner_id ne 1", "id,owner_id", DisplayName = "Fields next to a claim")]
        [DataRow("@item.name eq '@item.geom'", "name", DisplayName = "Reference inside a string literal")]
        [DataRow("@item.name ne 'it''s @item.geom' or @item.id gt 1", "name,id", DisplayName = "Escaped quote inside a string literal")]
        public void GetFieldReferencesInDatabasePolicySkipsStringLiterals(string policy, string expectedFields)
        {
            Assert.AreEqual(expectedFields, string.Join(",", AuthorizationResolver.GetFieldReferencesInDatabasePolicy(policy)));
        }
        #endregion

        #region Helpers
        /// <summary>
        /// Creates code-first in-memory RuntimeConfig.
        /// </summary>
        /// <param name="entityName">Name of the entity.</param>
        /// <param name="roleName">Role permitted to access entity.</param>
        /// <param name="operation">Operation to allow on role</param>
        /// <param name="includedCols">Allowed columns to access for operation defined on role.</param>
        /// <param name="excludedCols">Excluded columns to access for operation defined on role.</param>
        /// <param name="requestPolicy">Request authorization policy. (Support TBD)</param>
        /// <param name="databasePolicy">Database authorization policy.</param>
        /// <returns>Mocked RuntimeConfig containing metadata provided in method arguments.</returns>
        private static RuntimeConfig InitRuntimeConfig(
            string entityName = "SampleEntity",
            string roleName = "Reader",
            EntityActionOperation operation = EntityActionOperation.Create,
            HashSet<string>? includedCols = null,
            HashSet<string>? excludedCols = null,
            string? requestPolicy = null,
            string? databasePolicy = null
            )
        {
            EntityActionFields fieldsForRole = new(
                Include: includedCols,
                Exclude: excludedCols ?? new());

            EntityActionPolicy policy = new(
                    Request: requestPolicy,
                    Database: databasePolicy);

            EntityAction operationForRole = new(
                Action: operation,
                Fields: fieldsForRole,
                Policy: policy);

            EntityPermission permissionForEntity = new(
                Role: roleName,
                Actions: new[] { operationForRole });

            return BuildTestRuntimeConfig(new[] { permissionForEntity }, entityName);
        }

        private static RuntimeConfig BuildTestRuntimeConfig(EntityPermission[] permissions, string entityName)
        {
            Entity sampleEntity = new(
                Source: new(entityName, EntitySourceType.Table, null, null),
                Fields: null,
                Rest: new(Enabled: true),
                GraphQL: new("", ""),
                Permissions: permissions,
                Relationships: null,
                Mappings: null);

            Dictionary<string, Entity> entityMap = new()
            {
                { entityName, sampleEntity }
            };

            RuntimeConfig runtimeConfig = new(
                Schema: "UnitTestSchema",
                DataSource: new DataSource(DatabaseType: DatabaseType.MSSQL, "", new()),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: new(),
                    Host: new(null, null)
                ),
                Entities: new(entityMap)
            );
            return runtimeConfig;
        }

        /// <summary>
        /// Returns a ClaimsPrincipal object created from a jwt token which uses either the provided
        /// claimsCollection or a default claimsCollection capturing various value types of possible claims.
        /// Value types include:
        /// - space delimited string for scp claim
        /// - JSON String array (roles)
        /// - JSON object (distributed groups claim)
        /// - JSON int/bool array (theoretical, though not in EntraID access token)
        /// </summary>
        /// <param name="userClaims">Test configured collection of claims to include in ClientPrincipal</param>
        /// <returns>Authenticated ClaimsPrincipal with user specified or default claims</returns>
        private async static Task<ClaimsPrincipal> CreateClaimsPrincipal(Dictionary<string, object?>? userClaims = null)
        {
            if (userClaims is null)
            {
                Dictionary<string, object> distributedClaimSources = new()
                {
                    ["src1"] = new { endpoint = "https://graph.microsoft.com/v1.0/users/{userID}/getMemberObjects" }
                };

                userClaims = new()
                {
                    { "scope", "scope1 scope2 scope3" },
                    { "groups", "src1" },
                    { "_claim_sources", distributedClaimSources},
                    { "wids", new List<string>() { "d74b8d81-39eb-4201-bd9f-9f1c4011e3c9", "18d14519-c4da-4ad4-936d-9a2de69d33cf", "9e513fc0-e8af-43b1-a6c7-949edb1967a3" } },
                    { "int_array", new List<int>() { 1, 2, 3 } },
                    { "bool_array", new List<bool>() { true, false, true } },
                    { "roles", new List<string> { "anonymous", "authenticated", TEST_ROLE } },
                    { "nullValuedClaim",  null}
                };
            }

            RsaSecurityKey signingKey = new(RSA.Create(2048));
            SecurityTokenDescriptor tokenDescriptor = new()
            {
                Audience = "d727a7e8-1af4-4ce0-8c56-f3107f10bbfd",
                Issuer = "https://fabrikam.com",
                Claims = userClaims,
                NotBefore = DateTime.Now.AddHours(-1),
                Expires = DateTime.Now.AddHours(1),
                SigningCredentials = new(key: signingKey, algorithm: SecurityAlgorithms.RsaSsaPssSha256)
            };

            JsonWebTokenHandler tokenHandler = new();
            string jwtToken = tokenHandler.CreateToken(tokenDescriptor);
            HttpContext context = await WebHostBuilderHelper.SendRequestAndGetHttpContextState(key: signingKey, token: jwtToken);
            return context.User;
        }
        #endregion
    }
}
