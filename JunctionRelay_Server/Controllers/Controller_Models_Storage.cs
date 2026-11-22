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
    // Models module (MODELS) — storage locations, their measured folders, and the refresh.
    [ApiController]
    [Route("api/models/storage")]
    public class Controller_Models_Storage : ControllerBase
    {
        private readonly Service_Database_Manager_Models_Storage _storage;
        private readonly Service_Database_Manager_Models_Catalog _catalog;
        private readonly Service_Models_StorageScan _scan;

        public Controller_Models_Storage(Service_Database_Manager_Models_Storage storage,
                                         Service_Database_Manager_Models_Catalog catalog,
                                         Service_Models_StorageScan scan)
        {
            _storage = storage;
            _catalog = catalog;
            _scan = scan;
        }

        public class FolderAssignment
        {
            // A catalog id, or null for 'not a model'.
            public int? ModelId { get; set; }
            // false hands the folder back to name matching at the next refresh.
            public bool Assigned { get; set; } = true;
        }

        [HttpGet("locations")]
        public async Task<IActionResult> GetLocations()
        {
            try
            {
                return Ok(await _storage.GetLocationsAsync());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error fetching storage locations: {ex.Message}");
            }
        }

        [HttpPost("locations")]
        public async Task<IActionResult> CreateLocation([FromBody] Model_Models_StorageLocation location)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(location.Name)) return BadRequest("Name is required.");
                if (string.IsNullOrWhiteSpace(location.Path)) return BadRequest("Path is required.");
                location.Name = location.Name.Trim();
                location.Path = location.Path.Trim();
                var id = await _storage.CreateLocationAsync(location);
                return Ok(await _storage.GetLocationAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error creating storage location: {ex.Message}");
            }
        }

        [HttpPut("locations/{id}")]
        public async Task<IActionResult> UpdateLocation(int id, [FromBody] Model_Models_StorageLocation location)
        {
            try
            {
                if (await _storage.GetLocationAsync(id) == null) return NotFound($"No storage location with id {id}.");
                if (string.IsNullOrWhiteSpace(location.Name)) return BadRequest("Name is required.");
                if (string.IsNullOrWhiteSpace(location.Path)) return BadRequest("Path is required.");
                location.Id = id;
                location.Name = location.Name.Trim();
                location.Path = location.Path.Trim();
                await _storage.UpdateLocationAsync(location);
                return Ok(await _storage.GetLocationAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error updating storage location: {ex.Message}");
            }
        }

        [HttpDelete("locations/{id}")]
        public async Task<IActionResult> DeleteLocation(int id)
        {
            try
            {
                if (!await _storage.DeleteLocationAsync(id)) return NotFound($"No storage location with id {id}.");
                return Ok(new { deleted = true });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error deleting storage location: {ex.Message}");
            }
        }

        [HttpGet("folders")]
        public async Task<IActionResult> GetFolders()
        {
            try
            {
                return Ok(await _storage.GetFoldersAsync());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error fetching storage folders: {ex.Message}");
            }
        }

        [HttpPut("folders/{id}")]
        public async Task<IActionResult> AssignFolder(int id, [FromBody] FolderAssignment body)
        {
            try
            {
                if (await _storage.GetFolderAsync(id) == null) return NotFound($"No storage folder with id {id}.");
                if (body.ModelId.HasValue && await _catalog.GetByIdAsync(body.ModelId.Value) == null)
                    return BadRequest($"No catalog entry with id {body.ModelId}.");
                await _storage.AssignFolderAsync(id, body.Assigned ? body.ModelId : null, body.Assigned);
                return Ok(await _storage.GetFolderAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error assigning storage folder: {ex.Message}");
            }
        }

        public class SourceRequest
        {
            // 'owner/repo' or a huggingface.co URL; null/'' clears it (detection applies again).
            public string? SourceRepo { get; set; }
        }

        public class SupersededRequest
        {
            // The build that replaced this one (a folder name, usually); null/'' clears it.
            public string? SupersededBy { get; set; }
        }

        // Which build replaced this folder's build. Kept across refreshes.
        [HttpPut("folders/{id}/superseded")]
        public async Task<IActionResult> SetFolderSuperseded(int id, [FromBody] SupersededRequest body)
        {
            try
            {
                if (await _storage.GetFolderAsync(id) == null) return NotFound($"No storage folder with id {id}.");
                await _storage.SetFolderSupersededAsync(id, body.SupersededBy);
                return Ok(await _storage.GetFolderAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error setting folder superseded-by: {ex.Message}");
            }
        }

        // Where a folder came from on Hugging Face. The next refresh resolves it.
        [HttpPut("folders/{id}/source")]
        public async Task<IActionResult> SetFolderSource(int id, [FromBody] SourceRequest body)
        {
            try
            {
                if (await _storage.GetFolderAsync(id) == null) return NotFound($"No storage folder with id {id}.");
                var repo = string.IsNullOrWhiteSpace(body.SourceRepo) ? null : Service_Models_HfResolver.NormalizeRepo(body.SourceRepo);
                if (!string.IsNullOrWhiteSpace(body.SourceRepo) && repo == null)
                    return BadRequest("A Hugging Face repo id looks like owner/repo (or paste its huggingface.co link).");
                await _storage.SetFolderSourceAsync(id, repo);
                return Ok(await _storage.GetFolderAsync(id));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error setting folder source: {ex.Message}");
            }
        }

        // Start the catalog over from storage: every entry is deleted (its HF id stays on the
        // rows that point at it), then a refresh re-creates entries from the folders and
        // re-links those rows. apply=false (default) only reports what would happen.
        [HttpPost("rebuild-catalog")]
        public async Task<IActionResult> RebuildCatalog([FromQuery] bool apply = false)
        {
            try
            {
                return Ok(await _scan.RebuildCatalogAsync(apply));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error rebuilding catalog: {ex.Message}");
            }
        }

        public class NewModelRequest
        {
            // Defaults to the folder's name, lower-cased.
            public string? Name { get; set; }
        }

        // The only way a model enters the catalog: from a measured folder.
        [HttpPost("folders/{id}/model")]
        public async Task<IActionResult> CreateModelFromFolder(int id, [FromBody] NewModelRequest body)
        {
            try
            {
                var (entry, error) = await _scan.CreateModelFromFolderAsync(id, body.Name);
                if (error != null) return BadRequest(error);
                return Ok(entry);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error creating model from folder: {ex.Message}");
            }
        }

        // Re-measures every location (or ?locationId=), keeping manual assignments.
        [HttpPost("refresh")]
        public async Task<IActionResult> Refresh([FromQuery] int? locationId = null)
        {
            try
            {
                return Ok(await _scan.RefreshAsync(locationId));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_STORAGE] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error refreshing storage: {ex.Message}");
            }
        }
    }
}
