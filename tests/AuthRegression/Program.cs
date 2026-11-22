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
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Services;

// The services under test write logs and a backend id below these folders; keep them in a scratch dir.
var scratch = Directory.CreateTempSubdirectory("jr-auth-regression-").FullName;
Environment.SetEnvironmentVariable("XDG_DATA_HOME", scratch);
Directory.SetCurrentDirectory(scratch);

var clock = new FakeClock();
var cloud = new FakeCloud();
var services = new ServiceCollection();
services.AddLogging();
services.AddMemoryCache();
services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?> { ["JunctionRelayCloud:ApiUrl"] = "https://cloud.test" })
    .Build());
services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(cloud));
services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
services.AddSingleton<ISecretsService>(Stub<ISecretsService>.Create((m, a) => m.Name switch
{
    "EncryptSecret" or "DecryptSecret" => a![0],
    _ => throw new NotSupportedException(m.Name)
}));
var db = new TestDb(Path.Combine(scratch, "auth.db"));
services.AddSingleton<IDatabaseConnectionFactory>(db);
services.AddSingleton<IAuthModeService>(Stub<IAuthModeService>.Create((m, _) => m.Name == "GetCurrentAuthModeAsync"
    ? Task.FromResult("cloud")
    : throw new NotSupportedException(m.Name)));
services.AddSingleton<IWebHostEnvironment>(Stub<IWebHostEnvironment>.Create((m, _) => throw new NotSupportedException(m.Name)));
services.AddSingleton<IService_Auth>(Stub<IService_Auth>.Create((m, _) => throw new NotSupportedException(m.Name)));
services.AddSingleton<IService_Settings>(Stub<IService_Settings>.Create((m, _) => throw new NotSupportedException(m.Name)));
services.AddSingleton<IService_Jwt>(Stub<IService_Jwt>.Create((m, _) => throw new NotSupportedException(m.Name)));
services.AddSingleton<Service_BackendIdentity>();
services.AddSingleton<Service_LogRotation_Manager>();
services.AddSingleton<Service_LoginAndAuthentication_Logger>();
services.AddSingleton<Service_TokenIpcClient>();
services.AddSingleton<Service_CloudSessionStore>();
services.AddSingleton<Service_AuthCookieManager>();
services.AddSingleton(new Service_CloudLoginStateStore(clock));
services.AddSingleton<Service_CloudOwnerStore>();
services.AddSingleton<ICloudAuthService, Service_CloudAuth>();
var provider = services.BuildServiceProvider();

var sessions = provider.GetRequiredService<Service_CloudSessionStore>();
var cloudAuth = provider.GetRequiredService<ICloudAuthService>();
var owners = provider.GetRequiredService<Service_CloudOwnerStore>();
var handler = new AuthModeAuthorizationHandler(provider);

async Task<bool> Authorized(string token)
{
    var http = new DefaultHttpContext();
    http.Request.Headers.Authorization = $"Bearer {token}";
    var context = new AuthorizationHandlerContext(
        new IAuthorizationRequirement[] { new DenyAnonymousAuthorizationRequirement() }, new ClaimsPrincipal(), http);
    await handler.HandleAsync(context);
    return context.HasSucceeded;
}

async Task<string> StartLogin()
{
    var request = JsonSerializer.Deserialize<JsonElement>("{\"origin\":\"http://localhost:7180\"}");
    var result = await cloudAuth.InitiateLoginAsync(request);
    Check(result is OkObjectResult, "login start failed");
    var state = cloud.LastInitiateState;
    Check(!string.IsNullOrEmpty(state) && state.Length >= 40, "login start did not issue a random state");
    return state!;
}

async Task<string> Callback(string code, string? state)
{
    var http = new DefaultHttpContext();
    var result = await cloudAuth.HandleCallbackAsync(code, state!, http);
    var url = ((RedirectResult)result).Url;
    var setCookie = http.Response.Headers.SetCookie.ToString().Contains(Service_AuthCookieManager.SessionCookieName);
    Check(setCookie == url.Contains("auth=success"), $"session cookie set={setCookie} for callback result {url}");
    return url;
}

