/*
 * This file is part of JunctionRelay.
 *
 * Copyright (C) 2024–present Jonathan Mills, CatapultCase
 *
 * JunctionRelay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * JunctionRelay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with JunctionRelay. If not, see <https://www.gnu.org/licenses/>.
 */

// Regression for audit finding L2: a dormant "Clerk" JWT bearer scheme sat in the default
// authorization policy with audience validation switched off, so a Clerk session token minted
// for any other application under its public authority would have authenticated here.
//
// The check builds the server's real authentication + authorization options through the
// extracted registration method (AuthRegistration) - exactly how Program.cs wires them - and
// asserts one of two safe outcomes:
//   * the scheme was REMOVED: it is gone from registration and no policy references it, or
//   * the scheme was LOCKED DOWN: it validates issuer, audience (a non-empty configured value),
//     lifetime and signing key.
// In both cases it also confirms the "Local" scheme is unchanged, so local and cloud auth modes
// behave exactly as before. The argument the test command passes is ignored.
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using JunctionRelayServer.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

const string Secret = "jwt-scheme-regression-signing-key-long-enough-for-hmac-sha256";
const string Issuer = "JunctionRelay";

// Build the server's options the same way Program.cs does, through the extracted registration.
var services = new ServiceCollection();
services.AddLogging();
var authBuilder = services.AddAuthentication(AuthRegistration.ConfigureAuthenticationSchemes);
AuthRegistration.AddBearerSchemes(authBuilder, Secret, Issuer);
services.AddAuthorization(AuthRegistration.ConfigureAuthorization);
using var provider = services.BuildServiceProvider();

// Resolve exactly what the framework sees at request time.
var schemeProvider = provider.GetRequiredService<IAuthenticationSchemeProvider>();
var schemeNames = (await schemeProvider.GetAllSchemesAsync()).Select(s => s.Name).ToList();

var authzOptions = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
var defaultPolicy = authzOptions.DefaultPolicy;
var requireAuth = authzOptions.GetPolicy(AuthRegistration.RequireAuthPolicy);
var bearer = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

// Whatever the outcome for Clerk, the Local scheme must be untouched: it is what actually
// authenticates in local mode, and the default policy must still require it.
Check(schemeNames.Contains(AuthRegistration.LocalScheme), "the Local scheme is no longer registered");
var local = bearer.Get(AuthRegistration.LocalScheme);
Check(local.TokenValidationParameters.ValidateIssuerSigningKey
      && local.TokenValidationParameters.ValidateIssuer
      && local.TokenValidationParameters.ValidateAudience
      && !string.IsNullOrWhiteSpace(local.TokenValidationParameters.ValidAudience)
      && local.TokenValidationParameters.ValidateLifetime,
    "the Local scheme's token validation was weakened");
Check(defaultPolicy.AuthenticationSchemes.Contains(AuthRegistration.LocalScheme)
      && defaultPolicy.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().Any(),
    "the default policy no longer requires an authenticated Local user");
Check(schemeNames.Contains(AuthRegistration.LocalScheme) && schemeNames.Count == 1,
    "an unexpected authentication scheme was registered");

bool clerkRegistered = schemeNames.Contains(AuthRegistration.ClerkScheme);
bool clerkInDefault = defaultPolicy.AuthenticationSchemes.Contains(AuthRegistration.ClerkScheme);
bool clerkInRequireAuth = requireAuth is not null
    && requireAuth.AuthenticationSchemes.Contains(AuthRegistration.ClerkScheme);

if (!clerkRegistered)
{
    // Remediation taken in this repo: REMOVED. Nothing authenticates through the scheme (cloud
    // tokens are HS256 tokens validated against the Cloud API by AuthModeAuthorizationHandler,
    // which the RS256 Clerk scheme cannot verify), so it is gone from registration and every
    // policy. A Clerk token minted for another app can therefore never authenticate here.
    Check(!clerkInDefault, "the Clerk scheme was removed but the default policy still references it");
    Check(!clerkInRequireAuth, "the Clerk scheme was removed but the RequireAuth policy still references it");
    Console.WriteLine("PASS: the dormant Clerk scheme is removed from registration and from the default and RequireAuth policies; the Local scheme is unchanged");
}
else
{
    // Alternative remediation, kept as a guard: if the scheme is ever re-added it must be fully
    // locked down - audience validated against a non-empty configured value - so a token minted
    // for a different application is rejected.
    var clerk = bearer.Get(AuthRegistration.ClerkScheme);
    Check(clerk.TokenValidationParameters.ValidateAudience,
        "the Clerk scheme is registered but does not validate audience");
    Check(!string.IsNullOrWhiteSpace(clerk.TokenValidationParameters.ValidAudience),
        "the Clerk scheme validates audience but allows an empty audience");
    Check(clerk.TokenValidationParameters.ValidateIssuer
          && clerk.TokenValidationParameters.ValidateIssuerSigningKey
          && clerk.TokenValidationParameters.ValidateLifetime,
        "the Clerk scheme does not validate issuer, signing key and lifetime");
    Console.WriteLine("PASS: the Clerk scheme is registered but validates issuer, a non-empty audience, lifetime and signing key");
}
