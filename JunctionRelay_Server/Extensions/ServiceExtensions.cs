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

namespace JunctionRelayServer.Extensions
{
    public static class ServiceExtensions
    {
        public static Model_ServiceResponse ToResponse(this Model_Service model)
        {
            return new Model_ServiceResponse
            {
                Id = model.Id,
                Name = model.Name,
                Description = model.Description,
                Type = model.Type,
                Status = model.Status,
                UniqueIdentifier = model.UniqueIdentifier,
                COMPort = model.COMPort,
                ServiceModel = model.ServiceModel,
                ServiceManufacturer = model.ServiceManufacturer,
                FirmwareVersion = model.FirmwareVersion,
                MCU = model.MCU,
                WirelessConnectivity = model.WirelessConnectivity,
                URL = model.URL,
                IsGateway = model.IsGateway,
                GatewayId = model.GatewayId,
                IsJunctionRelayService = model.IsJunctionRelayService,
                LastUpdated = model.LastUpdated,
                LastPolled = model.LastPolled,
                PollRate = model.PollRate,
                SendRate = model.SendRate,
                AccessToken = !string.IsNullOrEmpty(model.AccessToken) ? "********" : null,
                ExternalAccessToken = model.ExternalAccessToken,
                HasAccessToken = !string.IsNullOrEmpty(model.AccessToken),
                HomeAssistantSharedJunctions = model.HomeAssistantSharedJunctions,
                MQTTBrokerAddress = model.MQTTBrokerAddress,
                MQTTBrokerPort = model.MQTTBrokerPort,
                MQTTUsername = model.MQTTUsername,
                GrafanaSharedMetrics = model.GrafanaSharedMetrics,
                Sensors = model.Sensors,
                Peers = model.Peers,
            };
        }

        public static IEnumerable<Model_ServiceResponse> ToResponseList(this IEnumerable<Model_Service> models)
        {
            return models.Select(m => m.ToResponse());
        }
    }
}