(string? user, string? refresh) Session() => (sessions.GetUserId(), sessions.GetRefreshToken());

// ---- (a) cloud tokens are bound to the fixed owner ---------------------------------------
var ownerToken = FakeCloud.Jwt("owner-1");
var otherToken = FakeCloud.Jwt("intruder-2");
var forgedOwnerToken = FakeCloud.Jwt("owner-1", signature: "forged");

Check(!await Authorized(ownerToken), "token accepted while no owner is bound");

// A stored session alone does not make its user the owner.
sessions.StoreSession(otherToken, "refresh-planted", "intruder-2");
Check(!await Authorized(otherToken), "stored session's user accepted without an owner binding");
sessions.ClearSession();

// The first cloud login binds the owner.
Check((await Callback("c-first", await StartLogin())).Contains("auth=success"), "first owner login refused");
Check(owners.GetOwnerId() == "owner-1", "first login did not bind the owner");
Check(Session() == ("owner-1", "refresh-c-first"), "first login did not store the session");

Check(await Authorized(ownerToken), "owner's token refused");
Check(!await Authorized(otherToken), "token for a different user id accepted");
Check(!await Authorized(forgedOwnerToken), "forged token reused the owner's cached validation");
Check(!await Authorized(FakeCloud.Jwt("no-id")), "validation response without a user id accepted");
Check(!await Authorized(FakeCloud.Jwt("error")), "validation error accepted");
Check(!await Authorized(FakeCloud.Jwt("explode")), "unreachable cloud accepted");
Check(!await Authorized(FakeCloud.Jwt("invalid-flag")), "response with valid=false accepted");

// Another Cloud account finishing the anonymous login with a valid state is refused and
// cannot replace the owner's session or become the owner.
var ownerSession = Session();
Check((await Callback("intruder-2:c-take", await StartLogin())).Contains("auth=error"), "other account's login accepted");
Check(Session() == ownerSession, "other account's login replaced the stored session");
var takeover = await cloudAuth.ExchangeCodeAsync(JsonSerializer.Deserialize<JsonElement>(
    $"{{\"code\":\"intruder-2:x-take\",\"state\":\"{await StartLogin()}\"}}"));
Check(takeover is ObjectResult { StatusCode: 403 }, "other account's code exchange accepted");
Check(Session() == ownerSession, "other account's code exchange replaced the stored session");
Check((await Callback("(none):c-take", await StartLogin())).Contains("auth=error"), "login token without a user id accepted");
Check(Session() == ownerSession, "login without a user id replaced the stored session");
Check(owners.GetOwnerId() == "owner-1" && await Authorized(ownerToken) && !await Authorized(otherToken),
    "refused logins changed who the owner is");

// Logging out clears the session but not the owner: the outsider still cannot claim it.
sessions.ClearSession();
Check(owners.GetOwnerId() == "owner-1", "clearing the session dropped the owner binding");
Check((await Callback("intruder-2:c-after-logout", await StartLogin())).Contains("auth=error"), "other account claimed the server after logout");
Check(Session() == (null, null), "other account stored a session after logout");
Check(!await Authorized(otherToken), "other account's token accepted after logout");
Check((await Callback("c-relogin", await StartLogin())).Contains("auth=success"), "owner could not log back in");
Check(Session() == ("owner-1", "refresh-c-relogin"), "owner re-login did not store the session");

// ---- (b) /auth/callback requires a fresh single-use state issued by this server ----------
var before = Session();
var exchangesBefore = cloud.ExchangeCalls;
Check((await Callback("c-missing", null)).Contains("auth=error"), "callback without state accepted");
Check((await Callback("c-wrong", "not-a-state-we-issued")).Contains("auth=error"), "callback with wrong state accepted");
Check(Session() == before, "refused callback changed the stored session");
Check(cloud.ExchangeCalls == exchangesBefore, "refused callback reached the cloud code exchange");

