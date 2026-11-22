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
    // Models module (MODELS) - the speed bands the pages colour by (Service_Models_Bands).
    [ApiController]
    [Route("api/models/bands")]
    public class Controller_Models_Bands : ControllerBase
    {
        private readonly IService_Settings _settings;

        public Controller_Models_Bands(IService_Settings settings)
        {
            _settings = settings;
        }

        [HttpGet]
        public async Task<IActionResult> Get() => Ok(await Service_Models_Bands.LoadAsync(_settings));

        [HttpPut]
        public async Task<IActionResult> Save([FromBody] Model_Models_Bands bands)
        {
            var why = Service_Models_Bands.Validate(bands);
            if (why != null) return BadRequest(why);
            await Service_Models_Bands.SaveAsync(_settings, bands);
            return Ok(bands);
        }
    }
}
