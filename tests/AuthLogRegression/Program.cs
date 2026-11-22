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
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Services;

// Audit L4: the OAuth code, state, access token and refresh token must never reach the
// console or the authentication log. The argument the test command passes is ignored.

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var scratch = Directory.CreateTempSubdirectory("jr-auth-log-regression-").FullName;
Environment.SetEnvironmentVariable("XDG_DATA_HOME", scratch);
Directory.SetCurrentDirectory(scratch);

const string KnownCode = "KNOWN-CODE-0123456789";

var cloud = new FakeCloud();
var capturedLogger = new CapturingLogger();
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
var db = new TestDb(Path.Combine(scratch, "auth-log.db"));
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
services.AddSingleton<Service_TokenIpcClient>();
services.AddSingleton<ILogger<Service_LoginAndAuthentication_Logger>>(capturedLogger);
services.AddSingleton<Service_LoginAndAuthentication_Logger>();
services.AddSingleton<Service_CloudSessionStore>();
services.AddSingleton<Service_AuthCookieManager>();
services.AddSingleton(new Service_CloudLoginStateStore());
services.AddSingleton<Service_CloudOwnerStore>();
services.AddSingleton<ICloudAuthService, Service_CloudAuth>();
var provider = services.BuildServiceProvider();

var cloudAuth = provider.GetRequiredService<ICloudAuthService>();
var states = provider.GetRequiredService<Service_CloudLoginStateStore>();
var authLogger = provider.GetRequiredService<Service_LoginAndAuthentication_Logger>();

var console = new StringWriter();
var original = Console.Out;
Console.SetOut(console);
string exchangeState, callbackState;
IActionResult exchangeResult, callbackResult;
try
{
    exchangeState = states.Issue();
    exchangeResult = await cloudAuth.ExchangeCodeAsync(JsonSerializer.Deserialize<JsonElement>(
        $"{{\"code\":\"{KnownCode}\",\"state\":\"{exchangeState}\"}}"));

    callbackState = states.Issue();
    callbackResult = await cloudAuth.HandleCallbackAsync("CALLBACK-" + KnownCode, callbackState, new DefaultHttpContext());
}
finally
{
    Console.SetOut(original);
}

var logFile = File.Exists(authLogger.GetLogFilePath()) ? File.ReadAllText(authLogger.GetLogFilePath()) : "";
var output = console.ToString() + "\n" + capturedLogger.Text + "\n" + logFile;

Check(exchangeResult is OkObjectResult, "code exchange no longer succeeds");
Check(callbackResult is RedirectResult { Url: "/settings?auth=success" }, "callback login no longer succeeds");

Check(!output.Contains(KnownCode, StringComparison.Ordinal), "OAuth code written to a log or console");
Check(!output.Contains(KnownCode[..10], StringComparison.Ordinal), "part of the OAuth code written to a log or console");
Check(!output.Contains(exchangeState, StringComparison.Ordinal), "login state written to a log or console");
Check(!output.Contains(callbackState, StringComparison.Ordinal), "callback state written to a log or console");
Check(!output.Contains(cloud.LastAccessToken!, StringComparison.Ordinal), "access token written to a log or console");
Check(!output.Contains(cloud.LastRefreshToken!, StringComparison.Ordinal), "refresh token written to a log or console");

Console.WriteLine("PASS: OAuth code, state and tokens are not written to the console or auth log");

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

sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>Stands in for the Cloud API's code exchange.</summary>
sealed class FakeCloud : HttpMessageHandler
{
    public const string UserId = "log-regression-owner";

    public string? LastAccessToken { get; private set; }
    public string? LastRefreshToken { get; private set; }

    public static string Jwt(string userId)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"HS256\"}")}.{B64($"{{\"userId\":\"{userId}\",\"email\":\"{userId}@example.com\",\"exp\":{DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()}}}")}.sig";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
        using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);

        if (request.RequestUri!.AbsolutePath == "/auth/exchange-code")
        {
            var code = json.RootElement.GetProperty("code").GetString()!;
            LastAccessToken = Jwt(UserId);
            LastRefreshToken = $"refresh-{code}";
            return Json(HttpStatusCode.OK, new { token = LastAccessToken, refreshToken = LastRefreshToken });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}

sealed class CapturingLogger : ILogger<Service_LoginAndAuthentication_Logger>
{
    private readonly StringBuilder _text = new();

    public string Text
    {
        get { lock (_text) return _text.ToString(); }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_text)
        {
            _text.AppendLine(formatter(state, exception));
            if (exception != null) _text.AppendLine(exception.ToString());
        }
    }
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