var state = await StartLogin();
Check((await Callback("c-good", state)).Contains("auth=success"), "fresh valid state refused");
Check(Session() == ("owner-1", "refresh-c-good"), "accepted callback did not store the session");
var afterGood = Session();
Check((await Callback("c-replay", state)).Contains("auth=error"), "reused state accepted");
Check(Session() == afterGood, "reused state changed the stored session");

var stale = await StartLogin();
clock.Advance(Service_CloudLoginStateStore.Lifetime + TimeSpan.FromSeconds(1));
Check((await Callback("c-stale", stale)).Contains("auth=error"), "expired state accepted");
Check(Session() == afterGood, "expired state changed the stored session");

// The Cloud API may put its own state in the auth URL; that value is accepted once too.
cloud.CloudOwnState = "cloud-chosen-state";
var issued = await StartLogin();
Check((await Callback("c-cloud", "cloud-chosen-state")).Contains("auth=success"), "cloud-issued state for our login refused");
Check((await Callback("c-cloud2", issued)).Contains("auth=error"), "second value of a consumed login accepted");
Check(Session() == ("owner-1", "refresh-c-cloud"), "cloud-state login stored the wrong session");
cloud.CloudOwnState = null;

// The anonymous POST exchange-code path is held to the same rule.
var exchange = await cloudAuth.ExchangeCodeAsync(JsonSerializer.Deserialize<JsonElement>("{\"code\":\"x-bad\",\"state\":\"forged\"}"));
Check(exchange is BadRequestObjectResult && Session() == ("owner-1", "refresh-c-cloud"), "exchange-code with a bad state accepted");

// ---- leaving cloud mode (an authorized action) releases the owner binding --------------
var authMode = new Service_AuthMode(
    Stub<IService_Auth>.Create((m, _) => m.Name == "SetAuthModeAsync" ? Task.CompletedTask : throw new NotSupportedException(m.Name)),
    provider.GetRequiredService<IConfiguration>(), owners);
await authMode.SetAuthModeAsync("cloud");
Check(owners.GetOwnerId() == "owner-1", "re-selecting cloud mode dropped the owner");
await authMode.SetAuthModeAsync("local");
Check(owners.GetOwnerId() == null, "leaving cloud mode kept the owner binding");
Check(owners.ClaimOrMatch("new-owner") && !owners.ClaimOrMatch("owner-1"), "new owner not bound after re-entering cloud mode");

// The binding is persisted: a fresh store over the same database sees the same owner.
Check(new Service_CloudOwnerStore(db, provider.GetRequiredService<Service_BackendIdentity>()).GetOwnerId() == "new-owner",
    "owner binding not persisted");

// Upgrades: with no binding yet, the user of the session already stored for this backend is adopted.
var upgradeDb = new TestDb(Path.Combine(scratch, "upgrade.db"));
using (var c = upgradeDb.CreateConnection())
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = "INSERT INTO CloudSessions (UserId, BackendId, EncryptedRefreshToken) VALUES ('legacy-owner', $b, 'x')";
    cmd.Parameters.AddWithValue("$b", provider.GetRequiredService<Service_BackendIdentity>().GetBackendId());
    cmd.ExecuteNonQuery();
}
var upgraded = new Service_CloudOwnerStore(upgradeDb, provider.GetRequiredService<Service_BackendIdentity>());
Check(upgraded.GetOwnerId() == "legacy-owner" && !upgraded.ClaimOrMatch("intruder-2"), "existing session's user not adopted as owner");

// Storage failures fail closed.
var broken = new Service_CloudOwnerStore(
    Stub<IDatabaseConnectionFactory>.Create((m, _) => throw new InvalidOperationException("db down")),
    provider.GetRequiredService<Service_BackendIdentity>());
Check(broken.GetOwnerId() == null && !broken.ClaimOrMatch("owner-1"), "unreadable owner binding did not fail closed");

