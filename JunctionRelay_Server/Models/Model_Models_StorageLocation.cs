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

namespace JunctionRelayServer.Models
{
    // Models module (MODELS) — a named place weights live: 'Hot' -> /storage/hot/Models.
    // The Path is as THIS SERVER sees it (a container path when it runs in Docker);
    // mounting the share there is the user's job. A refresh lists the Path's top-level
    // folders and measures each one - the catalog's Location column is read from that,
    // never typed per model. Stays local: paths are storage topology.
    public class Model_Models_StorageLocation
    {
        public int Id { get; set; }

        // Short and filterable: 'Hot', 'Replaceable', 'Cold'.
        public string Name { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;

        public int SortOrder { get; set; }

        public string? Notes { get; set; }

        // The last refresh: when it ran, and why it could not read the Path (null = it could).
        // A failed refresh keeps the previous folders - an unmounted share is not an empty one.
        public DateTime? LastScannedAt { get; set; }
        public string? LastScanError { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    // One top-level folder of a location, as the last refresh found it.
    public class Model_Models_StorageFolder
    {
        public int Id { get; set; }

        public int LocationId { get; set; }

        // The folder's name under the location's Path: 'Qwen3.8-Flash-Next-FP8'.
        public string Folder { get; set; } = string.Empty;

        // MEASURED: the sum of the folder's file sizes at the last refresh.
        public long SizeBytes { get; set; }

        // The catalog entry this folder holds. A refresh matches it by name (the longest
        // catalog name the folder starts with, case and punctuation ignored) unless
        // Assigned is set: then the user chose it - a model, or null for 'not a model' -
        // and refreshes keep it.
        public int? ModelId { get; set; }
        public bool Assigned { get; set; }

        // Where the folder came from on Hugging Face ('unsloth/Qwen3.8-27B-GGUF'): typed in
        // JR, or detected - a one-line .hf-repo file, a clone's origin in .git/config, or an
        // HF cache folder name (models--owner--repo). Kept across refreshes.
        public string? SourceRepo { get; set; }

        // The build that replaced this one ('GLM-5.3-Flash-EXL3-4bpw-TensorFold'), typed by a
        // person or an agent; kept across refreshes. Null = not superseded.
        public string? SupersededBy { get; set; }

        // ⚠️ Upstream removed: the source repo is gone from Hugging Face (404), so this copy may
        // be the last. Derived from the last lookup, not stored.
        public bool UpstreamRemoved => HfError != null && HfError.StartsWith(UpstreamRemovedPrefix, StringComparison.Ordinal);
        public const string UpstreamRemovedPrefix = "Upstream removed:";

        // The model it resolves to (HF API: follow 'base_model:quantized' up), and why it
        // could not be resolved, if it could not.
        public string? HfId { get; set; }
        public string? HfError { get; set; }
        public DateTime? HfResolvedAt { get; set; }

        // DETECTED at each refresh (Service_Models_QuantDetect): the quants this folder holds and each
        // one's measured size, JSON [{"quant":"UD-Q2_K_XL","sizeGb":108.72}]. The catalog entry's quant
        // list is derived from its folders' lists.
        public string? QuantsJson { get; set; }

        public DateTime ScannedAt { get; set; }
    }
}
