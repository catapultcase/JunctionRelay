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

using System;

namespace JunctionRelayServer.Models
{
    /// <summary>
    /// Stages for template version upload process
    /// </summary>
    public enum TemplateVersionUploadStage
    {
        Preparing = 1,
        HashingAssets = 2,
        CheckingCloud = 3,
        UploadingAssets = 4,
        SavingMetadata = 5,
        Complete = 6
    }

    /// <summary>
    /// Progress information for a template version upload operation
    /// </summary>
    public class Model_TemplateVersion_Upload_Progress
    {
        public int TemplateId { get; set; }
        public string TemplateName { get; set; } = string.Empty;
        public string OperationId { get; set; } = string.Empty;
        public TemplateVersionUploadStage Stage { get; set; }
        public string DetailMessage { get; set; } = string.Empty;
        public int ProgressPercentage { get; set; } // 0-100
        public DateTime Timestamp { get; set; }
        public bool IsComplete { get; set; }
        public bool HasError { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
