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

using System.Text.Json;
using JunctionRelayServer.Models;
using Microsoft.Extensions.DependencyInjection;

namespace JunctionRelayServer.Services
{
    // What the serving control and the true-up push are allowed to reach. Everything here is
    // SERVER-SIDE config: a caller of the MCP tools or the HTTP API can say which known box to
    // use, never what runs on it, which key opens it, or where an outbound request goes.
    //
    //   JR_SERVING_ALLOWED_HOSTS  comma-separated hosts (host or host:port) the server may send a
    //                             request to that changes something: a webhook poke, a llama-swap
    //                             warm-up, a model server agent that is not a Lab machine on record.
    //                             Empty = none. JR_SERVING_WEBHOOK_HOSTS, its old name, is still read.
    //   JR_SERVING_SCRIPT         DEPRECATED (tp-cluster): the swap script on a head (~/serving/swap.sh)
    //   JR_SERVING_SSH_KEY        DEPRECATED (tp-cluster): the private key for a head
    //
    // Integrations are never reached over SSH: delivery is a webhook or nothing (pull-only). A model
    // server is driven through its agent over HTTP with its own key (kind 'agent').
    public sealed record ServingPolicy(string? Script, string? KeyPath, IReadOnlyCollection<string> AllowedHosts)
    {
        public const string ScriptVar = "JR_SERVING_SCRIPT";
        public const string KeyVar = "JR_SERVING_SSH_KEY";
        public const string AllowedHostsVar = "JR_SERVING_ALLOWED_HOSTS";
        public const string LegacyAllowedHostsVar = "JR_SERVING_WEBHOOK_HOSTS";

        public static ServingPolicy FromEnvironment()
        {
            static string? Env(string name)
            {
                var v = Environment.GetEnvironmentVariable(name);
                return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            }
            var hosts = (Env(AllowedHostsVar) ?? Env(LegacyAllowedHostsVar) ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new ServingPolicy(Env(ScriptVar), Env(KeyVar), hosts);
        }
    }

    public static class Service_Models_Serving_Guard
    {
        // Fields that say WHAT runs or WHICH key is used. They come from server config only: a model
        // server's key is stored encrypted on its own (Service_Models_ServerKeys), never in a block
        // that the page and the tools read back.
        public static readonly string[] ServerOwnedFields = { "command", "script", "keyPath", "key", "token" };

        // Every host the server already knows: the heads and workers of the model servers on
        // record, and the hostnames and addresses of the Lab machines.
        public static HashSet<string> KnownHosts(IEnumerable<Model_Models_ServingTarget> targets,
                                                 IEnumerable<Model_Lab_Machine> machines)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string? spec)
            {
                var h = HostOf(spec);
                if (h != null) known.Add(h);
            }
            foreach (var t in targets)
            {
                // Only a tp-cluster's head and workers: they were checked against this list when the
                // row was saved. Another kind's block is not checked for them, so a 'head' written
                // into an agent's block would otherwise vouch for its own url.
                if (Model_Models_ServingTarget.NormalizeKind(t.Kind) != Model_Models_ServingTarget.ClusterKind) continue;
                var root = Parse(t.ControlJson);
                if (root == null) continue;
                Add(Str(root.Value, "head"));
                Add(Str(root.Value, "worker"));   // a block from before 'workers'
                if (root.Value.TryGetProperty("workers", out var workers) && workers.ValueKind == JsonValueKind.Array)
                    foreach (var w in workers.EnumerateArray())
                        if (w.ValueKind == JsonValueKind.String) Add(w.GetString());
            }
            foreach (var m in machines)
            {
                Add(m.Hostname);
                Add(m.IPAddress);
            }
            return known;
        }

        public static async Task<HashSet<string>> KnownHostsAsync(IServiceProvider services)
        {
            var targets = await services.GetRequiredService<Service_Database_Manager_Models_ServingTargets>().GetAllAsync();
            var machines = await services.GetRequiredService<Service_Database_Manager_Lab_Machines>().GetAllMachinesAsync();
            return KnownHosts(targets, machines);
        }

        // "user@host" -> "host"; null for an empty spec.
        public static string? HostOf(string? spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            var s = spec.Trim();
            var at = s.LastIndexOf('@');
            if (at >= 0) s = s[(at + 1)..];
            s = s.TrimEnd('.');
            return s.Length == 0 ? null : s;
        }

        public static string? SshHostProblem(string field, string? spec, ISet<string> knownHosts)
        {
            var host = HostOf(spec);
            if (host == null) return $"'{field}' is empty.";
            if (spec!.Any(char.IsWhiteSpace) || host.StartsWith('-'))
                return $"'{field}' is not a valid user@host.";
            return knownHosts.Contains(host)
                ? null
                : $"'{field}' host '{host}' is not a model server or a Lab machine on record - add the machine to the Lab inventory first.";
        }

