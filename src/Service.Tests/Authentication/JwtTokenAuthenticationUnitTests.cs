// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.AuthenticationHelpers;
using Azure.DataApiBuilder.Core.Authorization;
using Azure.DataApiBuilder.Core.Configurations;
using Azure.DataApiBuilder.Service.Tests.Authentication.Helpers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.Authentication
{
    /// <summary>
    /// Tests that JwtMiddleware properly return 401 when a JWT token
    /// is not valid nor trusted based on config values and token content.
    /// - Usage of RSASecurityKey to simulate JWT signed with alg: PS256,
    ///   as RSA spec requires the alg in new token signing apps.
    ///   https://datatracker.ietf.org/doc/html/rfc8017#section-8
    /// - Usage of X509Certificate2 to simulate signed tokens that include {kid} claim in JWT header
    ///   This claim is optional, though used in providers like Azure AD.
    /// - Exception language from aspnetcore:
    ///   https://github.com/dotnet/aspnetcore/blob/main/src/Security/Authentication/JwtBearer/src/JwtBearerHandler.cs#L309-L339
    /// </summary>
    [TestClass]
    public class JwtTokenAuthenticationUnitTests
    {
        private const string AUDIENCE = "d727a7e8-1af4-4ce0-8c56-f3107f10bbfd";
        private const string BAD_AUDIENCE = "1337-314159";
        private const string ISSUER = "https://login.microsoftonline.com/291bf275-ea78-4cde-84ea-21309a43a567/v2.0";
        private const string LOCAL_ISSUER = "https://goodissuer.com";
        private const string BAD_ISSUER = "https://badactor.com";
        private const string CHALLENGE_HEADER = "WWW-Authenticate";

        #region Positive Tests

        /// <summary>
        /// JWT is valid as it contains no errors caught by negative tests
        /// library(Microsoft.AspNetCore.Authentication.JwtBearer) validation methods
        /// </summary>
        [DataTestMethod]
        [DataRow(null, DisplayName = "Authenticated role - X-MS-API-ROLE is not sent")]
        [DataRow("author", DisplayName = "Authenticated role - existing X-MS-API-ROLE is honored")]
        [TestMethod]
        public async Task TestValidToken(string clientRoleHeader)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                notBefore: DateTime.UtcNow.AddDays(-1),
                expirationTime: DateTime.UtcNow.AddDays(1),
                signingKey: key
                );

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader);
            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.AreEqual(
                expected: (int)HttpStatusCode.OK,
                actual: postMiddlewareContext.Response.StatusCode);
            Assert.AreEqual(
                expected: clientRoleHeader is not null ? clientRoleHeader : AuthorizationType.Authenticated.ToString(),
                actual: postMiddlewareContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        /// <summary>
        /// Regression test for https://github.com/Azure/data-api-builder/issues/3541
        /// A JWT-configured provider whose name is not an out-of-box provider (e.g. "Custom") must
        /// resolve to the same "Bearer" scheme the JWT handler is registered under. Previously this
        /// resolved to the unregistered "OAuthAuthentication" scheme, causing AuthenticateAsync to
        /// throw "No authentication handler is registered for the scheme 'OAuthAuthentication'".
        /// </summary>
        [DataTestMethod]
        [DataRow("Custom", DisplayName = "Custom JWT provider authenticates via the Bearer scheme")]
        [DataRow("AzureAD", DisplayName = "AzureAD JWT provider authenticates via the Bearer scheme")]
        [DataRow("EntraID", DisplayName = "EntraID JWT provider authenticates via the Bearer scheme")]
        [TestMethod]
        public async Task TestValidToken_JwtConfiguredProviders(string provider)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                notBefore: DateTime.UtcNow.AddDays(-1),
                expirationTime: DateTime.UtcNow.AddDays(1),
                signingKey: key
                );

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader: null,
                    authOptions: new AuthenticationOptions(Provider: provider));

            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.AreEqual(
                expected: (int)HttpStatusCode.OK,
                actual: postMiddlewareContext.Response.StatusCode);
            Assert.AreEqual(
                expected: AuthorizationType.Authenticated.ToString(),
                actual: postMiddlewareContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        /// <summary>
        /// Test to validate that the user request is treated with anonymous role when
        /// the jwt token is missing.
        /// </summary>
        /// <returns></returns>
        [DataTestMethod]
        [DataRow(null, DisplayName = "Anonymous role - X-MS-API-ROLE is not sent")]
        [DataRow("author", DisplayName = "Anonymous role - existing X-MS-API-ROLE is not honored")]
        [TestMethod]
        public async Task TestMissingJwtToken(string clientRoleHeader)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = null;
            HttpContext postMiddlewareContext
                = await SendRequestAndGetHttpContextState(key, token, clientRoleHeader);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.AreEqual(
                expected: (int)HttpStatusCode.OK,
                actual: postMiddlewareContext.Response.StatusCode);
            Assert.AreEqual(
                expected: AuthorizationType.Anonymous.ToString(),
                actual: postMiddlewareContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        [DataTestMethod]
        [DataRow("admin", HttpStatusCode.OK, DisplayName = "X-MS-API-ROLE selects an extracted role")]
        [DataRow("writer", HttpStatusCode.Forbidden, DisplayName = "X-MS-API-ROLE fails for a role absent from the token")]
        [DataRow("Admin", HttpStatusCode.Forbidden, DisplayName = "X-MS-API-ROLE matching is case-sensitive")]
        public async Task TestCustomJwtExtractedRolesWithClientRoleHeader(string clientRoleHeader, HttpStatusCode expectedStatusCode)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object>
                {
                    { "realm_access", new Dictionary<string, object> { { "roles", new[] { "admin" } } } }
                });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader,
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER, RolesPath: "realm_access.roles")),
                    useAuthorizationMiddleware: true);

            Assert.AreEqual((int)expectedStatusCode, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.IsInRole("admin"));
        }

        [TestMethod("User.IsInRole works with normalized Custom JWT roles")]
        public async Task TestCustomJwtExtractedRolesUserIsInRole()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object>
                {
                    { "scope", "read:orders write:orders read:orders" }
                });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader: "read:orders",
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER, RolesPath: "scope", RolesFormat: JwtOptions.ROLES_FORMAT_DELIMITED_STRING)));

            Assert.AreEqual((int)HttpStatusCode.OK, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.IsInRole("read:orders"));
            Assert.IsTrue(postMiddlewareContext.User.IsInRole("write:orders"));
            Assert.AreEqual(1, postMiddlewareContext.User.Claims.Count(claim => claim.Type == AuthenticationOptions.ROLE_CLAIM_TYPE && claim.Value == "read:orders"));
        }

        [TestMethod("@claims.roles sees normalized Custom JWT roles")]
        public async Task TestCustomJwtExtractedRolesClaimsPolicy()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object>
                {
                    { "roles_csv", " admin,writer,admin" }
                });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader: "admin",
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER, RolesPath: "roles_csv", RolesFormat: JwtOptions.ROLES_FORMAT_DELIMITED_STRING, RolesDelimiter: ",")));

            Dictionary<string, List<Claim>> claimsInRequestContext = AuthorizationResolver.GetAllAuthenticatedUserClaims(postMiddlewareContext);

            Assert.IsTrue(claimsInRequestContext.TryGetValue(AuthenticationOptions.ROLE_CLAIM_TYPE, out List<Claim> selectedRoleClaim));
            Assert.AreEqual("admin", selectedRoleClaim.Single().Value);
            Assert.IsTrue(claimsInRequestContext.TryGetValue(AuthenticationOptions.ORIGINAL_ROLE_CLAIM_TYPE, out List<Claim> originalRoleClaims));
            CollectionAssert.AreEqual(
                new[] { "admin", "writer" },
                originalRoleClaims.Select(claim => claim.Value).ToArray());
        }

        [TestMethod("Missing configured claim with X-MS-API-ROLE returns Forbidden")]
        public async Task TestCustomJwtMissingRoleClaimReturnsForbidden()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object> { { "groups", new[] { "admin" } } });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader: "admin",
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER)),
                    useAuthorizationMiddleware: true);

            Assert.AreEqual((int)HttpStatusCode.Forbidden, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
        }

        [TestMethod("Wrong rolesFormat type fails authentication")]
        public async Task TestCustomJwtRoleExtractionFormatFailureReturnsUnauthorized()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object> { { "roles", "admin" } });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader: "admin",
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER)));

            Assert.AreEqual((int)HttpStatusCode.Unauthorized, postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
        }

        [TestMethod("Missing configured claim without X-MS-API-ROLE uses Authenticated role")]
        public async Task TestCustomJwtMissingRoleClaimWithoutHeaderUsesAuthenticatedRole()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object> { { "groups", new[] { "admin" } } });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER)));

            Assert.AreEqual((int)HttpStatusCode.OK, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.AreEqual(
                expected: AuthorizationType.Authenticated.ToString(),
                actual: postMiddlewareContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        [DataTestMethod]
        [DataRow(null, HttpStatusCode.OK, DisplayName = "Header omitted with no extracted Custom JWT roles")]
        [DataRow("Authenticated", HttpStatusCode.OK, DisplayName = "System Authenticated role is allowed for authenticated Custom JWT")]
        [DataRow("admin", HttpStatusCode.Forbidden, DisplayName = "Non-system role absent from token is rejected")]
        public async Task TestCustomJwtNoExtractedRolesClientRoleBehavior(string clientRoleHeader, HttpStatusCode expectedStatusCode)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key,
                claims: new Dictionary<string, object>
                {
                    { "roles", Array.Empty<string>() }
                });

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    clientRoleHeader,
                    authOptions: new AuthenticationOptions(
                        Provider: AuthenticationOptions.CUSTOM_AUTHENTICATION,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER)),
                    useAuthorizationMiddleware: true);

            Assert.AreEqual((int)expectedStatusCode, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.IsFalse(postMiddlewareContext.User.IsInRole("admin"));
        }

        [DataTestMethod]
        [DataRow("AzureAD")]
        [DataRow("EntraID")]
        public async Task TestNonCustomJwtBehaviorUnchangedWhenCustomRoleSettingsOmitted(string authenticationProvider)
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                signingKey: key);

            HttpContext postMiddlewareContext =
                await SendRequestAndGetHttpContextState(
                    key,
                    token,
                    authOptions: new AuthenticationOptions(
                        Provider: authenticationProvider,
                        Jwt: new JwtOptions(AUDIENCE, LOCAL_ISSUER)));

            Assert.AreEqual((int)HttpStatusCode.OK, postMiddlewareContext.Response.StatusCode);
            Assert.IsTrue(postMiddlewareContext.User.Identity.IsAuthenticated);
            Assert.AreEqual(
                expected: AuthorizationType.Authenticated.ToString(),
                actual: postMiddlewareContext.Request.Headers[AuthorizationResolver.CLIENT_ROLE_HEADER],
                ignoreCase: true);
        }

        /// <summary>
        /// JWT is expired and should not be accepted.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_LifetimeExpired()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                notBefore: DateTime.UtcNow.AddDays(-2),
                expirationTime: DateTime.UtcNow.AddDays(-1),
                signingKey: key
                );

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, token);
            Assert.AreEqual(
                expected: (int)HttpStatusCode.Unauthorized,
                actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token") && headerValue[0].Contains($"The token expired at"));
        }

        /// <summary>
        /// JWT notBefore date is in the future.
        /// JWT is not YET valid and causes validation failure.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_NotYetValid()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(
                audience: AUDIENCE,
                issuer: LOCAL_ISSUER,
                notBefore: DateTime.UtcNow.AddDays(1),
                expirationTime: DateTime.UtcNow.AddDays(2),
                signingKey: key
                );

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, token);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token") && headerValue[0].Contains($"The token is not valid before"));
        }

        /// <summary>
        /// JWT contains audience not configured in TestServer Authentication options.
        /// Mismatch to configuration causes validation failure.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_BadAudience()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(audience: BAD_AUDIENCE, issuer: LOCAL_ISSUER, signingKey: key);

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, token);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);

            // Microsoft.IdentityModel.Tokens version 8.8+ scrubs the Audience from the error message
            // This behavior can be disabled with AppContext.SetSwitch("Switch.Microsoft.IdentityModel.DoNotScrubExceptions", true);
            // See https://aka.ms/identitymodel/app-context-switches
            string expectedAudienceInErrorMessage = AppContext.TryGetSwitch("Switch.Microsoft.IdentityModel.DoNotScrubExceptions", out bool isExceptionScrubbingDisabled) && isExceptionScrubbingDisabled
                ? BAD_AUDIENCE
                : "(null)";

            Assert.IsTrue(headerValue[0].Contains("invalid_token") && headerValue[0].Contains($"The audience '{expectedAudienceInErrorMessage}' is invalid"));
        }

        /// <summary>
        /// JWT contains issuer not configured in TestServer Authentication options.
        /// Mismatch to configuration causes validation failure.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_BadIssuer()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(audience: AUDIENCE, issuer: BAD_ISSUER, signingKey: key);

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, token);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token") && headerValue[0].Contains($"The issuer '{BAD_ISSUER}' is invalid"));
        }

        /// <summary>
        /// JWT signed with unrecognized/unconfigured cert.
        /// Resulting in unrecognized (kid) claim value
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_InvalidSigningKey()
        {
            X509Certificate2 selfSignedCert = AuthTestCertHelper.CreateSelfSignedCert(hostName: LOCAL_ISSUER);
            X509Certificate2 altCert = AuthTestCertHelper.CreateSelfSignedCert(hostName: BAD_ISSUER);

            SecurityKey key = new X509SecurityKey(selfSignedCert);
            SecurityKey badKey = new X509SecurityKey(altCert);

            string token = CreateJwt(audience: AUDIENCE, issuer: LOCAL_ISSUER, signingKey: badKey);

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, token);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token") && headerValue[0].Contains($"The signature key was not found"));
        }

        /// <summary>
        /// JWT signed with key not registered in the server should result in failed authentication
        /// characterized with an HTTP 401 Unauthorized response due to an "invalid signature" error.
        /// If this test fails, check the console output for the error:
        /// "Bearer was not authenticated. Failure message: IDX10503: Signature validation failed."
        /// </summary>
        [TestMethod("JWT signed with unrecognized/unconfigured key, results in signature key not found")]
        public async Task TestInvalidToken_InvalidSignature()
        {
            // Arrange
            RsaSecurityKey tokenIssuerSigningKey = CreateRsaSigningKeyForTest();

            // Create a JWT token with a signing key differnt than the key
            // used by the server to validate the IssuerSigningKey
            // -> Exercises the ValidateIssuerSigningKey validator
            // https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/wiki/ValidatingTokens
            RsaSecurityKey badKey = CreateRsaSigningKeyForTest();
            string badToken = CreateJwt(audience: AUDIENCE, issuer: LOCAL_ISSUER, signingKey: badKey);

            // Act
            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(
                key: tokenIssuerSigningKey,
                token: badToken);

            // Assert
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);

            bool isResponseContentValid = headerValue[0].Contains("invalid_token") && headerValue[0].Contains("The signature key was not found");
            Assert.IsTrue(condition: isResponseContentValid, message: "Expected JWT signature validation failure.");
        }

        /// <summary>
        /// JWT with intentionally scrambled signature.
        /// JWT signed with cert adding KID (keyID) claim to token.
        /// Even with valid key, invalid signature still fails validation.
        /// </summary>
        [TestMethod]
        public async Task TestInvalidToken_InvalidSignatureUsingCert()
        {
            X509Certificate2 selfSignedCert = AuthTestCertHelper.CreateSelfSignedCert(hostName: LOCAL_ISSUER);
            SecurityKey key = new X509SecurityKey(selfSignedCert);

            string token = CreateJwt(audience: AUDIENCE, issuer: LOCAL_ISSUER, signingKey: key);
            string tokenForgedSignature = ModifySignature(token, removeSig: false);

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, tokenForgedSignature);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token"));
        }

        /// <summary>
        /// JWT token striped of signature should fail (401) even if all other validation passes.
        /// Challenge header (WWW-Authenticate) only states invalid_token here.
        /// </summary>
        [TestMethod("JWT with no signature should result in 401")]
        public async Task TestInvalidToken_NoSignature()
        {
            RsaSecurityKey key = new(RSA.Create(2048));
            string token = CreateJwt(audience: AUDIENCE, issuer: LOCAL_ISSUER, signingKey: key);
            string tokenNoSignature = ModifySignature(token, removeSig: true);

            HttpContext postMiddlewareContext = await SendRequestAndGetHttpContextState(key, tokenNoSignature);
            Assert.AreEqual(expected: (int)HttpStatusCode.Unauthorized, actual: postMiddlewareContext.Response.StatusCode);
            Assert.IsFalse(postMiddlewareContext.User.Identity.IsAuthenticated);
            StringValues headerValue = GetChallengeHeader(postMiddlewareContext);
            Assert.IsTrue(headerValue[0].Contains("invalid_token"));
        }
        #endregion

        #region Helper Methods
        /// <summary>
        /// Configures test server with bare minimum middleware
        /// and configures Authentication options with passed in SecurityKey
        /// </summary>
        /// <param name="key"></param>
        /// <param name="authOptions">Runtime authentication configuration.</param>
        /// <param name="useAuthorizationMiddleware">Whether to validate the selected client role.</param>
        /// <returns>IHost</returns>
        private static async Task<IHost> CreateWebHostCustomIssuer(SecurityKey key, AuthenticationOptions authOptions = null, bool useAuthorizationMiddleware = false)
        {
            // Setup RuntimeConfigProvider object for the pipeline.
            MockFileSystem fileSystem = new();
            FileSystemRuntimeConfigLoader fileSystemRuntimeConfigLoader = new(new MockFileSystem());
            authOptions ??= new()
            {
                Provider = "AzureAD"
            };

            RuntimeConfig runtimeConfig = RuntimeConfigAuthHelper.CreateTestConfigWithAuthNProvider(authOptions);
            fileSystemRuntimeConfigLoader.RuntimeConfig = runtimeConfig;
            RuntimeConfigProvider runtimeConfigProvider = new(fileSystemRuntimeConfigLoader);

            return await new HostBuilder()
                .ConfigureWebHost(webBuilder =>
                {
                    webBuilder
                        .UseTestServer()
                        .ConfigureServices(services =>
                        {
                            services.AddAuthentication(defaultScheme: JwtBearerDefaults.AuthenticationScheme)
                                .AddJwtBearer(options =>
                                {
                                    options.Audience = AUDIENCE;
                                    options.TokenValidationParameters = new()
                                    {
                                        // Valiate the JWT Audience (aud) claim
                                        ValidAudience = AUDIENCE,
                                        ValidateAudience = true,

                                        // Validate the JWT Issuer (iss) claim
                                        ValidIssuer = LOCAL_ISSUER,
                                        ValidateIssuer = true,

                                        // The signing key must match
                                        ValidateIssuerSigningKey = true,
                                        IssuerSigningKey = key,

                                        // Lifetime
                                        ValidateLifetime = true,

                                        RoleClaimType = AuthenticationOptions.ROLE_CLAIM_TYPE
                                    };
                                    options.ConfigureCustomJwtRoleExtraction(authOptions);
                                });
                            services.AddAuthorization();
                            services.AddSingleton<RuntimeConfigProvider>(sp => runtimeConfigProvider);
                        })
                        .ConfigureLogging(o =>
                        {
                            o.AddFilter(levelFilter => levelFilter <= LogLevel.Information);
                            o.AddDebug();
                            o.AddConsole();
                        })
                        .Configure(app =>
                        {
                            app.UseAuthentication();
                            app.UseClientRoleHeaderAuthenticationMiddleware();
                            if (useAuthorizationMiddleware)
                            {
                                app.UseClientRoleHeaderAuthorizationMiddleware();
                            }

                            // app.Run acts as terminating middleware to return 200 if we reach it. Without this,
                            // the Middleware pipeline will return 404 by default.
                            app.Run(async (context) =>
                            {
                                context.Response.StatusCode = (int)HttpStatusCode.OK;
                                await context.Response.WriteAsync("Successfully validated token!");
                                await context.Response.StartAsync();
                            });
                        });
                })
                .StartAsync();
        }

        /// <summary>
        /// Creates the TestServer with the minimum middleware setup necessary to
        /// test JwtAuthenticationMiddlware
        /// Sends a request with the passed in token to the TestServer created.
        /// </summary>
        /// <param name="key">The signing key used for TestServer's IssuerSigningKey field.</param>
        /// <param name="token">The JWT value to test against the TestServer</param>
        /// <returns></returns>
        private static async Task<HttpContext> SendRequestAndGetHttpContextState(
            SecurityKey key,
            string token,
            string clientRoleHeader = null,
            AuthenticationOptions authOptions = null,
            bool useAuthorizationMiddleware = false)
        {
            using IHost host = await CreateWebHostCustomIssuer(key, authOptions, useAuthorizationMiddleware);
            TestServer server = host.GetTestServer();

            return await server.SendAsync(context =>
            {
                if (token is not null)
                {
                    StringValues headerValue = new(new string[] { $"Bearer {token}" });
                    KeyValuePair<string, StringValues> authHeader = new("Authorization", headerValue);
                    context.Request.Headers.Add(authHeader);
                }

                if (clientRoleHeader is not null)
                {
                    KeyValuePair<string, StringValues> easyAuthHeader =
                        new(AuthorizationResolver.CLIENT_ROLE_HEADER, clientRoleHeader);
                    context.Request.Headers.Add(easyAuthHeader);
                }

                context.Request.Scheme = "https";
            });
        }

        /// <summary>
        /// Creates a JWT token with self signed cert or RSAKey.
        /// Resources:
        /// https://devblogs.microsoft.com/dotnet/jwt-validation-and-authorization-in-asp-net-core/
        /// https://stackoverflow.com/questions/59255124/postman-returns-401-despite-the-valid-token-distributed-for-a-secure-endpoint
        /// https://jasonwatmore.com/post/2020/07/21/aspnet-core-3-create-and-validate-jwt-tokens-use-custom-jwt-middleware
        /// </summary>
        /// <param name="signingCert"></param>
        /// <returns></returns>
        private static string CreateJwt(
            string audience = AUDIENCE,
            string issuer = ISSUER,
            DateTime? notBefore = null,
            DateTime? expirationTime = null,
            SecurityKey signingKey = null,
            Dictionary<string, object> claims = null)
        {
            JsonWebTokenHandler jsonWebTokenHandler = new();
            SecurityTokenDescriptor tokenDescriptor = new()
            {
                Audience = audience,
                Issuer = issuer,
                Subject = new ClaimsIdentity(new[] { new Claim("id", "1337-314159"), new Claim("userId", "777"), new Claim(ClaimTypes.Name, "ladybird") }),
                Claims = claims,
                NotBefore = notBefore,
                Expires = expirationTime,
                SigningCredentials = new(key: signingKey, algorithm: SecurityAlgorithms.RsaSha256)
            };

            return jsonWebTokenHandler.CreateToken(tokenDescriptor);
        }

        /// <summary>
        /// The JWS representation of a JWT is formatted as: Header.Payload.Signature
        /// RFC: https://www.rfc-editor.org/rfc/rfc7515.html#appendix-A.3.1
        /// 
        /// Scramble or arbitrarily set the Signature value after the second period (.)
        /// This method assumes a properly formatted, but not necessarily valid, JWT.
        /// 
        /// remove(false) -> JWT of form Header.Payload.ModifiedSignature
        /// remove(true) -> JWT of form Header.Payload
        /// </summary>
        /// <param name="token"></param>
        /// <returns>Modified JWT</returns>
        private static string ModifySignature(string token, bool removeSig)
        {
            int headerEnd = token.IndexOf('.');
            int signatureBegin = token.IndexOf('.', headerEnd + 1);

            if (removeSig)
            {
                return token.Remove(signatureBegin);
            }
            else
            {
                return token.Insert(signatureBegin + 1, "abcdefg");
            }
        }

        /// <summary>
        /// Returns the value of the challenge header
        /// index[0] value:
        /// "Bearer error=\"invalid_token\", error_description=\"The audience '1337-314159' is invalid\""
        /// </summary>
        /// <param name="context"></param>
        /// <returns></returns>
        private static StringValues GetChallengeHeader(HttpContext context)
        {
            Assert.IsTrue(context.Response.Headers.ContainsKey(CHALLENGE_HEADER));
            return context.Response.Headers[CHALLENGE_HEADER];
        }

        private static RsaSecurityKey CreateRsaSigningKeyForTest()
        {
            RsaSecurityKey key = new(RSA.Create(2048))
            {
                KeyId = Guid.NewGuid().ToString()
            };

            return key;
        }
        #endregion
    }
}
