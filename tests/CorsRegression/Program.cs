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

using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using JunctionRelayServer.Utils;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

// In-memory configuration: array style ("Cors:AllowedOrigins:0") or one delimited value.
static IConfiguration Config(params (string Key, string? Value)[] entries)
{
    var pairs = new Dictionary<string, string?>();
    foreach (var entry in entries) pairs[entry.Key] = entry.Value;
    return new ConfigurationBuilder().AddInMemoryCollection(pairs).Build();
}

static IConfiguration ArrayConfig(params string[] origins)
    => Config(origins
        .Select((origin, index) => ($"{CorsOriginAllowList.AllowedOriginsKey}:{index}", (string?)origin))
        .ToArray());

static string? Header(HttpResponseMessage response, string name)
    => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

static int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

// JunctionRelay_Server/appsettings.json, reached through the initializer path the harness passes.
static string? AppsettingsPath(string[] arguments)
{
    if (arguments.Length > 0 && File.Exists(arguments[0]))
    {
        var services = Path.GetDirectoryName(Path.GetFullPath(arguments[0]));
        var candidate = services == null ? null : Path.GetFullPath(Path.Combine(services, "..", "appsettings.json"));
        if (candidate != null && File.Exists(candidate)) return candidate;
    }

    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
    {
        var candidate = Path.Combine(directory.FullName, "JunctionRelay_Server", "appsettings.json");
        if (File.Exists(candidate)) return candidate;
    }

    return null;
}

// Audit M3: the policy used to return true for any host on port 7180, under any scheme, so a
// page anywhere an attacker can plant a link could read authenticated responses. All of those
// origins have to be refused now.
var defaults = CorsOriginAllowList.BuildAllowedOrigins(null);

foreach (var origin in new[]
{
    "http://localhost:7180", "https://localhost:7180",
    "http://127.0.0.1:7180", "https://127.0.0.1:7180",
    "http://[::1]:7180", "https://[::1]:7180",
    "http://localhost:3000", "https://localhost:3000",
    "http://127.0.0.1:3000", "https://127.0.0.1:3000"
})
{
    Check(CorsOriginAllowList.IsOriginAllowed(origin, defaults), $"the server's own/dev origin {origin} is refused");
}

foreach (var origin in new[]
{
    "http://evil.example:7180",           // any host on :7180 used to be trusted
    "http://192.0.2.1:7180",              // a LAN address that was never configured
    "https://evil.example:7180",          // the old check ignored the scheme too
    "https://192.0.2.1:7180",
    "http://localhost.evil.example:7180", // look-alike hosts
    "http://evil.localhost:7180",
    "http://localhost.evil.example:3000",
    "http://evil-localhost:3000",
    "http://notlocalhost:3000",
    "http://localhost:7181",              // a neighbouring port is not the server
    "http://localhost:3001",
    "http://localhost:30000",             // port-prefix look-alikes
    "http://localhost:718",
    "http://127.0.0.2:7180",
    "http://[::ffff:7f00:1]:7180",        // IPv6-mapped loopback is a different origin
    "http://localhost",                   // the default port is not 7180
    "ws://localhost:7180",                // not an http(s) origin
    "ftp://localhost:7180",
    "file://localhost:7180",
    "localhost:7180",                     // without a scheme it is not an origin
    "*",
    "http://*:7180",
    "http://*.example.com:7180",          // no wildcard, ever
    "http://evil.example@localhost:7180",
    "http://localhost:7180@evil.example",
    "http://evil.example/?u=http://localhost:7180",
    "http://evil.example/#http://localhost:7180",
    "null",
    "",
    "   "
})
{
    Check(!CorsOriginAllowList.IsOriginAllowed(origin, defaults), $"unlisted origin '{origin.Trim()}' is accepted");
}

Check(!CorsOriginAllowList.IsOriginAllowed(null, defaults), "a missing origin is accepted");

// Everything handed to the policy is a canonical exact origin, so there is nothing left for the
// middleware to interpret as a wildcard or a prefix.
foreach (var entry in defaults)
{
    Check(CorsOriginAllowList.CanonicalOrigin(entry) == entry, $"'{entry}' is not canonical");
    Check(!entry.Contains('*') && !entry.Contains('?'), $"'{entry}' is a wildcard");
}

// Configured origins are accepted: array form, delimited string form, and the LAN host once
// someone actually lists it.
var configured = ArrayConfig("http://jr.lab.example:7180", "https://dash.example.com");
Check(CorsOriginAllowList.IsOriginAllowed("http://jr.lab.example:7180", configured), "configured origin refused (array)");
Check(CorsOriginAllowList.IsOriginAllowed("https://dash.example.com", configured), "configured origin refused (array)");
Check(CorsOriginAllowList.IsOriginAllowed("https://dash.example.com:443", configured), "explicit default port did not match");
Check(CorsOriginAllowList.IsOriginAllowed("HTTP://JR.LAB.EXAMPLE:7180", configured), "scheme/host case broke an exact match");
Check(CorsOriginAllowList.IsOriginAllowed("http://192.0.2.1:7180", ArrayConfig("http://192.0.2.1:7180")), "configured LAN origin refused");
Check(CorsOriginAllowList.IsOriginAllowed("http://jr.lab.example:7180", Config((CorsOriginAllowList.AllowedOriginsKey, "http://jr.lab.example:7180;http://dash.example.com"))), "delimited configuration ignored");

