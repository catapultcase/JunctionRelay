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

import type { Device } from './entities';

/** Where a scanned device stands against the devices already registered. */
export type ScanStatus = "NEW_DEVICE" | "IP_IN_USE" | "DEVICE_EXISTS" | "NEEDS_RESYNC" | "CONFLICTING_RECORDS" | "ERROR";

/** One device found by a network or COM-port scan (GET /api/devices/scan, its stream, and the COM scan). */
export interface ScannedDevice {
    instance: string;
    ipAddress: string;            // a COM scan puts the port name here
    macAddress: string;
    status: ScanStatus;
    isJunctionRelayDevice: boolean;
    discoveryMethod: string;
    matchingDeviceCount: number;
    needsResync?: boolean;
    currentIpInDb?: string | null;
    // COM scans only
    baudRate?: number;
    portName?: string;
    type?: string;
    deviceModel?: string | null;
    firmwareVersion?: string | null;
    customFirmware?: unknown;
    error?: string;
}


/** A row of the devices table: a registered device, or a device a scan found. */
export type DeviceRow = Device | ScannedDevice;

export const isScannedDevice = (row: DeviceRow): row is ScannedDevice => 'instance' in row;

/** How the devices page lays devices out. */
export type ViewMode = 'table' | 'standard' | 'mini';

/** A device with the devices nested under it (a gateway's peers), for the tree the devices page draws. */
export interface HierarchicalDevice {
    device: Device;
    children: HierarchicalDevice[];
    level: number;
}

/** A stored view mode, or 'table' when it is missing or not one. */
export const toViewMode = (value: string | null): ViewMode => value === 'standard' || value === 'mini' ? value : 'table';

/** True when a parsed scan-stream message is a device (not a status line). */
export const isScanStreamDevice = (data: unknown): data is ScannedDevice =>
    typeof data === 'object' && data !== null && 'status' in data && 'ipAddress' in data && typeof data.ipAddress === 'string';
