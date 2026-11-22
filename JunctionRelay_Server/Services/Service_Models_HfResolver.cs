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

using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — which MODEL a Hugging Face repo holds.
    //
    // A quant repo carries 'base_model:quantized:<parent>'. ⚠️ Uploaders also put that tag on
    // fine-tunes and pruned models ('...-Uncensored-GGUF', '...-REAP-256-duo-GGUF' tagged as a
    // quant of the base), which filed them under the base model. So the link is followed
    // ONLY when the two repos name the same model once format words are stripped
    // (Qwen3.8-27B-GGUF -> Qwen3.8-27B: yes; Qwen3.8-27B-Uncensored-GGUF -> Qwen3.8-27B: no).
    //
    // Where it stops, the model's id is the clean 'owner/<name without format words>' repo
    // when that exists ('orcarouter/GLM-5.3-Flash-Uncensored' for its -GGUF, -FP8 and -NVFP4
    // builds alike), else the repo itself. A folder this gets wrong is fixed by hand (Holds).
    //
    // Public metadata API. Gated repos answer 401 without a token: set HF_TOKEN in the
    // server's environment (a read token) to resolve them.
    public class Service_Models_HfResolver
    {
        // Architecture, ContextLength and Category come from the model repo's config.json and pipeline
        // tag. A refresh only ever fills a BLANK catalog field with them, so a hand edit wins.
        public record Resolution(string? HfId, double? ParamsB, string? ReleaseDate, string? Error,
                                 string? Architecture = null, int? ContextLength = null, string? Category = null);

        private const int MaxHops = 6;
        private readonly IHttpClientFactory _http;

        public Service_Models_HfResolver(IHttpClientFactory http) { _http = http; }

        // 'owner/repo', or a huggingface.co URL - anything else is not a repo id.
        public static string? NormalizeRepo(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = value.Trim();
            var at = v.IndexOf("huggingface.co/", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) v = v[(at + "huggingface.co/".Length)..];
            var parts = v.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            var repo = $"{parts[0]}/{parts[1]}";
            return repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;
        }

        // Words that name a FORMAT or a build of a model, never the model itself.
        private static readonly Regex FormatWord = new(
            @"^(gguf|ggml|safetensors|fp8|fp4|fp16|bf16|f16|f32|nvfp4|mxfp4|int4|int8|w\d+a\d+|awq|gptq|exl\d|" +
            @"mlx|\d+(\.\d+)?bpw|\d+bit|oq\d+\w*|mtp|tensorfold|tr\d|ud|i?q\d\w*|dynamic|quantized|high|highest)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 'Qwen3.8-Flash-Next-MLX-4bit-MTP' -> 'Qwen3.8-Flash-Next'.
        public static string StripFormat(string repoName) =>
            string.Join("-", repoName.Split('-', '_').Where(t => t.Length > 0 && !FormatWord.IsMatch(t)));

        public static string ModelKey(string repoOrName) =>
            new string(StripFormat(repoOrName.Split('/').Last()).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        private record RepoInfo(string Id, string? QuantizedParent, double? ParamsB, string? ReleaseDate, string? PipelineTag);

        // Hugging Face's pipeline tag -> the catalog's Category words. Text generation is left
        // blank on purpose: coding vs general is a judgement, not a tag.
        private static string? CategoryOf(string? pipelineTag) => pipelineTag switch
        {
            "text-to-speech" or "text-to-audio" or "automatic-speech-recognition" or "audio-to-audio"
                or "voice-activity-detection" => "Voice",
            "text-to-image" or "image-to-image" => "Image generation",
            "text-to-video" or "image-to-video" => "Video generation",
            _ => null,
        };

        // MoE, Hybrid or Dense, and the context window, from config.json. A multimodal config keeps the
        // language model under text_config / llm_config, so those are read too. Any miss is null.
        private static async Task<(string? Architecture, int? Context)> ReadConfigAsync(HttpClient client, string repo, CancellationToken ct)
        {
            try
            {
                var res = await client.GetAsync($"https://huggingface.co/{repo}/raw/main/config.json", ct);
                if (!res.IsSuccessStatusCode) return (null, null);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                var parts = new List<JsonElement> { doc.RootElement };
                foreach (var k in new[] { "text_config", "llm_config", "language_config" })
                    if (doc.RootElement.TryGetProperty(k, out var sub) && sub.ValueKind == JsonValueKind.Object) parts.Add(sub);

                int? Int(params string[] keys)
                {
                    foreach (var p in parts)
                        foreach (var k in keys)
                            if (p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0)
                                return n;
                    return null;
                }
                var experts = Int("num_experts", "n_routed_experts", "num_local_experts", "moe_num_experts");
                // Mamba / linear-attention layers mixed with attention (Nemotron-H, Qwen3-Next's Gated DeltaNet).
                var hybrid = parts.Any(p => p.EnumerateObject().Any(o =>
                    o.Name.StartsWith("mamba", StringComparison.OrdinalIgnoreCase) || o.Name.StartsWith("ssm_", StringComparison.OrdinalIgnoreCase)
                    || o.Name == "hybrid_override_pattern"
                    || (o.Name == "layer_types" && o.Value.ValueKind == JsonValueKind.Array
                        && o.Value.EnumerateArray().Any(t => t.GetString() is { } s && (s.Contains("linear") || s.Contains("mamba"))))));
                // Only a config that names a language model gets an architecture: an image or speech
                // model's config says nothing about experts either way.
                var isLm = Int("num_hidden_layers", "n_layer", "num_layers") != null && Int("vocab_size") != null;
                var arch = !isLm ? null : hybrid ? "Hybrid" : experts > 1 ? "MoE" : "Dense";
                var context = isLm ? Int("max_position_embeddings", "max_sequence_length", "seq_length") : null;
                return (arch, context);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return (null, null); }
        }

        private async Task<Resolution> DetailedAsync(HttpClient client, RepoInfo info, CancellationToken ct)
        {
            var (arch, context) = await ReadConfigAsync(client, info.Id, ct);
            return new Resolution(info.Id, info.ParamsB, info.ReleaseDate, null, arch, context, CategoryOf(info.PipelineTag));
        }

        private async Task<(RepoInfo? Info, int Status, string? Error)> GetAsync(HttpClient client, string repo, CancellationToken ct)
        {
            HttpResponseMessage res;
            try { res = await client.GetAsync($"https://huggingface.co/api/models/{repo}", ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return (null, 0, $"Hugging Face unreachable: {ex.Message}");
            }
            if (!res.IsSuccessStatusCode) return (null, (int)res.StatusCode, null);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? repo : repo;
            string? parent = null;
            if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                foreach (var t in tags.EnumerateArray())
                    if (t.GetString() is { } s && s.StartsWith("base_model:quantized:", StringComparison.Ordinal))
                    {
                        parent = s["base_model:quantized:".Length..];
                        break;
                    }
            double? paramsB = null;
            if (root.TryGetProperty("safetensors", out var st) && st.TryGetProperty("total", out var total)
                && total.TryGetInt64(out var n) && n > 0)
                paramsB = Math.Round(n / 1e9, n < 10e9 ? 1 : 0);
            var released = root.TryGetProperty("createdAt", out var c) && c.GetString() is { Length: >= 10 } cs ? cs[..10] : null;
            var pipeline = root.TryGetProperty("pipeline_tag", out var pt) ? pt.GetString() : null;
            return (new RepoInfo(id, parent, paramsB, released, pipeline), 200, null);
        }

        public async Task<Resolution> ResolveAsync(string sourceRepo, CancellationToken ct = default)
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            var token = Environment.GetEnvironmentVariable("HF_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

            var current = NormalizeRepo(sourceRepo);
            if (current == null) return new Resolution(null, null, null, $"'{sourceRepo}' is not a Hugging Face repo id (owner/repo).");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var hop = 0; hop < MaxHops && seen.Add(current); hop++)
            {
                var (info, status, error) = await GetAsync(client, current, ct);
                if (error != null) return new Resolution(null, null, null, error);
                if (info == null)
                    return new Resolution(null, null, null, status == 401
                        ? $"{current}: gated on Hugging Face (HTTP 401) - set HF_TOKEN on the server, or assign the folder by hand"
                        : status == 404
                            // The repo the folder came from is gone: our copy may be the last one.
                            ? $"{JunctionRelayServer.Models.Model_Models_StorageFolder.UpstreamRemovedPrefix} {current} is no longer on Hugging Face (HTTP 404) - this copy may be the last"
                            : $"{current}: not found on Hugging Face (HTTP {status})");

                // A quant of the same model: go up.
                if (info.QuantizedParent != null && ModelKey(info.QuantizedParent) == ModelKey(info.Id))
                {
                    current = info.QuantizedParent;
                    continue;
                }

                // The model itself, or a derivative tagged as a quant. Its id is the CLEAN
                // 'owner/<name without format words>', so every build of it (GGUF, FP8,
                // NVFP4...) shares one id - the real repo's details when that repo exists,
                // and the clean id regardless when the owner only published builds
                // (orcarouter/GLM-5.3-Flash-Uncensored has -GGUF, -FP8, -NVFP4, no base).
                var name = info.Id.Split('/').Last();
                var clean = StripFormat(name);
                if (clean.Length > 0 && !clean.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    var cleanId = $"{info.Id.Split('/')[0]}/{clean}";
                    var (cleanInfo, _, _) = await GetAsync(client, cleanId, ct);
                    return cleanInfo != null
                        ? await DetailedAsync(client, cleanInfo, ct)
                        : new Resolution(cleanId, info.ParamsB, info.ReleaseDate, null, Category: CategoryOf(info.PipelineTag));
                }
                return await DetailedAsync(client, info, ct);
            }
            return new Resolution(null, null, null, $"{sourceRepo}: more than {MaxHops} quantized hops - not resolved.");
        }
    }
}
