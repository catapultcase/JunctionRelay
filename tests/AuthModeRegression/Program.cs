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

using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

const string Secret = "SECRET-connection-string-password";

static (IAuthorizationService Authz, Service_Auth Auth) Build(IDatabaseConnectionFactory factory)
{
    var auth = new Service_Auth(factory, new NoSecrets());
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddAuthorizationCore();
    services.AddSingleton<IService_Auth>(auth);
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddSingleton<IAuthModeService, Service_AuthMode>();
    services.AddScoped<IAuthorizationHandler, AuthModeAuthorizationHandler>();
    var provider = services.BuildServiceProvider();
    return (provider.GetRequiredService<IAuthorizationService>(), auth);
}

var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
var signedIn = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "admin") }, "Local"));
async Task<bool> Allowed(IAuthorizationService authz, ClaimsPrincipal user) =>
    (await authz.AuthorizeAsync(user, null, policy)).Succeeded;

// 1. The mode cannot be read: the request is refused, never treated as "none".
var (broken, brokenAuth) = Build(new ThrowingFactory(Secret));
var log = new StringWriter();
var stdout = Console.Out;
Console.SetOut(log);
string brokenMode;
bool anonymousOnBroken, signedInOnBroken, enabledOnBroken;
try
{
    brokenMode = await brokenAuth.GetAuthModeAsync();
    anonymousOnBroken = await Allowed(broken, anonymous);
    signedInOnBroken = await Allowed(broken, signedIn);
    enabledOnBroken = await brokenAuth.IsAuthenticationEnabledAsync();
}
finally
{
    Console.SetOut(stdout);
}
var lines = log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
Check(brokenMode != "none", "unreadable mode fell back to none");
Check(!anonymousOnBroken, "unreadable mode allowed an anonymous request");
Check(!signedInOnBroken, "unreadable mode allowed a request instead of refusing it");
Check(enabledOnBroken, "unreadable mode reported authentication as disabled");
Check(!log.ToString().Contains(Secret), "read failure logged the exception message");
Check(lines.Length == 4 && lines.All(l => l.Contains("authentication_mode")), "each failed read was not logged exactly once");

// 2. A readable mode behaves exactly as before.
var dbPath = Path.Combine(Path.GetTempPath(), $"authmode-{Guid.NewGuid():N}.db");
var connectionString = $"Data Source={dbPath}";
try
{
    using (var db = new SqliteConnection(connectionString))
    {
        db.Open();
        db.Execute("CREATE TABLE Settings (Id INTEGER PRIMARY KEY, Key TEXT NOT NULL UNIQUE, Value TEXT, Description TEXT);");
        db.Execute("INSERT INTO Settings (Key, Value) VALUES ('authentication_mode', 'none');");
    }
    var (working, workingAuth) = Build(new DatabaseConnectionFactory(connectionString));
    Check(await workingAuth.GetAuthModeAsync() == "none", "open mode not read");
    Check(await Allowed(working, anonymous), "readable open mode refused an anonymous request");

    await workingAuth.SetAuthModeAsync("local");
    Check(await workingAuth.GetAuthModeAsync() == "local", "local mode not read");
    Check(!await Allowed(working, anonymous), "readable local mode allowed an anonymous request");
    Check(await Allowed(working, signedIn), "readable local mode refused an authenticated request");
}
finally
{
    SqliteConnection.ClearAllPools();
    File.Delete(dbPath);
}

Console.WriteLine("PASS: unreadable auth mode refuses requests and logs once without secrets; open allows, local requires auth");

sealed class ThrowingFactory : IDatabaseConnectionFactory
{
    private readonly string _secret;
    public ThrowingFactory(string secret) => _secret = secret;
    public string ConnectionString => _secret;
    public SqliteConnection CreateConnection() =>
        throw new InvalidOperationException($"database unavailable: {_secret}");
}

sealed class NoSecrets : ISecretsService
{
    public string EncryptSecret(string plainText) => plainText;
    public string DecryptSecret(string encryptedText) => encryptedText;
    public Task<string> EncryptSecretAsync(string plainText) => Task.FromResult(plainText);
    public Task<string> DecryptSecretAsync(string encryptedText) => Task.FromResult(encryptedText);
    public string EncryptWithPassword(string plainText, string password) => plainText;
    public string DecryptWithPassword(string encryptedText, string password) => encryptedText;
    public bool IsEncrypted(string value) => false;
}
