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

using JunctionRelayServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace JunctionRelayServer.Controllers
{
    // Models module (MODELS) — the dashboard's findings document.
    [ApiController]
    [Route("api/models/summary")]
    public class Controller_Models_Summary : ControllerBase
    {
        private readonly Service_Database_Manager_Models_Summary _summary;

        public Controller_Models_Summary(Service_Database_Manager_Models_Summary summary)
        {
            _summary = summary;
        }

        public class SummaryBody
        {
            public string Body { get; set; } = string.Empty;
        }

        [HttpGet]
        public async Task<IActionResult> Get()
        {
            try
            {
                return Ok(await _summary.GetAsync());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_SUMMARY] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error fetching summary: {ex.Message}");
            }
        }

        [HttpPut]
        public async Task<IActionResult> Save([FromBody] SummaryBody body)
        {
            try
            {
                await _summary.SaveAsync(body.Body ?? string.Empty, "web");
                return Ok(await _summary.GetAsync());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MODELS_SUMMARY] {Request.Method} {Request.Path} failed: {ex.Message}");
                return StatusCode(500, $"Error saving summary: {ex.Message}");
            }
        }
    }
}
