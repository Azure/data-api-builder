// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Azure.DataApiBuilder.Config;
using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Azure.DataApiBuilder.Service.Tests.UnitTests
{
    [TestClass]
    public class ConfigureJwtBearerOptionsTests
    {
        [TestMethod]
        public void Configure_HotReloadDisabled_DoesNotChangeOptions()
        {
            RuntimeConfigProvider provider = CreateProvider(
                CreateConfig(HostMode.Production, new AuthenticationOptions("AzureAD", new JwtOptions("aud", "https://issuer"))));
            provider.IsLateConfigured = true;
            JwtBearerOptions options = new() { MapInboundClaims = true, Audience = "original" };

            new ConfigureJwtBearerOptions(provider).Configure("Bearer", options);

            Assert.IsTrue(options.MapInboundClaims);
            Assert.AreEqual("original", options.Audience);
        }

        [TestMethod]
        public void Configure_MissingAuthentication_DoesNotChangeOptions()
        {
            RuntimeConfigProvider provider = CreateProvider(CreateConfig(HostMode.Development, authentication: null));
            JwtBearerOptions options = new() { MapInboundClaims = true };

            new ConfigureJwtBearerOptions(provider).Configure("Bearer", options);

            Assert.IsTrue(options.MapInboundClaims);
            Assert.IsNull(options.Audience);
        }

        [DataTestMethod]
        [DataRow("Custom")]
        [DataRow("AzureAD")]
        [DataRow("EntraID")]
        public void Configure_JwtAuthentication_UpdatesAllTokenOptions(string providerName)
        {
            RuntimeConfigProvider provider = CreateProvider(CreateConfig(
                HostMode.Development,
                new AuthenticationOptions(providerName, new JwtOptions("api://audience", "https://issuer.example"))));
            JwtBearerOptions options = new() { MapInboundClaims = true };
            ConfigureJwtBearerOptions configurator = new(provider);

            configurator.Configure(options);

            Assert.IsFalse(options.MapInboundClaims);
            Assert.AreEqual("api://audience", options.Audience);
            Assert.AreEqual("https://issuer.example", options.Authority);
            Assert.AreEqual("api://audience", options.TokenValidationParameters.ValidAudience);
            Assert.AreEqual("https://issuer.example", options.TokenValidationParameters.ValidIssuer);
            Assert.AreEqual(AuthenticationOptions.ROLE_CLAIM_TYPE, options.TokenValidationParameters.RoleClaimType);
        }

        /// <summary>
        /// For Microsoft Entra ID providers, in any casing and host mode, the issuer published for a
        /// signing key must match the token's issuer.
        /// </summary>
        [DataTestMethod]
        [DataRow(HostMode.Production, "AzureAD")]
        [DataRow(HostMode.Production, "EntraID")]
        [DataRow(HostMode.Production, "azuread")]
        [DataRow(HostMode.Production, "entraid")]
        [DataRow(HostMode.Development, "AzureAD")]
        [DataRow(HostMode.Development, "EntraID")]
        [DataRow(HostMode.Development, "azuread")]
        [DataRow(HostMode.Development, "entraid")]
        public async Task EntraIdProvider_ValidatesSigningKeyIssuer(HostMode mode, string providerName)
        {
            const string issuer = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0";
            const string otherIssuer = "https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0";
            const string audience = "api://audience";

            RuntimeConfigProvider provider = CreateProvider(CreateConfig(
                mode,
                new AuthenticationOptions(providerName, new JwtOptions(audience, issuer))));
            TokenValidationParameters parameters = mode is HostMode.Production
                ? GetStartupTokenValidationParameters(provider)
                : GetHotReloadTokenValidationParameters(provider);

            using RSA rsa = RSA.Create(2048);
            RsaSecurityKey signingKey = new(rsa) { KeyId = "test-key" };
            JsonWebTokenHandler handler = new();
            string token = handler.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                Claims = new Dictionary<string, object> { ["tid"] = "11111111-1111-1111-1111-111111111111" },
                SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
            });

            TokenValidationResult matching = await ValidateAsync(issuer);
            Assert.IsTrue(matching.IsValid, matching.Exception?.Message);

            TokenValidationResult mismatched = await ValidateAsync(otherIssuer);
            Assert.IsFalse(mismatched.IsValid);
            Assert.IsInstanceOfType(mismatched.Exception, typeof(SecurityTokenInvalidIssuerException));

            // Validates the token against OpenID metadata publishing the signing key with the given issuer.
            Task<TokenValidationResult> ValidateAsync(string keyIssuer)
            {
                JsonWebKey jsonWebKey = JsonWebKeyConverter.ConvertFromRSASecurityKey(signingKey);
                jsonWebKey.AdditionalData["issuer"] = keyIssuer;
                OpenIdConnectConfiguration metadata = new() { Issuer = issuer, JsonWebKeySet = new JsonWebKeySet() };
                metadata.JsonWebKeySet.Keys.Add(jsonWebKey);
                metadata.SigningKeys.Add(signingKey);

                TokenValidationParameters testParameters = parameters.Clone();
                testParameters.ValidAudience = audience;
                testParameters.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
                return handler.ValidateTokenAsync(token, testParameters);
            }
        }

        private static TokenValidationParameters GetStartupTokenValidationParameters(RuntimeConfigProvider provider)
        {
            ServiceCollection services = new();
            services.AddLogging();
            Startup startup = new(new ConfigurationBuilder().Build(), NullLogger<Startup>.Instance);
            typeof(Startup)
                .GetMethod("ConfigureAuthentication", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(startup, new object[] { services, provider });

            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            return serviceProvider
                .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
                .Get(JwtBearerDefaults.AuthenticationScheme)
                .TokenValidationParameters;
        }

        private static TokenValidationParameters GetHotReloadTokenValidationParameters(RuntimeConfigProvider provider)
        {
            JwtBearerOptions options = new();
            new ConfigureJwtBearerOptions(provider).Configure(JwtBearerDefaults.AuthenticationScheme, options);
            return options.TokenValidationParameters;
        }

        private static RuntimeConfigProvider CreateProvider(RuntimeConfig config)
        {
            FileSystemRuntimeConfigLoader loader = new(new MockFileSystem())
            {
                RuntimeConfig = config
            };
            return new RuntimeConfigProvider(loader);
        }

        private static RuntimeConfig CreateConfig(HostMode mode, AuthenticationOptions? authentication)
        {
            return new RuntimeConfig(
                Schema: "test-schema",
                DataSource: new DataSource(DatabaseType.MSSQL, "Server=test;", null),
                Runtime: new(
                    Rest: new(),
                    GraphQL: new(),
                    Mcp: null,
                    Host: new(Cors: null, Authentication: authentication, Mode: mode)),
                Entities: new(new Dictionary<string, Entity>()));
        }
    }
}
