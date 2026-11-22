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

using JunctionRelayServer.Models;
using JunctionRelayServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace JunctionRelayServer.Controllers
{
    // Models module (MODELS) — the weights catalog.
    [ApiController]
    [Route("api/models/catalog")]
    public class Controller_Models_Catalog : ControllerBase
    {
        private static readonly string[] ValidStatuses = { "active", "superseded" };

        private readonly Service_Database_Manager_Models_Catalog _catalogDb;

        public Controller_Models_Catalog(Service_Database_Manager_Models_Catalog catalogDb)
        {
            _catalogDb = catalogDb;
        }

        // Runs on is null (not stated) or an array of Lab machine ids - nothing else.
        private static bool IsMachineIdArray(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return true;
            try { System.Text.Json.JsonSerializer.Deserialize<int[]>(json); return true; }
            catch (System.Text.Json.JsonException) { return false; }
        }

        [HttpGet]
        public async Task<IActionResult> GetAll([FromQuery] bool includeRetired = true)
        {
            try
            {
                return Ok(await _catalogDb.GetAllAsync(includeRetired));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_CATALOG] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error fetching catalog: {ex.Message}");
            }
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetById(int id)
        {
            try
            {
                var entry = await _catalogDb.GetByIdAsync(id);
                if (entry == null) return NotFound($"No catalog entry with id {id}.");
                return Ok(entry);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_CATALOG] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error fetching catalog entry: {ex.Message}");
            }
        }

        // No POST: a model enters the catalog only from its folder in a storage location
        // (POST api/models/storage/folders/{id}/model).

        [HttpPut("{id}")]
        public async Task<IActionResult> Update(int id, [FromBody] Model_Models_CatalogEntry entry)
        {
            try
            {
                var existing = await _catalogDb.GetByIdAsync(id);
                if (existing == null) return NotFound($"No catalog entry with id {id}.");
                if (string.IsNullOrWhiteSpace(entry.Name))
                    return BadRequest("Name is required.");
                if (!string.IsNullOrWhiteSpace(entry.Status) && !ValidStatuses.Contains(entry.Status))
                    return BadRequest($"Status must be one of: {string.Join(", ", ValidStatuses)}.");
                if (entry.SupersededById == id)
                    return BadRequest("An entry cannot supersede itself.");
                if (!IsMachineIdArray(entry.RunsOnJson))
                    return BadRequest("RunsOnJson must be a JSON array of Lab machine ids, e.g. [3,7].");

                entry.Id = id;
                // The HF id is the identity: a body without one keeps it; a changed one
                // re-points every row that carries it.
                // A pasted page link (https://huggingface.co/Qwen/Qwen3.8-27B/tree/main) is stored as its owner/repo.
                if (!string.IsNullOrWhiteSpace(entry.HfId) && Service_Models_HfResolver.NormalizeRepo(entry.HfId) == null)
                    return BadRequest("Hugging Face: paste the model's page link (https://huggingface.co/owner/repo) or owner/repo.");
                entry.HfId = string.IsNullOrWhiteSpace(entry.HfId) ? existing.HfId : Service_Models_HfResolver.NormalizeRepo(entry.HfId);
                await _catalogDb.UpdateAsync(entry);
                await _catalogDb.RelinkAsync();
                return Ok(await _catalogDb.GetByIdAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_CATALOG] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error updating catalog entry: {ex.Message}");
            }
        }

        // Benchmarks keep the entry's HF id and re-attach when a model with it is back; its
        // serving rows, reference scores and fit verdicts are deleted with it (see DeleteAsync).
        [HttpDelete("{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            try
            {
                var existing = await _catalogDb.GetByIdAsync(id);
                if (existing == null) return NotFound($"No catalog entry with id {id}.");

                await _catalogDb.DeleteAsync(id);
                return Ok(new { deleted = true, hfId = existing.HfId });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_CATALOG] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error deleting catalog entry: {ex.Message}");
            }
        }
    }
}
