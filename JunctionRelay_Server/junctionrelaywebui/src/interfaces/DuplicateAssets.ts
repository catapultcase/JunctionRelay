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

/**
 * TypeScript interfaces for duplicate asset detection and de-duplication.
 * Mirrors backend DTOs from Model_DuplicateAssets.cs
 */

export interface DuplicateAssetsReport {
    duplicateGroups: DuplicateGroup[];
    totalSpaceSavingsBytes: number;
    totalDuplicateFiles: number;
}

export interface DuplicateGroup {
    /** SHA256 hash of the file content */
    fileHash: string;

    /** Type of asset: "image", "video", or "rive" */
    assetType: 'image' | 'video' | 'rive';

    /** Canonical file to keep (oldest file by creation time) */
    canonicalFile: string;

    /** List of duplicate files (excluding the canonical) */
    duplicates: DuplicateFile[];

    /** Total space that can be saved by removing duplicates */
    spaceSavingsBytes: number;
}

export interface DuplicateFile {
    /** Filename (not including directory path) */
    filename: string;

    /** File size in bytes */
    sizeBytes: number;

    /** File creation date */
    createdDate: string;

    /** Number of FrameLayouts referencing this file */
    usageCount: number;
}

export interface DeduplicationRequest {
    /** Duplicate groups to process */
    duplicateGroups: DuplicateGroup[];
}

export interface DeduplicationResult {
    /** Number of duplicate files deleted */
    filesDeleted: number;

    /** Total disk space freed in bytes */
    spaceFreedBytes: number;

    /** Number of FrameLayouts updated with new references */
    layoutsUpdated: number;

    /** List of errors encountered (if any) */
    errors: string[];
}
