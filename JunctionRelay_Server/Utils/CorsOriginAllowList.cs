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

using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace JunctionRelayServer.Utils
{
    /// <summary>
    /// Audit finding M3: the credentialed "AllowFrontend" CORS policy used to accept any
    /// host on port 7180 (any scheme), which let any page an attacker can get onto a
    /// device network read authenticated responses. This helper owns the replacement: an
    /// explicit allow-list, assembled from configuration, matched by exact canonical
    /// origin - scheme, host and port must all match. There is no wildcard, no port-only
    /// and no substring/prefix match anywhere in the comparison.
    ///
    /// Which clients still need cross-origin, credentialed access:
    ///   * The bundled WebUI on the server's own origin (http://localhost:7180 and the
    ///     loopback IP/IPv6 spellings). Same-origin requests carry no Origin header and
    ///     bypass CORS, but a UI loaded from one loopback spelling that talks to another
    ///     is cross-origin, so every loopback spelling of the server port stays listed.
    ///   * The Create-React-App dev server documented in junctionrelaywebui/README.md
    ///     (http://localhost:3000), which is a different origin and sends credentials.
    ///   * LAN/remote deployments reach the UI as http://&lt;host&gt;:7180 - those requests are
    ///     same-origin, so they need nothing here. An operator who really does run a
    ///     second origin (a separate SPA host, a reverse-proxy name, a TLS front end)
    ///     lists it in configuration; nothing is inferred from the port number.
    /// </summary>
    public static class CorsOriginAllowList
    {
        /// <summary>Name of the credentialed policy registered in Program.cs.</summary>
        public const string PolicyName = "AllowFrontend";

        /// <summary>Configuration key holding the extra origins (array or delimited string).</summary>
        public const string AllowedOriginsKey = "Cors:AllowedOrigins";

        /// <summary>Set to false to drop the built-in defaults and trust only what is configured.</summary>
        public const string IncludeDefaultsKey = "Cors:IncludeDefaultOrigins";

        /// <summary>
        /// Origins trusted without any configuration: the server's own loopback origins on
        /// its own port, plus the documented localhost development origins.
        /// </summary>
        public static readonly IReadOnlyList<string> DefaultOrigins = new[]
        {
            "http://localhost:7180",
            "https://localhost:7180",
            "http://127.0.0.1:7180",
            "https://127.0.0.1:7180",
            "http://[::1]:7180",
            "https://[::1]:7180",
            "http://localhost:3000",
            "https://localhost:3000",
            "http://127.0.0.1:3000",
            "https://127.0.0.1:3000"
        };

        private static readonly char[] Separators = { ';', ',', ' ', '\t', '\r', '\n' };

        /// <summary>
        /// The exact allow-list the policy will use: the defaults (unless turned off with
        /// <see cref="IncludeDefaultsKey"/>) followed by every origin found under
        /// <see cref="AllowedOriginsKey"/>, canonicalized and de-duplicated. Entries that are
        /// not a single absolute http(s) origin - wildcards, paths, junk - are dropped.
        /// </summary>
        public static IReadOnlyList<string> BuildAllowedOrigins(IConfiguration? configuration)
        {
            var origins = new List<string>();

            if (IncludeDefaults(configuration))
            {
                Add(DefaultOrigins, origins);
            }

            Add(ReadConfiguredOrigins(configuration), origins);
            return origins;
        }

        /// <summary>
        /// Exact-match test used by the policy. Returns true only when <paramref name="origin"/>
        /// canonically equals one of <paramref name="allowedOrigins"/>.
        /// </summary>
        public static bool IsOriginAllowed(string? origin, IEnumerable<string>? allowedOrigins)
        {
            var candidate = CanonicalOrigin(origin);
            if (candidate == null || allowedOrigins == null) return false;

            foreach (var entry in allowedOrigins)
            {
                var allowed = CanonicalOrigin(entry);
                if (allowed != null && string.Equals(candidate, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Convenience overload: exact-match against the list built from configuration.</summary>
        public static bool IsOriginAllowed(string? origin, IConfiguration? configuration)
            => IsOriginAllowed(origin, BuildAllowedOrigins(configuration));

        /// <summary>
        /// Registers the credentialed <see cref="PolicyName"/> policy on top of the allow-list.
        /// Anything the list refuses gets no Access-Control-Allow-Origin header at all, because
        /// the callback only ever returns true for an exact hit.
        /// </summary>
        public static CorsOptions AddAllowFrontendPolicy(this CorsOptions options, IEnumerable<string> allowedOrigins)
        {
            var list = BuildList(allowedOrigins);

            options.AddPolicy(PolicyName, policy => policy
                .SetIsOriginAllowed(origin => IsOriginAllowed(origin, list))
                .WithHeaders("Content-Type", "Authorization", "X-Requested-With")
                .AllowAnyMethod()
                .AllowCredentials());

            return options;
        }

        /// <summary>Register the policy straight from configuration.</summary>
        public static CorsOptions AddAllowFrontendPolicy(this CorsOptions options, IConfiguration? configuration)
            => options.AddAllowFrontendPolicy(BuildAllowedOrigins(configuration));

        /// <summary>
        /// Canonical "scheme://host:port" form of an origin, or null when the value is not a
        /// plain absolute http(s) origin. Host is lowercased/IDN-encoded, an omitted port is
        /// written as the scheme default, and anything carrying a path, query, fragment,
        /// userinfo or wildcard character is rejected rather than guessed at.
        /// </summary>
        public static string? CanonicalOrigin(string? origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return null;

            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return null;
            if (!uri.IsAbsoluteUri) return null;

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (uri.UserInfo.Length > 0) return null;

            // Uri reports "" or "?"/"#"/"/" for an absent query or fragment by version, so
            // strip the delimiter before asking whether anything is left.
            if (uri.Query.TrimStart('?').Length > 0) return null;
            if (uri.Fragment.TrimStart('#').Length > 0) return null;
            if (uri.GetComponents(UriComponents.Path, UriFormat.Unescaped).Length > 0) return null;

            var host = HostOf(uri);
            if (host.Length == 0) return null;
            if (host.IndexOf('*') >= 0 || host.IndexOf('?') >= 0) return null;

            var port = uri.IsDefaultPort
                ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80)
                : uri.Port;

            return uri.Scheme + Uri.SchemeDelimiter + host + ":" + port;
        }

        /// <summary>
        /// Lowercased, IDN-encoded host exactly as an Origin header spells it, brackets included
        /// for IPv6 literals. Browsers send punycode for internationalised hosts, so the
        /// allow-list is compared in that form; nothing else about the host is rewritten.
        /// </summary>
        private static string HostOf(Uri uri)
        {
            string host;
            try
            {
                host = uri.IdnHost;
            }
            catch (InvalidOperationException)
            {
                // An unmappable internationalised host is simply not a trustworthy origin.
                return string.Empty;
            }

            host = host.Trim().ToLowerInvariant();
            if (host.Length == 0) return string.Empty;
            if (host[0] != '[' && host.IndexOf(':') >= 0) host = "[" + host + "]";
            return host;
        }

        private static bool IncludeDefaults(IConfiguration? configuration)
        {
            var raw = configuration?[IncludeDefaultsKey]?.Trim();
            if (string.IsNullOrEmpty(raw)) return true;

            switch (raw.ToLowerInvariant())
            {
                // Only an explicit "no" removes the built-in origins; anything else keeps the
                // configuration that is known to work, so a typo cannot strand the WebUI.
                case "false":
                case "0":
                case "no":
                case "off":
                    return false;
                default:
                    return true;
            }
        }

        private static IEnumerable<string> ReadConfiguredOrigins(IConfiguration? configuration)
        {
            if (configuration == null) yield break;

            // Works for a JSON array ("AllowedOrigins": ["a", "b"]) and for one delimited
            // value ("a;b" / env var Cors__AllowedOrigins), and reads nothing else.
            foreach (var pair in configuration.GetSection(AllowedOriginsKey).AsEnumerable())
            {
                if (string.IsNullOrWhiteSpace(pair.Value)) continue;
                foreach (var piece in pair.Value.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
                {
                    yield return piece;
                }
            }
        }

        private static void Add(IEnumerable<string> origins, List<string> into)
        {
            foreach (var origin in origins)
            {
                var canonical = CanonicalOrigin(origin);
                if (canonical == null) continue;
                if (!into.Any(existing => string.Equals(existing, canonical, StringComparison.OrdinalIgnoreCase)))
                {
                    into.Add(canonical);
                }
            }
        }

        private static IReadOnlyList<string> BuildList(IEnumerable<string> origins)
        {
            var list = new List<string>();
            Add(origins, list);
            return list;
        }
    }
}
