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
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.RegularExpressions;
using JunctionRelayServer.Extensions;
using JunctionRelayServer.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// Model servers, presets, profiles and integrations: a database in the OLD shape (single worker,
// tp-pair, Clients with a kind, a job's Profile) goes through the initializer's own statements,
// and the result is driven through the real services.
static class ProfilesRegression
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // The serving tables as 0.9.2.19 created them.
    internal const string OldSchema = @"
        CREATE TABLE Models_Serving_Targets (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, MachineId INTEGER, WorkerMachineId INTEGER, Alias TEXT NOT NULL,
            DisplayName TEXT, Kind TEXT NOT NULL DEFAULT 'static', ControlJson TEXT, Enabled INTEGER NOT NULL DEFAULT 1,
            ContractVersion TEXT, ContractPokedAt DATETIME,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP, UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP);
        CREATE TABLE Models_Serving_Clients (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Kind TEXT NOT NULL DEFAULT 'coding',
            AliasesJson TEXT, PokeJson TEXT, Enabled INTEGER NOT NULL DEFAULT 1, LastPokedAt DATETIME, LastResult TEXT,
            LastSeenAt DATETIME, AppliedJson TEXT,
            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP, UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP);
        CREATE TABLE Models_Serving_Jobs (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, TargetId INTEGER NOT NULL, Action TEXT NOT NULL DEFAULT 'serve',
            Profile TEXT, Phase TEXT NOT NULL DEFAULT 'queued', Step TEXT, Note TEXT, LogTail TEXT, RequestedBy TEXT,
            StartedAt DATETIME DEFAULT CURRENT_TIMESTAMP, UpdatedAt DATETIME DEFAULT CURRENT_TIMESTAMP, FinishedAt DATETIME);";

    internal static string Table(string source, string table)
    {
        var start = source.IndexOf($"CREATE TABLE IF NOT EXISTS {table} (", StringComparison.Ordinal);
        Check(start >= 0, $"the initializer no longer creates {table}");
        return source[start..(source.IndexOf(");", start, StringComparison.Ordinal) + 2)];
    }

    // The initializer's own sequence for the serving tables: renames, amend, data.
    internal static void Migrate(IDbConnection db, string source)
    {
        Service_Models_Serving_Migration.RenameOldNames(db);
        foreach (var table in new[] { "Models_Serving_Targets", "Models_Serving_Integrations", "Models_Serving_Jobs",
                                      "Models_Serving_Profiles", "Models_Serving_ProfileJobs" })
            Service_Database_Schema.CreateOrAmendTable(db, Table(source, table));
        Service_Models_Serving_Migration.MigrateData(db);
    }

    static bool Column(IDbConnection db, string table, string column) =>
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info(@table) WHERE name = @column", new { table, column }) > 0;

    // contractVersion exactly as 0.9.2.19 computed it.
    static string OldVersion(string alias, string baseUrl, string model, string quant, int context, int slots, bool vision, bool reasoning, bool censored)
    {
        var canonical = string.Join("|", new[]
        {
            alias, alias, baseUrl, model, quant, context.ToString(), "65536", slots.ToString(),
            vision ? "1" : "0", reasoning ? "1" : "0", censored ? "1" : "0"
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant()[..16];
    }

    // The serving services, as the server wires them.
    internal static void Register(IServiceCollection services, string connectionString)
    {
        services.AddScoped<IDbConnection>(_ => new SqliteConnection(connectionString));
        services.AddScoped<Service_Database_Manager_Models_ServingTargets>();
        services.AddScoped<Service_Database_Manager_Models_ServingJobs>();
        services.AddScoped<Service_Database_Manager_Models_ServingIntegrations>();
        services.AddScoped<Service_Database_Manager_Models_ServingProfiles>();
        services.AddScoped<Service_Database_Manager_Models_Serving>();
        services.AddScoped<Service_Database_Manager_Models_Catalog>();
        services.AddScoped<Service_Database_Manager_Models_Storage>();
        services.AddScoped<Service_Database_Manager_Lab_Machines>();
        services.AddScoped<Service_Models_Serving_Profiles>();
        services.AddScoped<Service_Models_Serving_Contract>();
        services.AddScoped<Service_Models_Serving_Catalog>();
        services.AddScoped<Controller_Models_ServingControl>();
        services.AddSingleton(sp => new Service_Models_Serving_Poke(sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Service_Models_Serving_Poke>.Instance, ServingPolicy.FromEnvironment()));
        services.AddSingleton(sp => new Service_Models_Serving_Runner(sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Service_Models_Serving_Runner>.Instance, sp.GetRequiredService<Service_Models_Serving_Poke>()));
        services.AddSingleton(sp => new Service_Models_Serving_Activator(sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Service_Models_Serving_Activator>.Instance, sp.GetRequiredService<Service_Models_Serving_Runner>(),
            sp.GetRequiredService<Service_Models_Serving_Poke>()) { PollInterval = TimeSpan.FromMilliseconds(20) });
    }

    // The Settings table, in memory: where the two keys are stored.
    internal sealed class MemorySettings : IService_Settings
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

    sealed class OnlyServingControl : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo type) => type.AsType() == typeof(Controller_Models_ServingControl);
    }

    // OVER THE WIRE: the page's routes, the integrations' two routes and the MCP endpoint, served
    // by the real controller, endpoint map and tool class on a loopback port. State on entry:
    // 'Only A+B' is active and holds box-ab; box-cd and box-abcd are outside it.
    static async Task WireAsync(string connectionString, int activeProfileId, int lastActivationId)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        Register(builder.Services, connectionString);
        var settings = new MemorySettings();
        builder.Services.AddSingleton<IService_Settings>(settings);
        builder.Services.AddSingleton<ISecretsService>(new Service_Secrets(new EphemeralDataProtectionProvider()));
        builder.Services.AddSingleton<Service_Lab_McpKey>();
        builder.Services.AddSingleton<Service_Lab_IntegrationKey>();
        builder.Services.AddSingleton<Service_Models_MCP_Tools>();
        builder.Services.AddMcpServer(o => o.Filters.Request.CallToolFilters.Add(Service_MCP_Argument_Help.Filter))
            .WithHttpTransport()
            .WithTools<Service_Models_MCP_Tools>();
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(Controller_Models_ServingControl).Assembly));
                foreach (var provider in parts.FeatureProviders.OfType<ControllerFeatureProvider>().ToList()) parts.FeatureProviders.Remove(provider);
                parts.FeatureProviders.Add(new OnlyServingControl());
            })
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                o.JsonSerializerOptions.Converters.Add(new Service_Json_UtcDateTimeConverter());
            });
        var app = builder.Build();
        app.MapControllers();
        app.UseLabKeyGate();   // the server's own key check, in front of /mcp and /api/serving
        app.MapMcp("/mcp");
        app.MapServingContract();
        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            const string api = "/api/models/serving-control/";

            async Task<(int Status, string Body)> Send(HttpMethod method, string path, string? json = null)
            {
                using var request = new HttpRequestMessage(method, path);
                if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
            }
            // ---- the key check. `With` sends one request under a given key (null = none) and
            // answers its status; every other request in this method goes under the local key.
            using var bare = new HttpClient { BaseAddress = http.BaseAddress };
            async Task<int> With(string? key, HttpMethod method, string path, string? json = null)
            {
                using var request = new HttpRequestMessage(method, path);
                if (key != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                if (path == "/mcp") request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
                if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using var response = await bare.SendAsync(request);
                return (int)response.StatusCode;
            }
            const string listTools = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}";
            var localKeys = app.Services.GetRequiredService<Service_Lab_McpKey>();
            var integrationKeys = app.Services.GetRequiredService<Service_Lab_IntegrationKey>();
            var localKey = Service_Lab_McpKey.GenerateKey();
            Check(await With(localKey, HttpMethod.Get, "/api/serving/coder") == 404 && await With(localKey, HttpMethod.Post, "/mcp", listTools) == 404,
                "with no key stored, a route answered");
            await localKeys.SetKeyAsync(localKey, null);
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", localKey);

            static string[] Keys(JsonElement o) => o.EnumerateObject().Select(p => p.Name).ToArray();
            static void Has(JsonElement o, string what, params string[] keys)
            {
                var missing = keys.Where(k => !o.TryGetProperty(k, out _)).ToList();
                Check(missing.Count == 0, $"{what} lacks {string.Join(", ", missing)}: {o}");
            }

            // ---- the page's routes.
            var profiles = await Send(HttpMethod.Get, api + "profiles");
            using (var doc = JsonDocument.Parse(profiles.Body))
            {
                var active = doc.RootElement.EnumerateArray().Single(p => p.GetProperty("isActive").GetBoolean());
                Check(Keys(active).SequenceEqual(new[] { "id", "name", "description", "isActive", "members" }), $"GET profiles: {active}");
                Check(Keys(active.GetProperty("members")[0]).SequenceEqual(new[] { "targetId", "aliases" }), "GET profiles: a member's shape");
            }
            var saved = await Send(HttpMethod.Post, api + "profiles", "{\"name\":\"Both pairs\",\"description\":\"A+B and C+D\",\"members\":[{\"targetId\":1,\"aliases\":[]},{\"targetId\":2,\"aliases\":[\"coder\"]}]}");
            Check(saved.Status == 200, $"POST profiles: {saved}");
            int bothId;
            using (var doc = JsonDocument.Parse(saved.Body))
            {
                bothId = doc.RootElement.GetProperty("id").GetInt32();
                Check(!doc.RootElement.GetProperty("isActive").GetBoolean() &&
                      doc.RootElement.GetProperty("members")[1].GetProperty("aliases").EnumerateArray().Select(a => a.GetString()).SequenceEqual(new[] { "box-ab", "coder" }),
                      $"POST profiles did not return the saved object: {saved.Body}");
            }
            var refused = await Send(HttpMethod.Post, api + "profiles", "{\"name\":\"Both pairs\",\"members\":[]}");
            Check(refused.Status == 400 && refused.Body == "a profile named 'Both pairs' already exists.", $"POST profiles refusal is not plain text: {refused}");
            var deleteActive = await Send(HttpMethod.Delete, api + $"profiles/{activeProfileId}");
            Check(deleteActive.Status == 400 && deleteActive.Body.Contains("active profile"), $"DELETE the active profile: {deleteActive}");

            var plan = await Send(HttpMethod.Get, api + $"profiles/{bothId}/plan");
            using (var doc = JsonDocument.Parse(plan.Body))
            {
                Check(Keys(doc.RootElement).SequenceEqual(new[] { "profileId", "profileName", "stopping", "starting", "unchanged", "machines", "warnings" }), $"GET plan: {plan.Body}");
                Has(doc.RootElement.GetProperty("starting")[0], "plan.starting", "targetId", "alias", "displayName", "preset");
                Has(doc.RootElement.GetProperty("unchanged")[0], "plan.unchanged", "targetId", "alias");
                Check(doc.RootElement.GetProperty("starting")[0].GetProperty("preset").GetString() == "glm-5.3", "the plan does not name box-cd's last good preset");
            }
            Check((await Send(HttpMethod.Get, api + "profiles/9999/plan")).Status == 404, "a plan for no profile");
            var again = await Send(HttpMethod.Post, api + $"profiles/{activeProfileId}/activate");
            Check(again.Status == 400 && again.Body.Contains("already the active profile"), $"activating the active profile: {again}");

            // Activate over the wire: box-cd's load is refused here (no script), the switch stands.
            var activate = await Send(HttpMethod.Post, api + $"profiles/{bothId}/activate");
            Check(activate.Status == 200, $"POST activate: {activate}");
            int activationId;
            using (var doc = JsonDocument.Parse(activate.Body)) activationId = doc.RootElement.GetProperty("jobId").GetInt32();
            Check(activationId > lastActivationId, "the activation has no new job id");
            var ended = await EndedAsync(app.Services, activationId);
            var jobBody = await Send(HttpMethod.Get, api + $"profile-jobs/{activationId}");
            using (var doc = JsonDocument.Parse(jobBody.Body))
            {
                Has(doc.RootElement, "GET profile-jobs", "id", "profileId", "phase", "note", "steps", "startedAt", "finishedAt");
                Has(doc.RootElement.GetProperty("steps")[0], "a step", "targetId", "alias", "action", "phase", "note");
                Check(doc.RootElement.GetProperty("phase").GetString() == ended.Phase && doc.RootElement.GetProperty("startedAt").GetString()!.EndsWith("Z"), $"GET profile-jobs: {jobBody.Body}");
            }

            var targets = await Send(HttpMethod.Get, api + "targets");
            using (var doc = JsonDocument.Parse(targets.Body))
            {
                var ab = doc.RootElement.EnumerateArray().Single(r => r.GetProperty("target").GetProperty("alias").GetString() == "box-ab");
                Has(ab.GetProperty("target"), "a server", "id", "machineId", "workerMachineIds", "alias", "displayName", "kind", "controlJson", "enabled", "inActiveProfile", "aliases");
                Check(ab.GetProperty("target").GetProperty("aliases").EnumerateArray().Select(a => a.GetString()).SequenceEqual(new[] { "box-ab", "coder" }) &&
                      ab.GetProperty("target").GetProperty("kind").GetString() == "tp-cluster", $"GET targets: {ab}");
                Has(ab.GetProperty("job"), "a job", "id", "targetId", "action", "preset", "phase", "step", "note", "startedAt", "finishedAt");
                Check(!ab.GetProperty("job").TryGetProperty("profile", out _), "a job still says 'profile'");
            }

            var serve = await Send(HttpMethod.Post, api + "serve", "{\"target\":\"box-ab\",\"profile\":\"deepseek-1017\",\"action\":\"serve\",\"requestedBy\":\"old tray\"}");
            Check(serve.Status == 409 && serve.Body.Contains(ServingPolicy.ScriptVar), $"POST serve with the old 'profile' field: {serve}");
            serve = await Send(HttpMethod.Post, api + "serve", "{\"target\":\"box-ab\",\"preset\":\"deepseek-1017\"}");
            Check(serve.Status == 409 && serve.Body.Contains(ServingPolicy.ScriptVar), $"POST serve with 'preset': {serve}");
            serve = await Send(HttpMethod.Post, api + "serve", "{\"target\":\"box-abcd\",\"preset\":\"deepseek-1017\"}");
            Check(serve.Status == 409 && serve.Body.Contains("is not in the active profile 'Both pairs'"), $"POST serve outside the profile: {serve}");

            var types = await Send(HttpMethod.Get, api + "integration-types");
            using (var doc = JsonDocument.Parse(types.Body))
            {
                Check(doc.RootElement.GetArrayLength() == 5, "GET integration-types: not five");
                Check(Keys(doc.RootElement[0]).SequenceEqual(new[] { "id", "name", "category", "defaultPoke", "uses", "setup" }), $"an integration type: {doc.RootElement[0]}");
            }
            var list = await Send(HttpMethod.Get, api + "integrations");
            using (var doc = JsonDocument.Parse(list.Body))
            {
                Has(doc.RootElement[0], "an integration", "id", "name", "appType", "machineId", "aliasesJson", "pokeJson", "enabled", "lastPokedAt", "lastResult", "lastSeenAt", "appliedJson");
                Check(!doc.RootElement[0].TryGetProperty("kind", out _), "an integration still has a kind");
            }
            var made = await Send(HttpMethod.Post, api + "integrations", "{\"name\":\"wire - Custom\",\"appType\":\"custom\",\"machineId\":null,\"aliasesJson\":\"[\\\"coder\\\"]\",\"pokeJson\":\"{\\\"type\\\":\\\"none\\\"}\",\"enabled\":true}");
            Check(made.Status == 200, $"POST integrations: {made}");
            int madeId;
            using (var doc = JsonDocument.Parse(made.Body)) madeId = doc.RootElement.GetProperty("id").GetInt32();
            var status = await Send(HttpMethod.Get, api + "integrations/status");
            using (var doc = JsonDocument.Parse(status.Body))
            {
                Check(doc.RootElement.GetProperty("versions").TryGetProperty("coder", out _) && doc.RootElement.GetProperty("versions").TryGetProperty("box-cd", out _), $"status versions: {status.Body}");
                var wire = doc.RootElement.GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("id").GetInt32() == madeId);
                Has(wire.GetProperty("status").GetProperty("coder"), "an alias state", "state", "version", "at");
                Check(wire.GetProperty("status").GetProperty("coder").GetProperty("state").GetString() == "unknown", "a new integration is not 'unknown'");
            }
            var poked = await Send(HttpMethod.Post, api + "poke", $"{{\"integrationId\":{madeId},\"target\":null,\"all\":false}}");
            using (var doc = JsonDocument.Parse(poked.Body))
                Check(poked.Status == 200 && Keys(doc.RootElement[0]).SequenceEqual(new[] { "integrationId", "name", "ok", "pullOnly", "message" }), $"POST poke: {poked}");
            Check((await Send(HttpMethod.Post, api + "poke", "{\"target\":\"coder\"}")).Status == 200, "POST poke by an alias of the profile");
            Check((await Send(HttpMethod.Get, api + "clients")).Status == 404, "the old clients route still answers");

            // ---- the integrations' two routes.
            var contract = await Send(HttpMethod.Get, "/api/serving/coder");
            string version;
            using (var doc = JsonDocument.Parse(contract.Body))
            {
                Check(contract.Status == 200, $"GET /api/serving/coder: {contract}");
                Has(doc.RootElement, "the contract", "machine", "alias", "server", "display", "servedId", "sharedWith", "profile", "baseUrl", "model", "quant",
                    "contextTokens", "maxTokens", "slots", "vision", "reasoning", "censored", "phase", "updated", "contractVersion");
                Check(doc.RootElement.GetProperty("alias").GetString() == "coder" && doc.RootElement.GetProperty("server").GetString() == "box-ab" &&
                      doc.RootElement.GetProperty("servedId").GetString() == "box-ab" && doc.RootElement.GetProperty("sharedWith")[0].GetString() == "box-ab" &&
                      doc.RootElement.GetProperty("profile").GetString() == "Both pairs", $"the contract for an extra alias: {contract.Body}");
                version = doc.RootElement.GetProperty("contractVersion").GetString()!;
            }
            var unmapped = await Send(HttpMethod.Get, "/api/serving/box-abcd");
            using (var doc = JsonDocument.Parse(unmapped.Body))
                Check(unmapped.Status == 404 && doc.RootElement.GetProperty("error").GetString() == "alias 'box-abcd' is not in the active profile 'Both pairs'.", $"an unmapped alias over the wire: {unmapped}");
            var asNew = await Send(HttpMethod.Post, "/api/serving/coder/applied", $"{{\"integration\":\"wire - Custom\",\"contractVersion\":\"{version}\"}}");
            Check(asNew.Status == 200 && asNew.Body.Contains("\"status\":\"trued up\"") && asNew.Body.Contains("\"alias\":\"coder\""), $"applied with 'integration' over the wire: {asNew}");
            var asOld = await Send(HttpMethod.Post, "/api/serving/coder/applied", "{\"client\":\"wire - Custom\",\"contractVersion\":\"older\"}");
            Check(asOld.Status == 200 && asOld.Body.Contains("\"status\":\"pending\""), $"applied with the old 'client' field over the wire: {asOld}");
            Check((await Send(HttpMethod.Post, "/api/serving/box-ab/applied", $"{{\"integration\":\"wire - Custom\",\"contractVersion\":\"{version}\"}}")).Status == 400, "an alias the integration does not bind was accepted");

            // ---- the integration key: /api/serving and nothing else; the local key still opens both.
            var applied = $"{{\"integration\":\"wire - Custom\",\"contractVersion\":\"{version}\"}}";
            var integrationKey = Service_Lab_IntegrationKey.GenerateIntegrationKey();
            Check(integrationKey.StartsWith("jrik_") && integrationKey != localKey, "the integration key is not its own key");
            Check(await With(integrationKey, HttpMethod.Get, "/api/serving/coder") == 404, "an integration key that was never saved was accepted");
            await integrationKeys.SetKeyAsync(integrationKey, null);
            Check(settings.Rows.Count == 4 && settings.Rows.Values.All(v => v != "" && !v.Contains(integrationKey) && !v.Contains(localKey)) &&
                  settings.Rows[Service_Lab_IntegrationKey.IntegrationSettingProtection] == Service_Lab_McpKey.ProtectionDataProtection,
                "a key is stored in the clear, or the two keys share a row");
            Check(await With(integrationKey, HttpMethod.Get, "/api/serving/coder") == 200, "the integration key did not read a contract");
            Check(await With(integrationKey, HttpMethod.Post, "/api/serving/coder/applied", applied) == 200, "the integration key did not post applied");
            Check(await With(integrationKey, HttpMethod.Post, "/mcp", listTools) == 404, "the integration key was accepted on /mcp");
            Check(await With(integrationKey, HttpMethod.Get, "/mcp") == 404, "the integration key was accepted on GET /mcp");
            Check(await With(localKey, HttpMethod.Get, "/api/serving/coder") == 200 && await With(localKey, HttpMethod.Post, "/api/serving/coder/applied", applied) == 200 &&
                  await With(localKey, HttpMethod.Post, "/mcp", listTools) == 200, "the local key stopped working beside an integration key");
            foreach (var bad in new[] { null, "", "nope", integrationKey + "x", integrationKey[..^1] })
                Check(await With(bad, HttpMethod.Get, "/api/serving/coder") == 404 && await With(bad, HttpMethod.Post, "/api/serving/coder/applied", applied) == 404 &&
                      await With(bad, HttpMethod.Post, "/mcp", listTools) == 404, "a missing or wrong key was not a 404");

            // Rotated: the old one stops, the new one works. Password-protected: locked is a 404.
            var rotated = Service_Lab_IntegrationKey.GenerateIntegrationKey();
            await integrationKeys.SetKeyAsync(rotated, "a password for the test");
            Check(await With(integrationKey, HttpMethod.Get, "/api/serving/coder") == 404 && await With(rotated, HttpMethod.Get, "/api/serving/coder") == 200, "rotating the integration key");
            integrationKeys.Lock();
            Check(await With(rotated, HttpMethod.Get, "/api/serving/coder") == 404 && await With(localKey, HttpMethod.Get, "/api/serving/coder") == 200, "a locked integration key");
            Check(!await integrationKeys.UnlockAsync("wrong") && await integrationKeys.UnlockAsync("a password for the test") &&
                  await With(rotated, HttpMethod.Get, "/api/serving/coder") == 200 && await With(rotated, HttpMethod.Post, "/mcp", listTools) == 404, "unlocking the integration key");

            // The integration key alone (no local key): contracts answer, /mcp does not exist.
            await localKeys.ClearAsync();
            Check(await With(rotated, HttpMethod.Get, "/api/serving/coder") == 200 && await With(rotated, HttpMethod.Post, "/mcp", listTools) == 404 &&
                  await With(localKey, HttpMethod.Get, "/api/serving/coder") == 404 && await With(localKey, HttpMethod.Post, "/mcp", listTools) == 404, "the integration key without a local key");
            await localKeys.SetKeyAsync(localKey, null);

            // Revoked: it stops, and the local key is untouched.
            await integrationKeys.ClearAsync();
            Check(!(await integrationKeys.GetStatusAsync()).Configured && (await localKeys.GetStatusAsync()).Configured, "revoking the integration key: status");
            Check(await With(rotated, HttpMethod.Get, "/api/serving/coder") == 404 && await With(rotated, HttpMethod.Post, "/api/serving/coder/applied", applied) == 404 &&
                  await With(integrationKey, HttpMethod.Get, "/api/serving/coder") == 404, "a revoked integration key still works");
            Check(await With(localKey, HttpMethod.Get, "/api/serving/coder") == 200 && await With(localKey, HttpMethod.Post, "/mcp", listTools) == 200, "revoking the integration key touched the local key");

            Check((await Send(HttpMethod.Delete, api + $"integrations/{madeId}")).Status == 200, "DELETE integrations");

            // ---- MCP, called the way the tray does: one POST, no session.
            async Task<JsonElement> Mcp(string method, object parameters)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
                request.Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }), Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                Check(response.IsSuccessStatusCode, $"/mcp answered {(int)response.StatusCode}: {text}");
                var line = text.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.StartsWith("data: "));
                using var doc = JsonDocument.Parse(line != null ? line[6..] : text);
                return doc.RootElement.Clone();
            }
            async Task<string> Tool(string name, object arguments)
            {
                var reply = await Mcp("tools/call", new { name, arguments });
                return string.Join("\n", reply.GetProperty("result").GetProperty("content").EnumerateArray().Select(c => c.GetProperty("text").GetString()));
            }

            var tools = (await Mcp("tools/list", new { })).GetProperty("result").GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            foreach (var name in new[] { "models_serving_targets", "models_set_serving_target", "models_serve", "models_job", "models_catalog", "models_contract", "models_poke",
                                         "models_serving_profiles", "models_set_serving_profile", "models_activate_serving_profile", "models_delete_serving_profile",
                                         "models_integrations", "models_set_integration", "models_delete_integration" })
                Check(tools.ContainsKey(name), $"the MCP tool {name} is missing");
            foreach (var gone in new[] { "models_serving_clients", "models_set_serving_client", "models_delete_serving_client" })
                Check(!tools.ContainsKey(gone), $"the MCP tool {gone} is still offered");
            JsonElement Params(string tool) => tools[tool].GetProperty("inputSchema").GetProperty("properties");
            Check(Params("models_serve").TryGetProperty("preset", out _) && !Params("models_serve").TryGetProperty("profile", out _), "models_serve does not take 'preset'");
            Check(Params("models_set_serving_target").TryGetProperty("workerMachines", out _) && !Params("models_set_serving_target").TryGetProperty("workerMachine", out _), "models_set_serving_target has no worker list");
            Check(Params("models_poke").TryGetProperty("integration", out _) && !Params("models_poke").TryGetProperty("client", out _), "models_poke does not take 'integration'");
            Check(Params("models_activate_serving_profile").TryGetProperty("apply", out _), "models_activate_serving_profile has no 'apply'");
            // "profile" never means a preset in what an agent reads: these tools do not say the word at all.
            foreach (var name in new[] { "models_catalog", "models_cancel", "models_delete_integration", "models_poke" })
                Check(!tools[name].GetRawText().Contains("profile", StringComparison.OrdinalIgnoreCase), $"{name} says 'profile'");
            Check(!tools["models_serve"].GetRawText().Replace("active profile", "").Contains("profile", StringComparison.OrdinalIgnoreCase), "models_serve says 'profile' for something other than the active profile");

            var load = await Tool("models_serve", new { target = "box-ab", preset = "deepseek-1017", requestedBy = "tray" });
            Check(load.Contains(ServingPolicy.ScriptVar), $"models_serve over the wire: {load}");
            var oldName = await Tool("models_serve", new { target = "box-ab", profile = "deepseek-1017", requestedBy = "tray" });
            Check(oldName.Contains("Not a parameter: profile.") && oldName.Contains("  preset (optional)"), $"models_serve with the old argument name does not say what to send: {oldName}");

            // The line format the tray parses, with the profile's aliases after it.
            var servers = await Tool("models_serving_targets", new { });
            var trayLine = new Regex(@"^\[(\d+)\] (\S+) \((.*?)\) \| (.*?) \| (\S+)(?: \| (.*))?$");
            var parsed = servers.Split('\n').Select(l => trayLine.Match(l.TrimEnd('\r'))).ToList();
            Check(parsed.All(m => m.Success) && parsed.Count == 4, $"models_serving_targets no longer parses as the tray reads it:\n{servers}");
            var abLine = parsed.Single(m => m.Groups[2].Value == "box-ab");
            Check(abLine.Groups[4].Value == "Spark A + Spark B" && abLine.Groups[5].Value == "tp-cluster" && Regex.IsMatch(abLine.Groups[6].Value, @"^job #\d+ \w+") &&
                  abLine.Groups[6].Value.EndsWith("| aliases box-ab, coder"), $"box-ab's line: {abLine.Value}");
            Check(parsed.Single(m => m.Groups[2].Value == "box-abcd").Groups[6].Value.EndsWith("| not in the active profile"), "a server outside the profile is not marked");

            var dry = await Tool("models_activate_serving_profile", new { profile = "Only A+B" });
            Check(dry.Contains("STOP") == false && dry.Contains("KEEP   box-ab") && dry.Contains("Dry run - nothing changed"), $"the MCP dry run: {dry}");
            Check((await Tool("models_job", new { activation = activationId })).StartsWith($"Activation #{activationId} | profile Both pairs | phase {ended.Phase}"), "models_job activation=");
            Check((await Tool("models_contract", new { machine = "box-abcd" })).StartsWith("alias 'box-abcd' is not in the active profile 'Both pairs'."), "models_contract for an unmapped alias");
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    static async Task<Model_Models_ServingProfileJob> EndedAsync(IServiceProvider provider, int jobId)
    {
        for (var i = 0; i < 400; i++)
        {
            using var scope = provider.CreateScope();
            var job = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>().GetJobAsync(jobId);
            if (job != null && job.Phase is "ready" or "failed") return job!;
            await Task.Delay(50);
        }
        throw new Exception($"profile activation #{jobId} never ended");
    }

    // Before a deploy: a COPY of a real database through the same migration, then what it holds.
    // "moved" on an alias means the release would poke its integrations; an install that was
    // current must print none.   dotnet run -- <Service_Database_Initializer.cs> <copy.db>
    public static async Task MigrateCopyAsync(string initializerPath, string databaseCopy)
    {
        var source = await File.ReadAllTextAsync(initializerPath);
        var connectionString = $"Data Source={databaseCopy}";
        using var db = new SqliteConnection(connectionString);
        db.Open();
        var before = new
        {
            Targets = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Targets"),
            Clients = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Clients"),
            Jobs = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs"),
            JobsWithPreset = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs WHERE Profile IS NOT NULL"),
            Rows = db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving")
        };
        Migrate(db, source);
        Migrate(db, source);
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Targets") == before.Targets, "model servers were lost");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Integrations") == before.Clients, "integrations were lost");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs") == before.Jobs, "jobs were lost");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs WHERE Preset IS NOT NULL") == before.JobsWithPreset, "job presets were lost");
        Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving") == before.Rows, "serving rows were lost");
        Console.WriteLine($"copy: {before.Targets} model server(s), {before.Clients} integration(s), {before.Jobs} job(s), {before.Rows} serving row(s) - all kept");

        var services = new ServiceCollection();
        services.AddScoped<IDbConnection>(_ => new SqliteConnection(connectionString));
        services.AddScoped<Service_Database_Manager_Models_ServingTargets>();
        services.AddScoped<Service_Database_Manager_Models_ServingJobs>();
        services.AddScoped<Service_Database_Manager_Models_ServingIntegrations>();
        services.AddScoped<Service_Database_Manager_Models_ServingProfiles>();
        services.AddScoped<Service_Database_Manager_Models_Serving>();
        services.AddScoped<Service_Database_Manager_Models_Catalog>();
        services.AddScoped<Service_Database_Manager_Lab_Machines>();
        services.AddScoped<Service_Models_Serving_Profiles>();
        services.AddScoped<Service_Models_Serving_Contract>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var machines = (await sp.GetRequiredService<Service_Database_Manager_Lab_Machines>().GetAllMachinesAsync()).ToDictionary(m => m.Id, m => m.Name);
        string Name(int? id) => id.HasValue && machines.TryGetValue(id.Value, out var n) ? n : "-";

        var targets = (await sp.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetAllAsync()).ToList();
        foreach (var t in targets)
            Console.WriteLine($"server  [{t.Id}] {t.Alias} | {t.Kind} | head {Name(t.MachineId)} | workers {string.Join(", ", t.WorkerMachineIds.Select(w => Name(w)))} | {t.ControlJson}");
        foreach (var p in await sp.GetRequiredService<Service_Models_Serving_Profiles>().GetAllAsync())
            Console.WriteLine($"profile [{p.Id}] {p.Name}{(p.IsActive ? " (active)" : "")} | " +
                              string.Join("; ", p.Members.Select(m => $"{targets.First(t => t.Id == m.TargetId).Alias} <- {string.Join(",", m.Aliases)}")));
        foreach (var i in await sp.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>().GetAllAsync())
            Console.WriteLine($"integration [{i.Id}] {i.Name} | {i.AppType} | on {Name(i.MachineId)} | {i.AliasesJson} | {i.LastResult}");

        var moved = 0;
        var contracts = sp.GetRequiredService<Service_Models_Serving_Contract>();
        foreach (var t in targets)
        {
            var contract = await contracts.BuildAsync(t.Id);
            var same = contract != null && contract.ContractVersion == t.ContractVersion;
            if (contract != null && !same) moved++;
            Console.WriteLine($"contract {t.Alias}: {(contract == null ? "not in the active profile" : same ? $"{contract.ContractVersion} unchanged" : $"{t.ContractVersion} -> {contract.ContractVersion} MOVED")}");
        }
        Console.WriteLine(moved == 0 ? "PASS: the copy migrated and no alias's contractVersion moved" : $"NOTE: {moved} alias(es) would be poked after this release");
    }

    public static async Task RunAsync(string initializerPath)
    {
        var source = await File.ReadAllTextAsync(initializerPath);

        // The initializer runs the same three steps, in this order.
        var rename = source.IndexOf("Service_Models_Serving_Migration.RenameOldNames(_db);", StringComparison.Ordinal);
        var create = source.IndexOf("CREATE TABLE IF NOT EXISTS Models_Serving_Targets (", StringComparison.Ordinal);
        var profilesTable = source.IndexOf("CREATE TABLE IF NOT EXISTS Models_Serving_ProfileJobs (", StringComparison.Ordinal);
        var data = source.IndexOf("Service_Models_Serving_Migration.MigrateData(_db);", StringComparison.Ordinal);
        Check(rename >= 0 && rename < create && create < profilesTable && profilesTable < data, "the initializer does not rename, create, then migrate");

        Environment.SetEnvironmentVariable(ServingPolicy.AllowedHostsVar, null);
        Environment.SetEnvironmentVariable(ServingPolicy.ScriptVar, null);
        Environment.SetEnvironmentVariable(ServingPolicy.KeyVar, null);

        // A file, not :memory: - the runner and the activator work on their own connections.
        var file = Path.Combine(Path.GetTempPath(), $"jr-serving-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={file}";
        try
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();

            // ---- the old database: the live shape (two pairs, eight clients, rows, jobs).
            foreach (var table in new[] { "Lab_Machines", "Lab_Components", "Models_Serving" })
            {
                if (table == "Models_Serving")
                    db.Execute("CREATE TABLE Models_Catalog (Id INTEGER PRIMARY KEY, Name TEXT, HfId TEXT, TraitsJson TEXT, Status TEXT DEFAULT 'active');");
                db.Execute(Table(source, table));
            }
            db.Execute(OldSchema);
            db.Execute(@"INSERT INTO Lab_Machines (Id, Name, Hostname) VALUES
                (1,'Spark A','spark-a'),(2,'Spark B','spark-b'),(3,'Spark C','spark-c'),(4,'Spark D','spark-d'),
                (5,'Gateway','gateway'),(6,'Storage','storage'),(7,'Laptop 14 Pro','lt14'),(8,'BuildBox','buildbox'),
                (9,'Sandbox','sandbox'),(10,'Tablet','tablet')");
            db.Execute("INSERT INTO Models_Catalog (Id, Name, HfId, TraitsJson) VALUES (1,'deepseek-v4.1-flash-1017','deepseek/x','[]'), (2,'glm-5.3','zai/glm','[\"uncensored\"]')");

            const string url = "http://spark-a:8888/v1";
            var oldAb = OldVersion("box-ab", url, "deepseek-v4.1-flash-1017", "EXL3", 1048576, 4, true, true, true);
            db.Execute(@"INSERT INTO Models_Serving_Targets (Id, MachineId, WorkerMachineId, Alias, DisplayName, Kind, ControlJson, Enabled, ContractVersion) VALUES
                (1, 3, 4, 'box-cd', 'Sparks C+D', 'tp-pair', '{""head"":""me@spark-c"",""worker"":""me@spark-d"",""timeoutS"":2400}', 1, 'cd-version'),
                (2, 1, 2, 'box-ab', 'Sparks A+B', 'tp-pair', '{""head"":""me@spark-a"",""worker"":""me@spark-b"",""timeoutS"":2400}', 1, @V),
                (3, NULL, NULL, 'old-box', 'Retired box', 'static', NULL, 0, NULL)", new { V = oldAb });
            db.Execute(@"INSERT INTO Models_Serving (ModelId, MachineId, Alias, Mode, Status, Quant, ContextTokens, Slots, Vision, Thinking) VALUES
                (1, 1, 'box-ab', 'resident', 'active', 'EXL3', 1048576, 4, 1, 'on'),
                (2, 3, 'box-cd', 'resident', 'active', 'EXL3-4bpw', 262144, 5, 0, 'on'),
                (2, 1, NULL, 'resident', 'retired', 'EXL3-4bpw', 262144, 5, 0, 'on')");
            db.Execute(@"INSERT INTO Models_Serving_Jobs (Id, TargetId, Action, Profile, Phase) VALUES
                (36, 2, 'serve', 'glm-5.3', 'failed'), (37, 2, 'serve', 'deepseek-1017', 'ready'),
                (38, 1, 'stage', 'flashnext-nvfp4', 'staged'), (39, 1, 'serve', 'glm-5.3', 'ready')");
            const string applied = "{\"box-ab\":{\"Version\":\"VERSION\",\"At\":\"2026-11-21T17:48:00Z\"}}";
            db.Execute(@"INSERT INTO Models_Serving_Clients (Id, Name, Kind, AliasesJson, PokeJson, Enabled, LastResult, AppliedJson) VALUES
                (2,'Laptop 14 Pro - OpenCode','coding','[""box-ab"",""box-cd""]','{""type"":""ssh"",""host"":""me@lt14""}',1,'ok',@Applied),
                (3,'Gateway - OpenClaw','agent','[""box-ab"",""box-cd""]','{""type"":""ssh"",""host"":""me@gateway""}',1,'failed: timed out',NULL),
                (4,'Storage - Open WebUI','chat','[""box-ab"",""box-cd""]','{""type"":""ssh"",""host"":""me@storage""}',1,'ok',NULL),
                (5,'BuildBox - Open WebUI','chat','[""box-ab"",""box-cd""]','{""type"":""ssh"",""host"":""me@buildbox""}',1,'ok',NULL),
                (6,'Sandbox - OpenCode','coding','[""box-ab"",""box-cd""]','{""type"":""none""}',1,'pull-only (no poke)',NULL),
                (7,'Tablet - OpenCode','coding','[""box-ab"",""box-cd""]','{""type"":""none""}',1,NULL,NULL),
                (8,'TabletWin - OpenCode','coding','[""box-ab"",""box-cd""]','{""type"":""none""}',1,NULL,NULL),
                (9,'Gateway - OpenCode','coding','[""box-ab"",""box-cd""]','{""type"":""none""}',1,NULL,NULL),
                (10,'the hallway tablet','dashboard',NULL,'{""type"":""none""}',0,NULL,NULL)",
                new { Applied = applied.Replace("VERSION", oldAb) });

            // ---- the migration, twice: the second boot must change nothing.
            var bootLog = new StringWriter();
            var console = Console.Out;
            Console.SetOut(bootLog);
            try
            {
                Migrate(db, source);
                Migrate(db, source);
            }
            finally { Console.SetOut(console); }

            // ssh delivery is gone: the four ssh integrations are pull-only now, said once in the log.
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Integrations WHERE PokeJson LIKE '%ssh%'") == 0, "an ssh delivery survived the migration");
            Check(db.Query<string>("SELECT PokeJson FROM Models_Serving_Integrations WHERE Id IN (2,3,4,5)").All(j => j == "{\"type\":\"none\"}"), "an ssh integration did not become pull-only");
            var sshLines = bootLog.ToString().Split('\n').Where(l => l.Contains("ssh delivery is gone")).ToList();
            Check(sshLines.Count == 1 && sshLines[0].Contains("4 integration(s)") && sshLines[0].Contains("Gateway - OpenClaw"),
                  $"the ssh migration was not logged exactly once: {string.Join(" / ", sshLines)}");

            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'Models_Serving_Clients'") == 0, "the Clients table is still there");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Integrations") == 9, "integration rows were lost");
            Check(!Column(db, "Models_Serving_Integrations", "Kind"), "an integration still has its free-text kind");
            string? AppType(int id) => db.ExecuteScalar<string?>("SELECT AppType FROM Models_Serving_Integrations WHERE Id = @id", new { id });
            int? Machine(int id) => db.ExecuteScalar<int?>("SELECT MachineId FROM Models_Serving_Integrations WHERE Id = @id", new { id });
            Check(AppType(2) == "opencode" && AppType(3) == "openclaw" && AppType(4) == "open-webui" && AppType(10) == "custom", "appType was not read from the name");
            Check(Machine(2) == 7 && Machine(3) == 5 && Machine(4) == 6 && Machine(5) == 8 && Machine(6) == 9 && Machine(7) == 10 && Machine(9) == 5,
                  "machineId was not matched from the name");
            Check(Machine(10) == null, "a name with no machine part was given a machine");
            Check(db.ExecuteScalar<string>("SELECT LastResult FROM Models_Serving_Integrations WHERE Id = 3") == "failed: timed out", "an integration's last result was lost");
            Check(db.ExecuteScalar<string>("SELECT AppliedJson FROM Models_Serving_Integrations WHERE Id = 2")!.Contains(oldAb), "an integration's applied report was lost");

            Check(!Column(db, "Models_Serving_Targets", "WorkerMachineId"), "the single-worker column is still there");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Targets WHERE Kind = 'tp-pair'") == 0, "a tp-pair server remains");
            Check(db.ExecuteScalar<string>("SELECT ContractVersion FROM Models_Serving_Targets WHERE Id = 2") == oldAb, "a server's pushed contract version was lost");
            Check(Column(db, "Models_Serving_Jobs", "Preset") && !Column(db, "Models_Serving_Jobs", "Profile"), "the job column was not renamed");
            Check(db.ExecuteScalar<string>("SELECT Preset FROM Models_Serving_Jobs WHERE Id = 37") == "deepseek-1017", "a job's preset was lost");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs") == 4, "job rows were lost");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving WHERE Status = 'active'") == 2, "serving rows changed");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Profiles") == 1, "the second boot made another profile");

            // ---- the services, as the server wires them.
            var services = new ServiceCollection();
            Register(services, connectionString);
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;
            var targets = sp.GetRequiredService<Service_Database_Manager_Models_ServingTargets>();
            var profiles = sp.GetRequiredService<Service_Models_Serving_Profiles>();
            var profileDb = sp.GetRequiredService<Service_Database_Manager_Models_ServingProfiles>();
            var contracts = sp.GetRequiredService<Service_Models_Serving_Contract>();
            var integrations = sp.GetRequiredService<Service_Database_Manager_Models_ServingIntegrations>();
            var poke = provider.GetRequiredService<Service_Models_Serving_Poke>();
            var runner = provider.GetRequiredService<Service_Models_Serving_Runner>();
            var activator = provider.GetRequiredService<Service_Models_Serving_Activator>();
            var controller = sp.GetRequiredService<Controller_Models_ServingControl>();
            var tools = new Service_Models_MCP_Tools(provider.GetRequiredService<IServiceScopeFactory>());

            // The servers, in the new shape.
            var ab = (await targets.GetByAliasAsync("box-ab"))!;
            var cd = (await targets.GetByAliasAsync("box-cd"))!;
            Check(ab.Kind == "tp-cluster" && ab.MachineId == 1 && ab.WorkerMachineIds.SequenceEqual(new[] { 2 }), "box-ab did not become a cluster with its worker in a list");
            using (var control = JsonDocument.Parse(ab.ControlJson!))
            {
                Check(!control.RootElement.TryGetProperty("worker", out _), "the control block still has 'worker'");
                Check(control.RootElement.GetProperty("workers")[0].GetString() == "me@spark-b" &&
                      control.RootElement.GetProperty("head").GetString() == "me@spark-a" &&
                      control.RootElement.GetProperty("timeoutS").GetInt32() == 2400, "the control block was not carried into 'workers'");
            }

            // The Default profile: active, every ENABLED server under its own alias.
            var all = await profiles.GetAllAsync();
            var def = all.Single();
            Check(def.Name == "Default" && def.IsActive, "no active Default profile");
            Check(def.Members.Select(m => m.TargetId).OrderBy(i => i).SequenceEqual(new[] { 1, 2 }), "Default does not hold exactly the enabled servers");
            Check(def.Members.All(m => m.Aliases.Count == 1), "a Default member has more than its own alias");

            // ---- the contract: an unchanged alias keeps its fingerprint, so this release pokes nobody.
            var (contract, _) = await contracts.ForAliasAsync("box-ab");
            Check(contract != null, "box-ab has no contract");
            Check(contract!.ContractVersion == oldAb, $"box-ab's contractVersion moved: {oldAb} -> {contract.ContractVersion}");
            Check(contract.Alias == "box-ab" && contract.Server == "box-ab" && contract.ServedId == "box-ab" &&
                  contract.SharedWith.Count == 0 && contract.Profile == "Default", "the new contract fields are wrong for a plain alias");
            var contractJson = JsonSerializer.Serialize(contract, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            foreach (var field in new[] { "\"alias\"", "\"server\"", "\"servedId\"", "\"sharedWith\":[]", "\"profile\":\"Default\"", "\"contractVersion\"", "\"baseUrl\"" })
                Check(contractJson.Contains(field), $"the contract JSON lacks {field}");
            await poke.PokeForTargetIfChangedAsync(ab.Id, "test");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Integrations WHERE LastPokedAt IS NOT NULL") == 0, "the migration alone poked an integration");
            Check((await contracts.ForAliasAsync(ab.Id.ToString())).Contract!.ContractVersion == oldAb, "the contract by server id differs");

            var (missing, why) = await contracts.ForAliasAsync("box-abcd");
            Check(missing == null && why == "alias 'box-abcd' is not in the active profile 'Default'.", $"an unmapped alias: {why}");

            // ---- /applied: the new field and the old one.
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            async Task<(int Status, string Body)> Applied(string alias, string json)
            {
                var report = JsonSerializer.Deserialize<ServingAppliedReport>(json, web)!;
                var (status, body) = await contracts.RecordAppliedAsync(alias, report.Integration ?? report.Client, report.ContractVersion);
                return (status, JsonSerializer.Serialize(body, web));
            }
            var asNew = await Applied("box-ab", $"{{\"integration\":\"Gateway - OpenCode\",\"contractVersion\":\"{oldAb}\"}}");
            Check(asNew.Status == 200 && asNew.Body.Contains("\"status\":\"trued up\"") && asNew.Body.Contains("\"integration\":\"Gateway - OpenCode\""), $"applied with 'integration': {asNew}");
            var asOld = await Applied("box-cd", "{\"client\":\"Gateway - OpenCode\",\"contractVersion\":\"stale\"}");
            Check(asOld.Status == 200 && asOld.Body.Contains("\"status\":\"pending\""), $"applied with the old 'client' field: {asOld}");
            var gateway = Service_Database_Manager_Models_ServingIntegrations.AppliedOf((await integrations.GetByIdAsync(9))!);
            Check(gateway["box-ab"].Version == oldAb && gateway["box-cd"].Version == "stale", "the applied reports were not recorded per alias");
            Check((await Applied("box-ab", "{\"integration\":\"nobody\",\"contractVersion\":\"x\"}")).Status == 404, "an unknown integration name was accepted");
            Check((await Applied("box-zz", "{\"integration\":\"Gateway - OpenCode\",\"contractVersion\":\"x\"}")).Status == 404, "an alias outside the profile was accepted");
            Check((await Applied("box-ab", "{\"contractVersion\":\"x\"}")).Status == 400, "a report with no name was accepted");

            // ---- the preset rename on the wire: `preset`, and the old `profile` field.
            var oldField = JsonSerializer.Deserialize<Controller_Models_ServingControl.ServeRequest>("{\"target\":\"box-ab\",\"profile\":\"deepseek-1017\"}", web)!;
            var served = await controller.Serve(oldField) as ConflictObjectResult;
            Check(served != null && ((string)served.Value!).Contains(ServingPolicy.ScriptVar), $"a serve with the old 'profile' field did not reach the driver: {served?.Value}");
            var newField = JsonSerializer.Deserialize<Controller_Models_ServingControl.ServeRequest>("{\"target\":\"box-ab\",\"preset\":\"deepseek-1017\"}", web)!;
            Check(((string)((ConflictObjectResult)await controller.Serve(newField)).Value!).Contains(ServingPolicy.ScriptVar), "a serve with 'preset' did not reach the driver");
            var none = JsonSerializer.Deserialize<Controller_Models_ServingControl.ServeRequest>("{\"target\":\"box-ab\"}", web)!;
            Check(((string)((ConflictObjectResult)await controller.Serve(none)).Value!) == "preset is required.", "a serve with no preset was not refused for that");
            var jobJson = JsonSerializer.Serialize(await sp.GetRequiredService<Service_Database_Manager_Models_ServingJobs>().GetByIdAsync(37), web);
            Check(jobJson.Contains("\"preset\":\"deepseek-1017\"") && !jobJson.Contains("\"profile\""), $"a job does not expose 'preset': {jobJson}");

            // ---- a four-machine server, and the profile rules.
            var four = await tools.ModelsSetServingTargetAsync(alias: "box-abcd", displayName: "Sparks A-D", kind: "tp-cluster",
                machine: "Spark A", workerMachines: "Spark B, Spark C, Spark D",
                controlJson: "{\"head\":\"me@spark-a\",\"workers\":[\"me@spark-b\",\"me@spark-c\",\"me@spark-d\"]}");
            Check(four.StartsWith("Created model server") && four.Contains("NOT added to the active profile"), $"the four-machine server: {four}");
            var abcd = (await targets.GetByAliasAsync("box-abcd"))!;
            Check(abcd.WorkerMachineIds.SequenceEqual(new[] { 2, 3, 4 }), "the worker list was not stored");
            Check((await tools.ModelsSetServingTargetAsync(alias: "bad", kind: "tp-cluster", controlJson: "{\"head\":\"me@spark-a\",\"workers\":[\"root@evil.example\"]}"))
                  .Contains("not a model server or a Lab machine"), "a worker host that is not on record was accepted");
            Check((await runner.StartAsync(abcd.Id, "deepseek-1017", "test")).error!.Contains("is not in the active profile 'Default'"), "a server outside the active profile was served");

            Model_Models_ServingProfile P(string name, params (int Target, string[] Aliases)[] members) => new()
            {
                Name = name,
                Members = members.Select(m => new Model_Models_ServingProfile.Member { TargetId = m.Target, Aliases = m.Aliases.ToList() }).ToList()
            };
            var both = await profiles.SaveAsync(P("Broken", (ab.Id, Array.Empty<string>()), (abcd.Id, Array.Empty<string>())));
            Check(both.Saved == null && both.Error!.Contains("Spark A is in both"), $"a machine in two servers was accepted: {both.Error}");
            var twice = await profiles.SaveAsync(P("Broken", (ab.Id, Array.Empty<string>()), (cd.Id, new[] { "box-ab" })));
            Check(twice.Saved == null && twice.Error!.Contains("alias 'box-ab' would reach both"), $"an alias reaching two servers was accepted: {twice.Error}");
            var sameName = await profiles.SaveAsync(P("default", (ab.Id, Array.Empty<string>())));
            Check(sameName.Saved == null && sameName.Error!.Contains("already exists"), "a second profile with the same name was accepted");
            Check((await profiles.DeleteAsync(def.Id)).Error!.Contains("active profile"), "the active profile was deleted");
            var dropServing = await profiles.SaveAsync(new Model_Models_ServingProfile { Id = def.Id, Name = "Default", Members = P("x", (cd.Id, Array.Empty<string>())).Members });
            Check(dropServing.Saved == null && dropServing.Error!.Contains("is serving in the active profile"), $"the active profile dropped a serving server: {dropServing.Error}");

            var (cluster, clusterError, _) = await profiles.SaveAsync(P("Cluster of four", (abcd.Id, new[] { "box-ab", "box-cd" })));
            Check(cluster != null, $"the cluster profile was refused: {clusterError}");
            Check(cluster!.Members.Single().Aliases.SequenceEqual(new[] { "box-abcd", "box-ab", "box-cd" }) && !cluster.IsActive, "the cluster profile's aliases are wrong");
            var grown = Model_Models_ServingTarget.NormalizeControl(ab.ControlJson);
            ab.WorkerMachineIds = new List<int> { 2, 3 };
            Check((await profiles.TargetChangeProblemAsync(ab))!.Contains("Spark C is in both"), "a server edit that breaks a profile was accepted");
            ab = (await targets.GetByAliasAsync("box-ab"))!;
            Check(grown == ab.ControlJson, "an already-moved control block was rewritten");

            // ---- the plan, and an activation that cannot stop a server: nothing switches.
            var plan = (await profiles.PlanAsync(cluster.Id))!;
            Check(plan.Stopping.Select(s => s.Alias).SequenceEqual(new[] { "box-ab", "box-cd" }), "the plan does not stop the two pairs");
            Check(plan.Stopping[0].Serving == "deepseek-v4.1-flash-1017 · EXL3" && plan.Stopping[0].Preset == "deepseek-1017", $"the plan does not say what box-ab serves: {plan.Stopping[0].Serving} / {plan.Stopping[0].Preset}");
            Check(plan.Starting.Single().Alias == "box-abcd" && plan.Starting[0].Preset == null, "the plan does not start the cluster idle");
            Check(plan.Machines.OrderBy(m => m).SequenceEqual(new[] { "Spark A", "Spark B", "Spark C", "Spark D" }), $"the plan's machines: {string.Join(",", plan.Machines)}");
            Check(plan.Warnings.Any(w => w.Contains("no last-good preset")) && plan.Warnings.Any(w => w.StartsWith("Stopping ends every request")), "the plan's warnings are missing");
            var dry = await tools.ModelsActivateServingProfileAsync("Cluster of four");
            Check(dry.Contains("STOP   box-ab") && dry.Contains("Dry run") && (await profileDb.GetActiveAsync())!.Id == def.Id, $"the MCP dry run changed something: {dry}");

            var (refusedJob, _, _) = await activator.ActivateAsync(cluster.Id, "test");
            var refused = await EndedAsync(provider, refusedJob!.Id);
            Check(refused.Phase == "failed" && refused.Note!.Contains("NOT switched"), $"an activation whose stop failed: {refused.Phase} {refused.Note}");
            Check(refused.Steps[0].Action == "stop" && refused.Steps[0].Phase == "failed" && refused.Steps.Skip(1).All(s => s.Phase == "skipped"), "the failed activation's steps are wrong");
            Check((await profileDb.GetActiveAsync())!.Id == def.Id, "a failed stop still switched the profile");
            Check((await activator.ActivateAsync(def.Id, "test")).Refusal == Service_Models_Serving_Activator.Refusal.Invalid, "the active profile was activated again");

            // ---- with nothing left serving on the pairs, the switch goes through.
            db.Execute("UPDATE Models_Serving SET Status = 'retired', Alias = NULL WHERE Status = 'active'");
            var (switchJob, switchError, _) = await activator.ActivateAsync(cluster.Id, "test");
            Check(switchJob != null, $"the activation was refused: {switchError}");
            var switched = await EndedAsync(provider, switchJob!.Id);
            Check(switched.Phase == "ready" && switched.Note!.Contains("left idle: box-abcd") && switched.Note.Contains("integration(s) poked"), $"the activation: {switched.Phase} {switched.Note}");
            Check((await profileDb.GetActiveAsync())!.Id == cluster.Id && db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Profiles WHERE IsActive = 1") == 1, "the profile was not switched to exactly one active");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Integrations WHERE Enabled = 1 AND LastPokedAt IS NULL") == 0, "an enabled integration was not poked by the activation");
            var jobView = JsonSerializer.Serialize(switched, web);
            foreach (var field in new[] { "\"profileId\"", "\"phase\":\"ready\"", "\"steps\":[", "\"targetId\"", "\"action\":\"idle\"", "\"startedAt\"", "\"finishedAt\"" })
                Check(jobView.Contains(field), $"the activation job JSON lacks {field}: {jobView}");

            // Aliases now resolve through the new profile: both old aliases reach the one server.
            var viaAb = (await contracts.ForAliasAsync("box-ab")).Contract!;
            Check(viaAb.Alias == "box-ab" && viaAb.Server == "box-abcd" && viaAb.ServedId == "box-abcd" && viaAb.Profile == "Cluster of four", "box-ab does not reach the cluster");
            Check(viaAb.SharedWith.SequenceEqual(new[] { "box-abcd", "box-cd" }), $"sharedWith: {string.Join(",", viaAb.SharedWith)}");
            Check(viaAb.ContractVersion != oldAb, "an alias that moved to another server kept its fingerprint");
            Check((await contracts.ForAliasAsync("BOX-CD")).Contract!.Server == "box-abcd" && (await contracts.ForAliasAsync("box-abcd")).Contract!.SharedWith.Count == 2, "the other aliases do not reach the cluster");
            Check((await contracts.ForAliasAsync(ab.Id.ToString())).Error == "model server 'box-ab' is not in the active profile 'Cluster of four'.", "a server id outside the profile resolved");
            Check((await runner.StartAsync(ab.Id, "deepseek-1017", "test")).error!.Contains("not in the active profile"), "a server that left the profile was served");
            var view = (await controller.GetTargets() as OkObjectResult)!.Value!;
            var viewJson = JsonSerializer.Serialize(view, web);
            Check(viewJson.Contains("\"workerMachineIds\":[2,3,4]") && viewJson.Contains("\"inActiveProfile\":true") &&
                  viewJson.Contains("\"aliases\":[\"box-abcd\",\"box-ab\",\"box-cd\"]") && viewJson.Contains("\"inActiveProfile\":false"), $"GET targets: {viewJson}");
            Check(!viewJson.Contains("workerMachineIdsJson") && !viewJson.Contains("\"workerMachineId\":"), "GET targets leaks a column or the old field");

            // The poke for a server reaches the integrations bound to ANY alias that reaches it.
            db.Execute("UPDATE Models_Serving_Integrations SET LastPokedAt = NULL");
            var pokedNow = await poke.PokeAsync(abcd.Id, null, false);
            Check(pokedNow.Count == 8 && pokedNow.All(r => r.IntegrationId > 0), $"a poke for the cluster reached {pokedNow.Count} integration(s)");

            // ---- a profile that maps only box-ab: its load is refused (no script here), the switch stands.
            var (onlyAb, _, _) = await profiles.SaveAsync(P("Only A+B", (ab.Id, Array.Empty<string>())));
            var (backJob, _, _) = await activator.ActivateAsync(onlyAb!.Id, "test");
            var back = await EndedAsync(provider, backJob!.Id);
            Check(back.Phase == "failed" && back.Note!.Contains("did not load: box-ab") && back.Steps.Single().Action == "start", $"an activation whose load failed: {back.Phase} {back.Note}");
            Check((await profileDb.GetActiveAsync())!.Id == onlyAb.Id, "a failed load undid the switch");

            // Integration status through the active profile: box-cd is not mapped any more.
            // Gateway reports the version box-ab carries now; the Laptop still holds the old one; Tablet never reported.
            var live = (await contracts.ForAliasAsync("box-ab")).Contract!.ContractVersion;
            Check((await Applied("box-ab", $"{{\"integration\":\"Gateway - OpenCode\",\"contractVersion\":\"{live}\"}}")).Body.Contains("trued up"), "a current report is not trued up");
            var status = JsonSerializer.Serialize((await controller.GetIntegrationStatus() as OkObjectResult)!.Value, web);
            Check(status.Contains("\"integrations\":[") && status.Contains($"\"versions\":{{\"box-ab\":\"{live}\"}}"), $"integration status: {status}");
            Check(status.Contains("\"box-cd\":{\"state\":\"not in profile\"") &&
                  status.Contains($"\"box-ab\":{{\"state\":\"trued up\",\"version\":\"{live}\"") &&
                  status.Contains($"\"box-ab\":{{\"state\":\"pending\",\"version\":\"{oldAb}\"") &&
                  status.Contains("\"box-ab\":{\"state\":\"unknown\""), $"integration status: {status}");
            Check((await tools.ModelsIntegrationsAsync()).Contains("box-cd not in profile"), "models_integrations does not say 'not in profile'");

            // ---- integrations over the API and MCP: the type catalog is the list of types.
            var types = Service_Models_Serving_IntegrationTypes.All;
            Check(types.Select(t => t.Id).SequenceEqual(new[] { "opencode", "open-webui", "openclaw", "clankershift-clanker", "custom" }), "the type catalog's entries changed");
            Check(types.All(t => !(t.Setup ?? "").Contains("ssh", StringComparison.OrdinalIgnoreCase)) &&
                  Service_Models_Serving_IntegrationTypes.Find("opencode")!.DefaultPoke == "none" &&
                  Service_Models_Serving_IntegrationTypes.Find("openclaw")!.DefaultPoke == "none", "the type catalog still offers ssh");
            Check(types.All(t => !string.IsNullOrWhiteSpace(t.Setup) && t.DefaultPoke is "webhook" or "none" &&
                                 t.Category is "coding" or "chat" or "agent" or "dashboard" or "other"), "a type catalog entry is incomplete");
            Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "x", AppType = "nonsense" }) is BadRequestObjectResult, "an unknown appType was accepted");
            Check(await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "x", AppType = "opencode", AliasesJson = "[\"nowhere\"]" }) is BadRequestObjectResult, "an unknown alias was accepted");
            var made = (await controller.SaveIntegration(new Model_Models_ServingIntegration { Name = "Spark E - Clanker", AppType = "clankershift-clanker", MachineId = 1, AliasesJson = "[\"box-cd\"]" }) as OkObjectResult)?.Value as Model_Models_ServingIntegration;
            Check(made != null && made.Id > 0, "an integration bound to a known alias outside the active profile was refused");
            Check((await tools.ModelsSetIntegrationAsync(name: "tool-made", appType: "open-webui", machine: "Storage", aliases: "box-ab")).StartsWith("Created integration"), "models_set_integration refused a valid integration");
            Check((await tools.ModelsDeleteIntegrationAsync(made!.Id)).StartsWith("Deleted integration"), "models_delete_integration failed");
            Check((await tools.ModelsDeleteServingProfileAsync("Cluster of four")).StartsWith("Deleted profile"), "an inactive profile was not deleted");
            Check((await tools.ModelsServingProfilesAsync()).Contains("Only A+B (ACTIVE)"), "models_serving_profiles does not mark the active one");

            await WireAsync(connectionString, onlyAb.Id, backJob.Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { file, file + "-wal", file + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
        Console.WriteLine("PASS: old serving tables migrated with their data, unchanged alias keeps its contractVersion, " +
                          "aliases resolve through the active profile, profile rules, plan and activation, applied and serve accept the old field names, " +
                          "page routes, contract routes and MCP tools answer over the wire in the agreed shapes; " +
                          "the integration key opens /api/serving only, the local key both, and a revoked key neither");
    }
}
