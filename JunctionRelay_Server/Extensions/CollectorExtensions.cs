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
using JunctionRelayServer.Utils;
using System.Collections.Generic;
using System.Linq;

namespace JunctionRelayServer.Extensions
{
    public static class CollectorExtensions
    {
        public static Model_CollectorResponse ToResponse(this Model_Collector model)
        {
            var hasAccessToken = !string.IsNullOrEmpty(model.AccessToken);
            var accessTokenStatus = CollectorAccessTokenHelper.GetAccessTokenStatus(
                model.CollectorType,
                hasAccessToken
            );

            return new Model_CollectorResponse
            {
                Id = model.Id,
                Name = model.Name,
                CollectorType = model.CollectorType,
                Status = model.Status,
                SecurityStatus = model.SecurityStatus,
                Description = model.Description,
                URL = model.URL,
                ExternalAccessToken = model.ExternalAccessToken,
                PollRate = model.PollRate,
                SendRate = model.SendRate,
                ServiceId = model.ServiceId,
                AccessToken = hasAccessToken ? "********" : null,
                AccessTokenStatus = accessTokenStatus,
                LastTested = model.LastTested,
                TestFrequency = model.TestFrequency,
                LastFetchErrorMessage = model.LastFetchErrorMessage
            };
        }

        public static IEnumerable<Model_CollectorResponse> ToResponseList(this IEnumerable<Model_Collector> models)
        {
            return models.Select(m => m.ToResponse());
        }
    }
}
