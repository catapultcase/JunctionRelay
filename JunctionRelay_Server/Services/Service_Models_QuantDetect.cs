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
using System.Text.RegularExpressions;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — WHICH QUANTS A STORAGE FOLDER HOLDS, AND HOW BIG EACH IS.
    //
    // The catalog's quant list is DERIVED from these (Service_Models_StorageScan), never typed:
    // a hand-kept list drifted, went missing on a merge, and left benchmark rows with no size.
    //
    // THE QUANT LABEL - one rule, the same one the benchmark suites post (LLMSpeedTest quant_of):
    //   * GGUF: the tier token in the file name ('Q4_K_M', 'UD-Q2_K_XL', 'IQ2XXS'), no publisher.
    //     A folder may hold several tiers; each is sized from its own files. mmproj and draft /
    //     speculator files are not a tier.
    //   * Safetensors (FP8, NVFP4, EXL3, MLX, AWQ...): read from the checkpoint's own config -
    //     config.json quantization_config / MLX 'quantization', hf_quant_config.json - else the
    //     source repo's name. It carries its PUBLISHER ('NVFP4-Mia', 'MLX-4bit-Vontra',
    //     'NVFP4-nvidia') unless the publisher is the model's OWN org (the resolved Hugging Face
    //     id's owner: DeepSeek's FP8 of DeepSeek is 'FP8'). No list of vendors: the data decides.
    //   * No quantisation declared: BF16 when the config says bfloat16.
    //   * MTP: whether the WEIGHTS carry a multi-token-prediction head, read from them - the GGUF
    //     tensor table, the safetensors index or headers (tensor names with mtp / nextn) - never typed.
    //   * JR assigns a benchmark row's quant from the folder its sourceRepo names, so the suites
    //     need no copy of this rule.
    public static class Service_Models_QuantDetect
    {
        public record FolderQuant(string Quant, double SizeGb, bool? Mtp);

        private static readonly Regex Shard = new(@"-\d{5}-of-\d{5}$", RegexOptions.IgnoreCase);
        private static readonly Regex Tier = new(@"^(I?Q\d[A-Z0-9_]*|BF16|F16|F32)$", RegexOptions.IgnoreCase);
        private static readonly Regex NotATier = new(@"^(mmproj|mtp-|dspark-)|draft|speculator", RegexOptions.IgnoreCase);
        private static readonly Regex NameQuant = new(
            @"(EXL3-?\d(?:\.\d+)?bpw|MLX-\d+bit|NVFP4(?:-[A-Z]+)?|MXFP4|W4A16|FP8|AWQ|GPTQ|BF16)", RegexOptions.IgnoreCase);

        public static List<FolderQuant> Detect(DirectoryInfo dir, string? sourceRepo, string? modelHfId)
        {
            var files = Files(dir).ToList();

            var gguf = files.Where(f => f.Extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase)
                                        && !NotATier.IsMatch(f.Name)).ToList();
            if (gguf.Count > 0)
                return gguf.GroupBy(f => TierOf(Path.GetFileNameWithoutExtension(f.Name)))
                           .Where(g => g.Key != null)
                           .Select(g => new FolderQuant(g.Key!, Gb(g.Sum(f => f.Length)), g.Any(GgufHasMtp)))
                           .OrderBy(q => q.Quant).ToList();

            var weights = files.Where(f => f.Extension.Equals(".safetensors", StringComparison.OrdinalIgnoreCase)).ToList();
            if (weights.Count == 0) return new();
            var quant = FromConfig(files) ?? FromName(sourceRepo?.Split('/').Last() ?? dir.Name);
            if (quant == null) return new();
            var org = sourceRepo?.Contains('/') == true ? sourceRepo.Split('/')[0] : null;
            var own = modelHfId?.Contains('/') == true ? modelHfId.Split('/')[0] : null;
            if (quant != "BF16" && org != null && !string.Equals(org, own, StringComparison.OrdinalIgnoreCase))
                quant += "-" + Regex.Split(org, "[-_]")[0];
            return new() { new FolderQuant(quant, Gb(weights.Sum(f => f.Length)), SafetensorsHasMtp(files, weights)) };
        }

        // 'DeepSeek-V4-Flash-0731-UD-Q2_K_XL-00001-of-00003' -> 'UD-Q2_K_XL'. The LAST tier token wins,
        // so a model name never reads as one.
        public static string? TierOf(string stem)
        {
            var tokens = Shard.Replace(stem, "").Split('-');
            for (var i = tokens.Length - 1; i >= 0; i--)
                if (Tier.IsMatch(tokens[i]))
                    return (i > 0 && tokens[i - 1].Equals("UD", StringComparison.OrdinalIgnoreCase) ? "UD-" : "")
                           + tokens[i].ToUpperInvariant();
            return null;
        }

        private static bool IsMtpTensor(string name)
        {
            var n = name.ToLowerInvariant();
            return n.Contains("mtp") || n.Contains("nextn") || n.Contains("eh_proj");
        }

        // The tensor-name table from a GGUF header (LLMSpeedTest/gguf_caps.py, ported): only the header
        // is read. A split GGUF's first shard can declare no tensors, so every shard is asked.
        private static bool GgufHasMtp(FileInfo f)
        {
            try
            {
                using var s = new BufferedStream(f.OpenRead(), 1 << 20);
                using var r = new BinaryReader(s);
                if (new string(r.ReadChars(4)) != "GGUF") return false;
                r.ReadUInt32();
                var tensors = r.ReadUInt64();
                var kvs = r.ReadUInt64();
                string Str() { var n = r.ReadUInt64(); return System.Text.Encoding.UTF8.GetString(r.ReadBytes((int)n)); }
                void Skip(uint t)
                {
                    switch (t)
                    {
                        case 8: Str(); break;
                        case 9: var et = r.ReadUInt32(); var n = r.ReadUInt64(); for (ulong i = 0; i < n; i++) Skip(et); break;
                        case 0: case 1: case 7: r.ReadBytes(1); break;
                        case 2: case 3: r.ReadBytes(2); break;
                        case 4: case 5: case 6: r.ReadBytes(4); break;
                        default: r.ReadBytes(8); break;   // 10, 11, 12
                    }
                }
                for (ulong i = 0; i < kvs; i++) { Str(); Skip(r.ReadUInt32()); }
                for (ulong i = 0; i < tensors; i++)
                {
                    if (IsMtpTensor(Str())) return true;
                    var nd = r.ReadUInt32(); r.ReadBytes((int)(8 * nd + 4 + 8));
                }
                return false;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or UnauthorizedAccessException) { return false; }
        }

        // Safetensors: the index's weight_map names every tensor; without one, each file's own header.
        private static bool? SafetensorsHasMtp(List<FileInfo> files, List<FileInfo> weights)
        {
            var index = Json(files.FirstOrDefault(f => f.Name.EndsWith(".safetensors.index.json", StringComparison.OrdinalIgnoreCase)));
            if (index is { } ix && ix.TryGetProperty("weight_map", out var wm) && wm.ValueKind == JsonValueKind.Object)
                return wm.EnumerateObject().Any(p => IsMtpTensor(p.Name));
            foreach (var w in weights)
            {
                try
                {
                    using var fs = w.OpenRead();
                    var lenBytes = new byte[8];
                    if (fs.Read(lenBytes, 0, 8) != 8) continue;
                    var len = BitConverter.ToInt64(lenBytes, 0);
                    if (len <= 0 || len > 100_000_000) continue;
                    var buf = new byte[len];
                    fs.ReadExactly(buf);
                    using var doc = JsonDocument.Parse(buf);
                    if (doc.RootElement.EnumerateObject().Any(p => IsMtpTensor(p.Name))) return true;
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
            }
            return false;
        }

        private static string? FromConfig(List<FileInfo> files)
        {
            var cfg = Json(files.FirstOrDefault(f => f.Name == "config.json"));
            if (cfg is { } c)
            {
                if (c.TryGetProperty("quantization_config", out var qc) && qc.ValueKind == JsonValueKind.Object)
                {
                    var method = Str(qc, "quant_method")?.ToLowerInvariant();
                    switch (method)
                    {
                        case "fp8": return "FP8";
                        case "mxfp4": return "MXFP4";
                        case "awq": return "AWQ";
                        case "gptq": return "GPTQ";
                        case "exl3":
                            return qc.TryGetProperty("bits", out var b) && b.TryGetDouble(out var bits)
                                ? $"EXL3-{bits:0.##}bpw" : "EXL3";
                        case "modelopt":
                            var algo = Str(qc, "quant_algo")?.ToUpperInvariant();
                            if (algo != null && algo.Contains("NVFP4")) return "NVFP4";
                            if (algo != null && algo.Contains("FP8")) return "FP8";
                            break;
                    }
                }
                if (c.TryGetProperty("quantization", out var mq) && mq.ValueKind == JsonValueKind.Object
                    && mq.TryGetProperty("bits", out var mb) && mb.TryGetInt32(out var mbits))
                    return $"MLX-{mbits}bit";
            }
            var hq = Json(files.FirstOrDefault(f => f.Name == "hf_quant_config.json"));
            if (hq is { } h && h.TryGetProperty("quantization", out var hqq) && Str(hqq, "quant_algo")?.ToUpperInvariant() is { } ha)
            {
                if (ha.Contains("NVFP4")) return "NVFP4";
                if (ha.Contains("FP8")) return "FP8";
            }
            if (cfg is { } c2 && (Str(c2, "torch_dtype") ?? Str(c2, "dtype")) is { } dt
                && dt.Equals("bfloat16", StringComparison.OrdinalIgnoreCase) && !c2.TryGetProperty("quantization_config", out _))
                return "BF16";
            return null;
        }

        private static string? FromName(string name)
        {
            var m = NameQuant.Match(name);
            return m.Success ? Regex.Replace(m.Groups[1].Value, "^EXL3-?", "EXL3-", RegexOptions.IgnoreCase).ToUpperInvariant()
                                    .Replace("BPW", "bpw").Replace("BIT", "bit") : null;
        }

        private static IEnumerable<FileInfo> Files(DirectoryInfo dir)
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4,
                                                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            return dir.EnumerateFiles("*", opts).Where(f => !f.FullName.Contains("/.git/") && !f.FullName.Contains("/.cache/"));
        }

        private static JsonElement? Json(FileInfo? f)
        {
            if (f == null || f.Length > 1_000_000) return null;
            try { return JsonDocument.Parse(File.ReadAllText(f.FullName)).RootElement.Clone(); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static double Gb(long bytes) => Math.Round(bytes / 1e9, 2);
    }
}