Console.WriteLine("PASS: cloud tokens and logins bound to the fixed owner; callback state is fresh, single-use and server-issued");
return 0;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class TestDb : IDatabaseConnectionFactory
{
    public TestDb(string path)
    {
        ConnectionString = $"Data Source={path}";
        using var c = CreateConnection();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS Settings (Id INTEGER PRIMARY KEY AUTOINCREMENT, Key TEXT NOT NULL, Value TEXT NOT NULL, Description TEXT);
            CREATE TABLE IF NOT EXISTS CloudSessions (Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId TEXT NOT NULL, BackendId TEXT NOT NULL,
                EncryptedRefreshToken TEXT NOT NULL, CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP, UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP,
                UNIQUE(UserId, BackendId));";
        cmd.ExecuteNonQuery();
    }

    public string ConnectionString { get; }

    public Microsoft.Data.Sqlite.SqliteConnection CreateConnection()
    {
        var c = new Microsoft.Data.Sqlite.SqliteConnection(ConnectionString);
        c.Open();
        return c;
    }
}

sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>Stands in for api.junctionrelay.com.</summary>
sealed class FakeCloud : HttpMessageHandler
{
    public string? LastInitiateState { get; private set; }
    public string? CloudOwnState { get; set; }
    public int ExchangeCalls { get; private set; }

    public static string Jwt(string userId, string signature = "sig")
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return $"{B64("{\"alg\":\"HS256\"}")}.{B64($"{{\"userId\":\"{userId}\",\"exp\":{exp}}}")}.{signature}";
    }

    public static string JwtWithoutUser()
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        return $"{B64("{\"alg\":\"HS256\"}")}.{B64($"{{\"email\":\"x@example.com\",\"exp\":{exp}}}")}.sig";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
        using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);

        switch (path)
        {
            case "/auth/initiate-login":
                LastInitiateState = json.RootElement.GetProperty("state").GetString();
                var urlState = CloudOwnState ?? LastInitiateState;
                return Json(HttpStatusCode.OK, new { authUrl = $"https://cloud.test/login?state={Uri.EscapeDataString(urlState!)}" });

            case "/auth/exchange-code":
                ExchangeCalls++;
                var code = json.RootElement.GetProperty("code").GetString()!;
                // "user:code" signs in as that Cloud account; a bare code signs in as the owner.
                var who = code.Contains(':') ? code[..code.IndexOf(':')] : "owner-1";
                return Json(HttpStatusCode.OK, new { token = who == "(none)" ? JwtWithoutUser() : Jwt(who), refreshToken = $"refresh-{code}" });

            case "/auth/validate-token":
                var token = request.Headers.Authorization!.Parameter!;
                if (token.EndsWith(".forged")) return Json(HttpStatusCode.Unauthorized, new { message = "bad signature" });
                var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
                var userId = JsonDocument.Parse(Convert.FromBase64String(payload)).RootElement.GetProperty("userId").GetString();
                return userId switch
                {
                    "no-id" => Json(HttpStatusCode.OK, new { valid = true, user = new { email = "x@example.com" } }),
                    "error" => Json(HttpStatusCode.InternalServerError, new { message = "boom" }),
                    "explode" => throw new HttpRequestException("cloud unreachable"),
                    "invalid-flag" => Json(HttpStatusCode.OK, new { valid = false, user = new { userId = "owner-1" } }),
                    _ => Json(HttpStatusCode.OK, new { valid = true, user = new { userId, email = $"{userId}@example.com" } })
                };

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

/// <summary>Minimal interface stub: every call goes to one delegate.</summary>
public class Stub<T> : DispatchProxy where T : class
{
    private Func<MethodInfo, object?[]?, object?> _impl = (_, _) => null;

    public static T Create(Func<MethodInfo, object?[]?, object?> impl)
    {
        var proxy = DispatchProxy.Create<T, Stub<T>>();
        ((Stub<T>)(object)proxy)._impl = impl;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _impl(targetMethod!, args);
}
