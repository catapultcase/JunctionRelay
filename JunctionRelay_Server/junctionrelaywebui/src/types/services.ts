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

import { Service } from './entities';

/** Updates one field of the service being edited on the configure page. */
export type ServiceFieldUpdate = <K extends keyof Service>(field: K, value: Service[K]) => void;

export type SnackbarSeverity = "success" | "error" | "info" | "warning";

/** The add-service form; posted to /api/services as a Service. */
export interface NewServiceForm {
    name: string;
    description: string;
    type: string;
    url: string;
    accessToken: string;
    externalAccessToken: boolean;
    mqttBrokerAddress: string;
    mqttBrokerPort: string;
    mqttUsername: string;
}

export type NewServiceTextField = Exclude<keyof NewServiceForm, 'externalAccessToken'>;

const NEW_SERVICE_TEXT_FIELDS: readonly NewServiceTextField[] =
    ['name', 'description', 'type', 'url', 'accessToken', 'mqttBrokerAddress', 'mqttBrokerPort', 'mqttUsername'];

export const isNewServiceTextField = (name: string): name is NewServiceTextField =>
    NEW_SERVICE_TEXT_FIELDS.some(field => field === name);

/** POST /api/services body: the service plus the password for an externally encrypted token. */
export type NewServiceRequest = Partial<Service> & { encryptionPassword?: string };
