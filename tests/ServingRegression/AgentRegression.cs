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

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Interfaces;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

// THE AGENT DRIVER: the real runner, key store and controller against a stub model server agent
// on a loopback port that speaks ModelServerAgent/CONTRACT.md v1. Covers status, presets, held, a
// serve job polled to ready (and recorded), 409 busy, a wrong key, a bad host and the key routes.
static class AgentRegression
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    const string AgentKey = "jrms_test-key-the-stub-agent-holds-0123456789";
    const string OtherKey = "jrms_a-different-key-the-agent-does-not-hold-xx";

    // The stub agent. Answers 404 with an empty body to anything without its key, as the contract says.
    sealed class StubAgent : IDisposable
    {
        readonly HttpListener _listener = new();
        readonly ConcurrentDictionary<string, int> _polls = new();
        public readonly ConcurrentQueue<string> Requests = new();
        public volatile bool Busy;
        public int Port { get; }

        public StubAgent()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        const string Ready = "{\"phase\":\"ready\",\"up\":true,\"loaded\":\"glm-flash\",\"served\":\"glm-5.3-flash\"," +
                             "\"catalog\":\"zai/glm-5.3-flash\",\"quant\":\"NVFP4\",\"image\":\"vllm/vllm-openai:v1\"}";

        static string Job(string id, string phase, bool done, string? status = null) =>
            $"{{\"id\":\"{id}\",\"action\":\"serve\",\"preset\":\"glm-flash\",\"phase\":\"{phase}\",\"done\":{(done ? "true" : "false")}," +
            $"\"note\":\"\",\"output\":\"swap: nothing -> glm-flash\"{(status == null ? "" : $",\"status\":{status}")}}}";

        async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { return; }
                try { Answer(ctx); } catch { ctx.Response.StatusCode = 500; ctx.Response.Close(); }
            }
        }

        void Answer(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url!.AbsolutePath;
            var method = ctx.Request.HttpMethod;
            Requests.Enqueue($"{method} {path}");
            void Send(int code, string? body)
            {
                ctx.Response.StatusCode = code;
                if (body != null)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    ctx.Response.OutputStream.Write(bytes);
                }
                ctx.Response.Close();
            }
            if (ctx.Request.Headers["Authorization"] != $"Bearer {AgentKey}") { Send(404, null); return; }

            switch (method, path)
            {
                case ("GET", "/v1/agent"):
                    Send(200, "{\"agent\":\"junctionrelay-model-server-agent\",\"version\":\"1.0.0\",\"contract\":1,\"busy\":false,\"active_job\":null,\"machine\":\"stub\"}");
                    return;
                case ("GET", "/v1/status"):
                    Send(200, Ready);
                    return;
                case ("GET", "/v1/presets"):
                    Send(200, "{\"presets\":[{\"name\":\"glm-flash\",\"catalog\":\"zai/glm-5.3-flash\",\"quant\":\"NVFP4\",\"container\":\"glm\",\"running\":true,\"stageable\":true}," +
                              "{\"name\":\"flashnext-nvfp4\",\"catalog\":\"org/flash-next\",\"quant\":\"NVFP4\",\"container\":\"fn\",\"running\":false,\"stageable\":false}]}");
                    return;
                case ("GET", "/v1/held"):
                    Send(200, "{\"held\":[{\"repo\":\"zai/glm-5.3-flash\",\"revision\":\"abc123\",\"size\":\"212G\"}]}");
                    return;
                case ("POST", "/v1/serve"):
                    if (Busy) { Send(409, "{\"error\":\"busy: job 77 (serve) is loading\"}"); return; }
                    var id = Guid.NewGuid().ToString("N");
                    _polls[id] = 0;
                    ctx.Response.Headers["Location"] = $"/v1/jobs/{id}";
                    Send(202, $"{{\"job\":{Job(id, "queued", false)}}}");
                    return;
            }
            if (method == "GET" && path.StartsWith("/v1/jobs/", StringComparison.Ordinal))
            {
                var id = path["/v1/jobs/".Length..];
                if (!_polls.ContainsKey(id)) { Send(404, "{\"error\":\"not found\"}"); return; }
                var n = _polls.AddOrUpdate(id, 1, (_, v) => v + 1);
                Send(200, $"{{\"job\":{(n < 2 ? Job(id, "loading", false) : Job(id, "ready", true, Ready))}}}");
                return;
            }
            Send(404, "{\"error\":\"not found\"}");
        }

        public void Dispose() => _listener.Close();
    }

    static async Task<Model_Models_ServingJob> FinishedAsync(IServiceProvider provider, int jobId)
    {
        for (var i = 0; i < 300; i++)
        {
            using var scope = provider.CreateScope();
            var job = await scope.ServiceProvider.GetRequiredService<Service_Database_Manager_Models_ServingJobs>().GetByIdAsync(jobId);
            if (job?.FinishedAt != null) return job;
            await Task.Delay(20);
        }
        throw new Exception($"job #{jobId} did not finish");
    }

    public static async Task RunAsync(string initializerPath)
    {
        var source = await File.ReadAllTextAsync(initializerPath);
        Environment.SetEnvironmentVariable(ServingPolicy.AllowedHostsVar, null);
        Environment.SetEnvironmentVariable(ServingPolicy.LegacyAllowedHostsVar, null);
        Environment.SetEnvironmentVariable(ServingPolicy.ScriptVar, null);
        Environment.SetEnvironmentVariable(ServingPolicy.KeyVar, null);

        using var stub = new StubAgent();
        var file = Path.Combine(Path.GetTempPath(), $"jr-agent-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={file}";
        try
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            foreach (var table in new[] { "Lab_Machines", "Lab_Components", "Models_Serving" })
            {
                if (table == "Models_Serving")
                    db.Execute("CREATE TABLE Models_Catalog (Id INTEGER PRIMARY KEY, Name TEXT, HfId TEXT, TraitsJson TEXT, Status TEXT DEFAULT 'active');");
                db.Execute(ProfilesRegression.Table(source, table));
            }
            db.Execute(ProfilesRegression.OldSchema);
            // Spark C is on record at the stub's address; nothing is on record at evil.example.
            db.Execute("INSERT INTO Lab_Machines (Id, Name, Hostname) VALUES (1, 'Spark C', '127.0.0.1'), (2, 'Spark D', 'spark-d')");
            db.Execute("INSERT INTO Models_Catalog (Id, Name, HfId, TraitsJson) VALUES (1, 'glm-5.3-flash', 'zai/glm-5.3-flash', '[]')");
            var url = $"http://127.0.0.1:{stub.Port}";
            db.Execute(@"INSERT INTO Models_Serving_Targets (Id, MachineId, Alias, DisplayName, Kind, ControlJson, Enabled) VALUES
                (1, 1, 'box-cd', 'Sparks C+D', 'agent', @Ok, 1),
                (2, NULL, 'box-evil', 'Not on record', 'agent', '{""url"":""http://evil.example:8790"",""head"":""evil.example"",""workers"":[""evil.example""]}', 1),
                (3, 1, 'box-wrong', 'Wrong key', 'agent', @Ok, 1),
                (4, 1, 'box-nokey', 'No key', 'agent', @Ok, 1)",
                new { Ok = $"{{\"url\":\"{url}\",\"timeoutS\":60}}" });
            var console = Console.Out;
            Console.SetOut(TextWriter.Null);
            try { ProfilesRegression.Migrate(db, source); }
            finally { Console.SetOut(console); }

            var services = new ServiceCollection();
            ProfilesRegression.Register(services, connectionString);
            services.AddSingleton<IService_Settings>(new ProfilesRegression.MemorySettings());
            services.AddSingleton<ISecretsService>(new Service_Secrets(new EphemeralDataProtectionProvider()));
            services.AddSingleton<Service_Models_ServerKeys>();
            using var provider = services.BuildServiceProvider();
            var runner = provider.GetRequiredService<Service_Models_Serving_Runner>();
            runner.AgentPollInterval = TimeSpan.FromMilliseconds(20);
            var keys = provider.GetRequiredService<Service_Models_ServerKeys>();
            await keys.SetAsync(1, AgentKey);
            await keys.SetAsync(2, AgentKey);
            await keys.SetAsync(3, OtherKey);
            using var scope = provider.CreateScope();
            var controller = scope.ServiceProvider.GetRequiredService<Controller_Models_ServingControl>();

            // ---- reads: presets and held, through the runner as the page and the tools call them.
            var (presets, presetsError) = await runner.PresetsAsync(1);
            Check(presetsError == null && presets.Select(p => p.Name).SequenceEqual(new[] { "glm-flash", "flashnext-nvfp4" }) &&
                  presets[0].Running && presets[0].Stageable && !presets[1].Stageable && presets[1].Catalog == "org/flash-next",
                  $"the agent's presets: {presetsError}");
            var (held, heldError) = await runner.HeldAsync(1);
            Check(heldError == null && held.Count == 1 && held[0] == ("zai/glm-5.3-flash", "abc123", "212G"), $"the agent's held list: {heldError}");

            // ---- a serve job, polled to ready: the box's status recorded as the machine's serving row.
            var (job, startError) = await runner.StartAsync(1, "glm-flash", "agent-test");
            Check(job != null && startError == null, $"serve on an agent server was refused: {startError}");
            var done = await FinishedAsync(provider, job!.Id);
            Check(done.Phase == "ready", $"the serve job ended {done.Phase}: {done.Note}");
            Check(done.LogTail != null && done.LogTail.StartsWith("agent job ") && done.LogTail.Contains("swap: nothing -> glm-flash"), $"the job's log tail: {done.LogTail}");
            var row = db.QuerySingleOrDefault<(long ModelId, string Quant, string Alias)?>(
                "SELECT ModelId, Quant, Alias FROM Models_Serving WHERE MachineId = 1 AND Status = 'active'");
            Check(row == (1L, "NVFP4", "box-cd"), $"the ready status was not recorded: {row}");
            Check(stub.Requests.Contains("GET /v1/agent") && stub.Requests.Count(r => r.StartsWith("GET /v1/jobs/")) >= 2, "the runner did not check the agent and poll its job");

            // ---- 409: the agent is busy. The job fails with the agent's words, nothing is recorded.
            stub.Busy = true;
            var (busyJob, busyError) = await runner.StartAsync(1, "glm-flash", "agent-test");
            Check(busyJob != null && busyError == null, $"a busy agent should be found out by the job: {busyError}");
            var busy = await FinishedAsync(provider, busyJob!.Id);
            Check(busy.Phase == "failed" && busy.Note!.Contains("busy") && busy.Note.Contains("job 77"), $"409 busy: {busy.Phase} {busy.Note}");
            stub.Busy = false;

            // ---- a wrong key: an empty 404, said as a key problem. Reads and jobs alike.
            var (_, wrongPresets) = await runner.PresetsAsync(3);
            Check(wrongPresets != null && wrongPresets.Contains("answered 404") && wrongPresets.Contains("key"), $"a wrong key on presets: {wrongPresets}");
            var (wrongJob, _) = await runner.StartAsync(3, "glm-flash", "agent-test");
            var wrong = await FinishedAsync(provider, wrongJob!.Id);
            Check(wrong.Phase == "failed" && wrong.Note!.Contains("key it holds is not the one stored"), $"a wrong key on serve: {wrong.Note}");

            // ---- no key stored: refused before a job exists.
            var (noKeyJob, noKey) = await runner.StartAsync(4, "glm-flash", "agent-test");
            Check(noKeyJob == null && noKey != null && noKey.Contains("has no key"), $"no key: {noKey}");

            // ---- a host not on record: refused before a job exists, even with a 'head' of its own
            // in the block (an agent's head is not checked, so it must not vouch for the url).
            var (evilJob, evil) = await runner.StartAsync(2, "glm-flash", "agent-test");
            Check(evilJob == null && evil != null && evil.Contains("not a Lab machine on record"), $"a bad host was let through: {evil}");
            var (_, evilPresets) = await runner.PresetsAsync(2);
            Check(evilPresets != null && evilPresets.Contains("not a Lab machine on record"), $"a bad host on presets: {evilPresets}");
            var badSave = await controller.SaveTarget(new Model_Models_ServingTarget
            {
                Alias = "box-new", Kind = "agent", MachineId = 1, Enabled = true,
                ControlJson = "{\"url\":\"http://elsewhere.example:8790\"}"
            });
            Check(badSave is BadRequestObjectResult, "a new agent server on a host not on record was saved");
            var keySave = await controller.SaveTarget(new Model_Models_ServingTarget
            {
                Alias = "box-new", Kind = "agent", MachineId = 1, Enabled = true,
                ControlJson = $"{{\"url\":\"{url}\",\"key\":\"{AgentKey}\"}}"
            });
            Check(keySave is BadRequestObjectResult, "a key written into the control block was saved");

            // ---- the key routes: generate (shown once), status, a key made on the box, revoke.
            string Json(IActionResult r) => JsonSerializer.Serialize((r as OkObjectResult)?.Value, JsonSerializerOptions.Web);
            var generated = Json(await controller.SetServerKey(4, null));
            using (var g = JsonDocument.Parse(generated))
                Check(g.RootElement.GetProperty("configured").GetBoolean() &&
                      g.RootElement.GetProperty("key").GetString()!.StartsWith("jrms_"), $"generate: {generated}");
            Check(Json(await controller.GetServerKey(4)) == "{\"configured\":true}", "the key status does not say it is set (or says more)");
            Check(await controller.SetServerKey(4, new Controller_Models_ServingControl.ServerKeyRequest { Key = "short" }) is BadRequestObjectResult, "a short key was accepted");
            Check(Json(await controller.SetServerKey(4, new Controller_Models_ServingControl.ServerKeyRequest { Key = AgentKey })) == "{\"configured\":true}", "a key made on the box was not taken (or was echoed)");
            var (nowJob, nowError) = await runner.StartAsync(4, "glm-flash", "agent-test");
            Check(nowError == null && (await FinishedAsync(provider, nowJob!.Id)).Phase == "ready", $"the key set from the box does not reach the agent: {nowError}");
            var views = JsonSerializer.Serialize((await controller.GetTargets() as OkObjectResult)?.Value, JsonSerializerOptions.Web);
            Check(views.Contains("\"keySet\":true") && !views.Contains(AgentKey), "the server list does not say keySet (or carries the key)");
            Check(await controller.RevokeServerKey(4) is OkObjectResult && !await keys.IsSetAsync(4), "revoke left the key");
            Check(await controller.DeleteTarget(3) is OkObjectResult && !await keys.IsSetAsync(3), "deleting a server left its key");

            // ⛔ The key is nowhere a person or a log can read it.
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Jobs WHERE IFNULL(Note,'') LIKE @k OR IFNULL(LogTail,'') LIKE @k OR IFNULL(Step,'') LIKE @k",
                  new { k = $"%{AgentKey}%" }) == 0, "a job row carries the key");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM Models_Serving_Targets WHERE ControlJson LIKE @k", new { k = $"%{AgentKey}%" }) == 0, "a control block carries the key");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { file, file + "-wal", file + "-shm" })
                if (File.Exists(f)) File.Delete(f);
        }
        Console.WriteLine("PASS: agent driver - presets, held, a serve polled to ready and recorded, 409 busy, a wrong key, " +
                          "no key, a host not on record (a head in its own block does not vouch for it), key generate/set/revoke, the key never stored in a row");
    }
}
