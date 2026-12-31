// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.DataApiBuilder.Config.ObjectModel;
using Azure.DataApiBuilder.Core.Configurations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Validators;

namespace Azure.DataApiBuilder.Service;

/// <summary>
/// Named options configuration for JwtBearerOptions.
/// </summary>
public class ConfigureJwtBearerOptions : IConfigureNamedOptions<JwtBearerOptions>
{
    private readonly RuntimeConfigProvider _runtimeConfigProvider;

    /// <summary>
    /// By registering this instance of IConfigureNamedOptions<JwtBearerOptions>, the internal
    /// .NET OptionsFactory will call Configure(string? name, JwtBearerOptions options)
    /// when JwtBearerOptions is requested and fetch the latest configuration
    /// from the RuntimeConfigProvider.
    /// </summary>
    /// <param name="runtimeConfigProvider">Source of latest configuration.</param>
    public ConfigureJwtBearerOptions(RuntimeConfigProvider runtimeConfigProvider)
    {
        _runtimeConfigProvider = runtimeConfigProvider;
    }

    // JwtBearerOptions configuration. Returned to OptionsFactory.
    public void Configure(string? name, JwtBearerOptions options)
    {
        // Don't refresh authentication config when hot reload is disabled.
        if (!_runtimeConfigProvider.IsConfigHotReloadable())
        {
            return;
        }

        AuthenticationOptions? newAuthOptions = _runtimeConfigProvider.GetConfig().Runtime?.Host?.Authentication;

        // Don't configure JwtBearerOptions when JWT properties(issuer/audience) are excluded.
        if (newAuthOptions is null || newAuthOptions.Jwt is null)
        {
            return;
        }

        // Only configure the options if this is the correct instance
        ApplyJwtOptions(options, newAuthOptions);
    }

    /// <summary>
    /// Applies the runtime config's JWT settings to JwtBearerOptions. Shared by the startup and
    /// hot-reload configuration paths so that tokens are validated the same way in every host mode.
    /// </summary>
    /// <param name="options">Options to configure.</param>
    /// <param name="authOptions">Authentication settings whose Jwt section is populated.</param>
    public static void ApplyJwtOptions(JwtBearerOptions options, AuthenticationOptions authOptions)
    {
        options.MapInboundClaims = false;
        options.Audience = authOptions.Jwt!.Audience;
        options.Authority = authOptions.Jwt.Issuer;
        options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters()
        {
            ValidAudience = authOptions.Jwt.Audience,
            ValidIssuer = authOptions.Jwt.Issuer,
            // Instructs the asp.net core middleware to use the data in the "roles" claim for User.IsInRole()
            // See https://learn.microsoft.com/en-us/dotnet/api/system.security.claims.claimsprincipal.isinrole#remarks
            // This should eventually be configurable to address #2395
            RoleClaimType = AuthenticationOptions.ROLE_CLAIM_TYPE
        };

        if (authOptions.Provider.Equals("AzureAD", StringComparison.OrdinalIgnoreCase) ||
            authOptions.Provider.Equals("EntraID", StringComparison.OrdinalIgnoreCase))
        {
            // Enables the validation of the issuer of the signing keys
            // used by the Microsoft identity platform (AAD) against the issuer of the token.
            options.TokenValidationParameters.EnableAadSigningKeyIssuerValidation();
        }
    }

    // This won't be called, but is required for the interface
    public void Configure(JwtBearerOptions options) => Configure(Options.DefaultName, options);
}
