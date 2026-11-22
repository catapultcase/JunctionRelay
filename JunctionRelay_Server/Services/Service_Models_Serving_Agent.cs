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
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — one call to a MODEL SERVER AGENT, over HTTP with that server's key
    // (ModelServerAgent/CONTRACT.md, v1). The runner and the catalog use this; nothing here decides
    // anything, it only speaks the contract and turns its answers into sentences a person can act on.
    //
    // ⛔ The key goes into the Authorization header and nowhere else: never into a message, a log
    // line or an exception. The agent's own words (its 'error', a control script's 'output') are
    // passed through, trimmed.
    public sealed class Service_Models_Serving_Agent
    {
        public const int ContractVersion = 1;

        // One client for every agent: requests carry their own key and their own deadline.
        private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

        private readonly Uri _root;
        private readonly string _key;

        public Service_Models_Serving_Agent(string url, string key)
        {
            _root = new Uri(url.Trim().TrimEnd('/') + "/");
            _key = key;
        }

        public string Url => _root.GetLeftPart(UriPartial.Authority);

        // A refusal or an unreachable agent, with the status the agent answered (0 = no answer).
        public sealed class AgentException : Exception
        {
            public int Status { get; }
            public JsonElement? Body { get; }
            public AgentException(int status, string message, JsonElement? body = null) : base(message)
            {
                Status = status;
                Body = body;
            }
        }

        // ---------------------------------------------------------------- the contract's reads

        // Who answers, and whether its contract is one JR speaks. Called before any operation.
        public async Task CheckAsync(CancellationToken ct)
        {
            var agent = await GetAsync("v1/agent", TimeSpan.FromSeconds(15), ct);
            var contract = agent.TryGetProperty("contract", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : 0;
            if (contract != ContractVersion)
                throw new AgentException(200, $"the agent at {Url} speaks contract {contract}; this server speaks contract {ContractVersion}.");
        }

        public Task<JsonElement> StatusAsync(CancellationToken ct) => GetAsync("v1/status", TimeSpan.FromSeconds(45), ct);

        public async Task<JsonElement> PresetsAsync(CancellationToken ct) =>
            Array(await GetAsync("v1/presets", TimeSpan.FromSeconds(45), ct), "presets");

        public async Task<JsonElement> HeldAsync(CancellationToken ct) =>
            Array(await GetAsync("v1/held", TimeSpan.FromSeconds(150), ct), "held");

        // The job, or null when the agent no longer knows it (it restarted: its jobs live in memory).
        public async Task<JsonElement?> JobAsync(string id, CancellationToken ct)
        {
            try { return Object(await GetAsync($"v1/jobs/{Uri.EscapeDataString(id)}", TimeSpan.FromSeconds(30), ct), "job"); }
            catch (AgentException ex) when (ex.Status == 404 && ex.Body.HasValue) { return null; }
        }

        // The running job and the recent ones, newest first.
        public async Task<(JsonElement? Active, List<JsonElement> Recent)> JobsAsync(CancellationToken ct)
        {
            var r = await GetAsync("v1/jobs", TimeSpan.FromSeconds(30), ct);
            JsonElement? active = r.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.Object ? a : null;
            var recent = r.TryGetProperty("jobs", out var j) && j.ValueKind == JsonValueKind.Array ? j.EnumerateArray().ToList() : new List<JsonElement>();
            return (active, recent);
        }

        // ---------------------------------------------------------------- operations

        // serve | restart | rollback | stage | stop: 202 with the job, which JR then polls.
        public async Task<JsonElement> StartAsync(string action, string? preset, int timeoutS, CancellationToken ct)
        {
            var body = new Dictionary<string, object>();
            if (action is "serve" or "restart" or "stage") body["preset"] = preset ?? "";
            if (timeoutS > 0) body["timeout_s"] = timeoutS;
            return Object(await SendAsync(HttpMethod.Post, $"v1/{action}", JsonSerializer.Serialize(body), TimeSpan.FromSeconds(90), ct), "job");
        }

        // Frees the agent's slot; the box's own work goes on (CONTRACT.md, Jobs).
        public Task CancelAsync(string id, CancellationToken ct) =>
            SendAsync(HttpMethod.Post, $"v1/jobs/{Uri.EscapeDataString(id)}/cancel", "{}", TimeSpan.FromSeconds(15), ct);

        // ---------------------------------------------------------------- the wire

        private Task<JsonElement> GetAsync(string path, TimeSpan timeout, CancellationToken ct) =>
            SendAsync(HttpMethod.Get, path, null, timeout, ct);

        private async Task<JsonElement> SendAsync(HttpMethod method, string path, string? json, TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var request = new HttpRequestMessage(method, new Uri(_root, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            HttpResponseMessage response;
            try { response = await Http.SendAsync(request, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AgentException(0, $"the agent at {Url} did not answer {method} /{path} in {timeout.TotalSeconds:0}s.");
            }
            catch (HttpRequestException ex)
            {
                throw new AgentException(0, $"the agent at {Url} could not be reached: {ex.Message}");
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                JsonElement? body = null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    try { using var doc = JsonDocument.Parse(text); body = doc.RootElement.Clone(); }
                    catch (JsonException) { }
                }
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    if (body is not { ValueKind: JsonValueKind.Object })
                        throw new AgentException(status, $"the agent at {Url} answered {method} /{path} with something that is not a JSON object.");
                    return body.Value;
                }
                throw new AgentException(status, Refusal(status, body), body);
            }
        }

        // The contract's error codes, as a sentence. An empty 404 is the agent's answer to a missing
        // or wrong key (it cannot be told from "nothing is there"), so it says both.
        private string Refusal(int status, JsonElement? body)
        {
            var error = Str(body, "error");
            var output = Str(body, "output");
            var words = Trim(string.Join(" - ", new[] { error, output }.Where(s => !string.IsNullOrWhiteSpace(s))));
            return status switch
            {
                404 when body == null => $"the agent at {Url} answered 404: the model server key it holds is not the one stored here " +
                                         "(or no agent listens there). Generate a key in the Model servers dialog and put it on the agent.",
                404 => $"the agent at {Url} answered 404: {words}",
                409 => $"the model server's agent is busy: {words}",
                422 => $"the agent refused the request: {words}",
                400 => $"the agent refused the request as malformed: {words}",
                502 => $"the box's control script failed: {words}",
                504 => $"the box's control script did not answer in time: {words}",
                _ => $"the agent at {Url} answered {status}{(words.Length > 0 ? $": {words}" : ".")}"
            };
        }

        private static JsonElement Array(JsonElement root, string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v : throw new AgentException(200, $"the agent's answer has no '{name}' list.");

        private static JsonElement Object(JsonElement root, string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
                ? v : throw new AgentException(200, $"the agent's answer has no '{name}'.");

        public static string? Str(JsonElement? r, string name) =>
            r is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        public static string Trim(string? s) =>
            string.IsNullOrWhiteSpace(s) ? "" : (s.Length > 300 ? s[..300] + "…" : s).Trim();
    }
}