foreach (var origin in new[]
{
    "http://jr.lab.example:7181",         // wrong port
    "https://jr.lab.example:7180",        // wrong scheme
    "http://dash.example.com",            // wrong scheme and port
    "https://dash.example.com:8443",
    "https://sub.dash.example.com",       // sub-domains are not implied
    "https://dash.example.com.evil.org",
    "http://evil.example:7180",
    "http://192.0.2.1:7180"
})
{
    Check(!CorsOriginAllowList.IsOriginAllowed(origin, configured), $"near miss '{origin}' is accepted");
}

// A wildcard in configuration matches nothing rather than everything.
var wildcard = ArrayConfig("http://*.example.com", "*");
Check(!CorsOriginAllowList.IsOriginAllowed("http://dash.example.com", wildcard), "a configured wildcard matched");
Check(!CorsOriginAllowList.IsOriginAllowed("http://evil.example", wildcard), "a bare wildcard matched");

// The built-in origins can be switched off explicitly, leaving only what is configured.
foreach (var off in new[] { "false", "False", "0", "no", "off" })
{
    var lockedDown = Config(
        (CorsOriginAllowList.IncludeDefaultsKey, off),
        ($"{CorsOriginAllowList.AllowedOriginsKey}:0", "https://dash.example.com"));
    Check(CorsOriginAllowList.IsOriginAllowed("https://dash.example.com", lockedDown), $"configured origin refused with defaults off ({off})");
    Check(!CorsOriginAllowList.IsOriginAllowed("http://localhost:7180", lockedDown), $"default origin trusted with {off}");
    Check(!CorsOriginAllowList.IsOriginAllowed("http://localhost:3000", lockedDown), $"dev origin trusted with {off}");
}

foreach (var unclear in new[] { "true", "1", "yes", "", "maybe" })
{
    var withDefaults = Config(
        (CorsOriginAllowList.IncludeDefaultsKey, unclear),
        ($"{CorsOriginAllowList.AllowedOriginsKey}:0", "https://dash.example.com"));
    Check(CorsOriginAllowList.IsOriginAllowed("http://localhost:7180", withDefaults), $"defaults vanished with '{unclear}'");
    Check(CorsOriginAllowList.IsOriginAllowed("https://dash.example.com", withDefaults), $"configured origin refused with '{unclear}'");
}

// The appsettings.json the product ships must keep the WebUI and the documented dev origin working.
var appSettings = AppsettingsPath(args);
if (appSettings != null)
{
    var shipped = new ConfigurationBuilder().AddJsonFile(appSettings, optional: false).Build();
    var shippedOrigins = CorsOriginAllowList.BuildAllowedOrigins(shipped);
    Check(CorsOriginAllowList.IsOriginAllowed("http://localhost:7180", shippedOrigins), "shipped configuration breaks the WebUI origin");
    Check(CorsOriginAllowList.IsOriginAllowed("http://localhost:3000", shippedOrigins), "shipped configuration breaks the documented dev origin");
    Check(!CorsOriginAllowList.IsOriginAllowed("http://evil.example:7180", shippedOrigins), "shipped configuration trusts an unlisted host");
    Check(!CorsOriginAllowList.IsOriginAllowed("http://192.0.2.1:7180", shippedOrigins), "shipped configuration trusts a LAN host");
}

// Finally the middleware itself: an unlisted origin gets no Access-Control-Allow-Origin header
// at all, while a listed one still gets its own origin back verbatim with credentials.
var policyConfig = Config(
    ($"{CorsOriginAllowList.AllowedOriginsKey}:0", "http://jr.lab.example:7180"),
    ($"{CorsOriginAllowList.AllowedOriginsKey}:1", "http://192.0.2.1:7180"));

var port = FreePort();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = Array.Empty<string>(),
    ContentRootPath = AppContext.BaseDirectory
});
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddCors(options => options.AddAllowFrontendPolicy(policyConfig));

var app = builder.Build();
app.UseCors(CorsOriginAllowList.PolicyName);
app.MapGet("/probe", () => "ok");
await app.StartAsync();

try
{
    using var client = new HttpClient();

    static async Task<(string? AllowOrigin, string? AllowCredentials)> Simple(HttpClient client, int port, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/probe");
        request.Headers.TryAddWithoutValidation("Origin", origin);
        using var response = await client.SendAsync(request);
        return (Header(response, "Access-Control-Allow-Origin"), Header(response, "Access-Control-Allow-Credentials"));
    }

    static async Task<string?> Preflight(HttpClient client, int port, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, $"http://127.0.0.1:{port}/probe");
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        using var response = await client.SendAsync(request);
        return Header(response, "Access-Control-Allow-Origin");
    }

    foreach (var origin in new[] { "http://jr.lab.example:7180", "http://192.0.2.1:7180", "http://localhost:7180", "http://localhost:3000" })
    {
        var (allowOrigin, allowCredentials) = await Simple(client, port, origin);
        Check(allowOrigin == origin, $"{origin} got no credentialed allow header ({allowOrigin ?? "<none>"})");
        Check(allowCredentials == "true", $"{origin} lost AllowCredentials ({allowCredentials ?? "<none>"})");
        Check(await Preflight(client, port, origin) == origin, $"{origin} preflight was not answered");
    }

    foreach (var origin in new[]
    {
        "http://evil.example:7180",
        "http://evil.localhost:7180",
        "http://198.51.100.7:7180",
        "https://jr.lab.example:7180",
        "http://jr.lab.example:7181",
        "http://jr.lab.example:7180.evil.org",
        "http://localhost:7181",
        "null"
    })
    {
        Check((await Simple(client, port, origin)).AllowOrigin == null, $"{origin} got an allow header");
        Check(await Preflight(client, port, origin) == null, $"{origin} got a preflight allow header");
    }
}
finally
{
    await app.StopAsync();
}

Console.WriteLine("PASS: credentialed CORS restricted to an exact allow-list, unlisted origins get no header");