        // An outbound POST/PUT target: http(s) only, and its host must be on the server's allow-list.
        public static string? UrlProblem(string field, string? url, ServingPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(url)) return $"'{field}' is empty.";
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host))
                return $"'{field}' must be an absolute http(s) URL.";
            if (!string.IsNullOrEmpty(uri.UserInfo)) return $"'{field}' cannot carry credentials.";
            var host = uri.IdnHost.TrimEnd('.');
            var hostPort = $"{host}:{uri.Port}";
            var allowed = policy.AllowedHosts.Any(h =>
                string.Equals(h.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(h, hostPort, StringComparison.OrdinalIgnoreCase));
            return allowed
                ? null
                : $"'{field}' host '{host}' is not on the server's allow-list ({ServingPolicy.AllowedHostsVar}).";
        }

        // A model server agent's URL: http(s), no credentials, no path beyond '/', and its host a Lab
        // machine (or model server head) on record, or on the allow-list. JR sends it the server's key,
        // so an unknown host is never reached.
        public static string? AgentUrlProblem(string field, string? url, ISet<string> knownHosts, ServingPolicy policy)
        {
            if (string.IsNullOrWhiteSpace(url)) return $"an agent model server needs '{field}' (http://host:port of its agent).";
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host))
                return $"'{field}' must be an absolute http(s) URL (http://host:port).";
            if (!string.IsNullOrEmpty(uri.UserInfo)) return $"'{field}' cannot carry credentials: the key is stored on its own.";
            if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return $"'{field}' is the agent's root (http://host:port), without a path.";
            var host = uri.IdnHost.TrimEnd('.');
            if (knownHosts.Contains(host)) return null;
            return UrlProblem(field, url, policy) == null
                ? null
                : $"'{field}' host '{host}' is not a Lab machine on record or on the server's allow-list " +
                  $"({ServingPolicy.AllowedHostsVar}) - add the machine to the Lab inventory first.";
        }

        // An integration's pokeJson, as a caller wrote it. storedUnchanged = the block is the row's own,
        // sent back as it is: a row written before command/keyPath were refused may still carry
        // them, and re-saving it is not a caller setting them. URLs are checked either way.
        public static string? PokeProblem(string? json, ServingPolicy policy, bool storedUnchanged = false)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            var root = Parse(json);
            if (root == null) return "pokeJson is not valid JSON.";
            if (root.Value.ValueKind != JsonValueKind.Object) return "pokeJson must be a JSON object.";
            var owned = storedUnchanged ? null : OwnedProblem(root.Value, "pokeJson");
            if (owned != null) return owned;

            var type = Str(root.Value, "type") ?? "none";
            switch (type)
            {
                case "none":
                    return null;
                case "ssh":
                    return "ssh delivery is gone: JunctionRelay reaches an integration only over HTTP. Use " +
                           "{\"type\":\"webhook\",\"url\":\"...\"} or {\"type\":\"none\"} (pull-only: the app re-reads on its own timer).";
                case "webhook":
                    if (string.IsNullOrWhiteSpace(Str(root.Value, "url"))) return "webhook poke needs 'url'.";
                    var method = Str(root.Value, "method");
                    if (method != null && !method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                        !method.Equals("PUT", StringComparison.OrdinalIgnoreCase))
                        return "webhook 'method' must be POST or PUT.";
                    return UrlProblem("url", Str(root.Value, "url"), policy);
                default:
                    return "poke type must be webhook or none.";
            }
        }

        // A target's controlJson, for the target's (final) kind. storedUnchanged as for PokeProblem.
        public static string? ControlProblem(string? json, string? kind, ISet<string> knownHosts, ServingPolicy policy, bool storedUnchanged = false)
        {
            if (string.IsNullOrWhiteSpace(json))
                return string.Equals(kind, Model_Models_ServingTarget.AgentKind, StringComparison.OrdinalIgnoreCase)
                    ? "an agent model server needs a control block: {\"url\":\"http://host:port\"}." : null;
            var root = Parse(json);
            if (root == null) return "controlJson is not valid JSON.";
            if (root.Value.ValueKind != JsonValueKind.Object) return "controlJson must be a JSON object.";
            var owned = storedUnchanged ? null : OwnedProblem(root.Value, "controlJson");
            if (owned != null) return owned;
            return HostsProblem(root.Value, kind, knownHosts, policy);
        }

        private static string? HostsProblem(JsonElement root, string? kind, ISet<string> knownHosts, ServingPolicy policy)
        {
            foreach (var field in new[] { "head", "worker" })
            {
                if (!root.TryGetProperty(field, out var v)) continue;
                if (v.ValueKind != JsonValueKind.String) return $"'{field}' must be a string (user@host).";
                var problem = SshHostProblem(field, v.GetString(), knownHosts);
                if (problem != null) return problem;
            }
            if (root.TryGetProperty("workers", out var workers))
            {
                if (workers.ValueKind != JsonValueKind.Array) return "'workers' must be an array of user@host strings.";
                foreach (var w in workers.EnumerateArray())
                {
                    if (w.ValueKind != JsonValueKind.String) return "'workers' must be an array of user@host strings.";
                    var problem = SshHostProblem("workers", w.GetString(), knownHosts);
                    if (problem != null) return problem;
                }
            }
            // An agent is sent the server's key and its operations: a known host only.
            if (string.Equals(kind, Model_Models_ServingTarget.AgentKind, StringComparison.OrdinalIgnoreCase))
            {
                if (root.TryGetProperty("url", out var u) && u.ValueKind != JsonValueKind.String) return "'url' must be a string (http://host:port).";
                return AgentUrlProblem("url", Str(root, "url"), knownHosts, policy);
            }
            // Only a llama-swap target is POSTed to (the warm-up); other kinds only publish baseUrl.
            if (string.Equals(kind, "llama-swap", StringComparison.OrdinalIgnoreCase) && root.TryGetProperty("baseUrl", out _))
                return UrlProblem("baseUrl", Str(root, "baseUrl"), policy);
            return null;
        }

        private static string? OwnedProblem(JsonElement root, string what)
        {
            var set = root.EnumerateObject()
                .Select(p => p.Name)
                .Where(n => ServerOwnedFields.Contains(n, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (set.Count == 0) return null;
            return $"{what} cannot set {string.Join(", ", set.Select(n => $"'{n}'"))}: what runs on a box and which key opens it " +
                   $"are never part of a block. Remove the field.";
        }

        private static JsonElement? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.Clone();
            }
            catch (JsonException) { return null; }
        }

        private static string? Str(JsonElement r, string name) =>
            r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
    }
}
