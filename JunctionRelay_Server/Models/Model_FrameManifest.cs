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

namespace JunctionRelay.Models
{
    /// <summary>
    /// Manifest for cloud backup containing references to all frame layouts
    /// </summary>
    public class FrameManifest
    {
        public string Version { get; set; } = "2.0";
        public DateTime Timestamp { get; set; }
        public string BackendId { get; set; } = "";
        public List<TemplateFrameLayoutReference> TemplateFrameLayouts { get; set; } = new();
        public List<UserFrameLayoutReference> UserFrameLayouts { get; set; } = new();
    }

    /// <summary>
    /// Reference to a frame downloaded from FrameXchange template library
    /// </summary>
    public class TemplateFrameLayoutReference
    {
        public int LocalFrameId { get; set; }
        public string FrameName { get; set; } = "";
        public string CloudTemplateId { get; set; } = "";  // UUID from Templates.Id
        public string CloudVariantId { get; set; } = "";   // UUID from TemplateVariants.Id
    }

    /// <summary>
    /// Reference to a user-created frame layout with cloud snapshot
    /// </summary>
    public class UserFrameLayoutReference
    {
        public int LocalFrameId { get; set; }
        public string FrameName { get; set; } = "";
        public string SnapshotId { get; set; } = "";  // UUID from TemplateMetadataVersions.Id
    }
}
