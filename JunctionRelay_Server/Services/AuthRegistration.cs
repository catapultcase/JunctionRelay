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

using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;

namespace JunctionRelayServer.Services
{
    /// <summary>
    /// Single source of truth for the server's JWT bearer schemes and the authorization
    /// policies that name them. Extracted from Program.cs so the wiring can be built and
    /// asserted without booting the whole host (see tests/JwtSchemeRegression).
    ///
    /// Audit finding L2: the default (and "RequireAuth") policies used to include a dormant
    /// "Clerk" JWT bearer scheme that pointed at the public Clerk authority with audience
    /// validation switched off (ValidateAudience = false). Any Clerk session token minted for
    /// a different application under that authority would therefore have authenticated here.
    /// Nothing authenticates through that scheme. Cloud-mode tokens are HS256 tokens issued by
    /// api.junctionrelay.com and are validated by AuthModeAuthorizationHandler proxying to the
    /// Cloud API — the "Clerk" scheme's RS256 JWKS cannot validate them (see the comments in
    /// AuthModeAuthorizationHandler) — and local mode uses the "Local" scheme. The dormant
    /// scheme is therefore removed from registration and from every policy.
    /// </summary>
    public static class AuthRegistration
    {
        /// <summary>The HMAC JWT scheme used for local (on-device) authentication.</summary>
        public const string LocalScheme = "Local";

        /// <summary>
        /// The dormant Clerk scheme, kept only as a name so tests and callers can assert it is
        /// no longer registered or referenced. It must never be added to a policy again.
        /// </summary>
        public const string ClerkScheme = "Clerk";

        /// <summary>Name of the explicit named policy registered by ConfigureAuthorization.</summary>
        public const string RequireAuthPolicy = "RequireAuth";

        /// <summary>
        /// Default authenticate/challenge scheme wiring. Identical to the previous inline
        /// configuration in Program.cs so local and cloud auth modes behave exactly as before.
        /// </summary>
        public static void ConfigureAuthenticationSchemes(AuthenticationOptions options)
        {
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
        }

        /// <summary>
        /// Registers the JWT bearer schemes. Only the "Local" scheme is registered: the dormant
        /// "Clerk" scheme was removed (audit L2) and must not be re-added.
        /// </summary>
        public static AuthenticationBuilder AddBearerSchemes(
            AuthenticationBuilder builder, string jwtSecretKey, string jwtIssuer)
        {
            builder.AddJwtBearer(LocalScheme, options => ConfigureLocalBearer(options, jwtSecretKey, jwtIssuer));
            return builder;
        }

        /// <summary>
        /// Local JWT bearer validation (symmetric key, issuer doubles as audience). Unchanged
        /// from the previous inline configuration.
        /// </summary>
        public static void ConfigureLocalBearer(
            JwtBearerOptions options, string jwtSecretKey, string jwtIssuer)
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecretKey)),
                ValidateIssuer = true,
                ValidIssuer = jwtIssuer,
                ValidateAudience = true,
                ValidAudience = jwtIssuer, // The local JWT service uses issuer as audience
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
                NameClaimType = System.Security.Claims.ClaimTypes.Name
            };

            options.Events = new JwtBearerEvents
            {
                OnAuthenticationFailed = context => Task.CompletedTask,
                OnTokenValidated = context => Task.CompletedTask
            };
        }

        /// <summary>
        /// Registers the authorization policies. Both the named "RequireAuth" policy and the
        /// DefaultPolicy accept the "Local" scheme only; the dormant "Clerk" scheme was removed
        /// from them (audit L2). Cloud mode and open ("none") mode are decided by
        /// AuthModeAuthorizationHandler, not by a bearer scheme, so they are unaffected.
        /// </summary>
        public static void ConfigureAuthorization(AuthorizationOptions options)
        {
            options.AddPolicy(RequireAuthPolicy, policy =>
                policy.AddAuthenticationSchemes(LocalScheme)
                      .RequireAuthenticatedUser());

            // Default policy (used by the global AuthorizeFilter) accepts the Local scheme only.
            options.DefaultPolicy = new AuthorizationPolicyBuilder(LocalScheme)
                .RequireAuthenticatedUser()
                .Build();
        }
    }
}
