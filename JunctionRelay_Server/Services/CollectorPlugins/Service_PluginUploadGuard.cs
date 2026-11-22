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

using System.Text.RegularExpressions;

namespace JunctionRelayServer.Services.CollectorPlugins
{
    /// <summary>
    /// Guards collector plugin uploads: who may upload, and where the uploaded archive may be written.
    /// The client's file name is never used as given - it must already be a plain, safe base name,
    /// and the resolved full path must sit directly inside the plugin folder.
    /// This is also the shared safe file-name/path helper for every other upload or import that puts
    /// a client-supplied file name into a server path (OTA firmware, protocol and element plugins,
    /// FrameEngine library imports): use the overloads that take the allowed extensions.
    /// </summary>
    public static class Service_PluginUploadGuard
    {
        public const int MaxFileNameLength = 128;

        private static readonly string[] ZipOnly = { ".zip" };

        // Letters, digits, '.', '_', '-', space and parentheses (browser "name (1).zip"), starting with
        // a letter or digit. No separators, ':', '%' or control characters can match.
        private static readonly Regex SafeName = new(
            @"^[A-Za-z0-9][A-Za-z0-9._ ()-]*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // A percent-encoded byte such as %2e or %2F.
        private static readonly Regex PercentEncoded = new(
            @"%[0-9A-Fa-f]{2}",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>
        /// Accepts the client's file name only if it is already a safe base name for a ZIP archive.
        /// Anything with a path separator, '..', an encoded character, a drive or a stray character is refused.
        /// </summary>
        public static bool TryGetSafeFileName(string? clientName, out string safeName, out string error)
            => TryGetSafeFileName(clientName, ZipOnly, out safeName, out error);

        /// <summary>
        /// Accepts the client's file name only if it is already a safe base name ending in one of
        /// <paramref name="allowedExtensions"/> (for example ".zip" or ".bin").
        /// Anything with a path separator, '..', an encoded character, a drive or a stray character is refused.
        /// </summary>
        public static bool TryGetSafeFileName(string? clientName, IReadOnlyCollection<string> allowedExtensions,
            out string safeName, out string error)
        {
            safeName = string.Empty;

            if (!CheckPlainName(clientName, allowedExtensions, strict: true, out error))
                return false;

            safeName = clientName!;
            return true;
        }

        /// <summary>
        /// Resolves the path an uploaded archive is written to. Succeeds only for a safe base name
        /// whose full path lies directly inside <paramref name="pluginDir"/>.
        /// </summary>
        public static bool TryResolveUploadPath(string pluginDir, string? clientName, out string fullPath, out string error)
            => TryResolveUploadPath(pluginDir, clientName, ZipOnly, out fullPath, out error);

        /// <summary>
        /// Resolves the path an uploaded file is written to. Succeeds only for a safe base name ending in one of
        /// <paramref name="allowedExtensions"/> whose full path lies directly inside <paramref name="targetDir"/>.
        /// </summary>
        public static bool TryResolveUploadPath(string targetDir, string? clientName, IReadOnlyCollection<string> allowedExtensions,
            out string fullPath, out string error)
        {
            fullPath = string.Empty;

            if (string.IsNullOrWhiteSpace(targetDir))
            {
                error = "Target folder is not configured";
                return false;
            }

            if (!TryGetSafeFileName(clientName, allowedExtensions, out var safeName, out error))
                return false;

            var candidate = Path.GetFullPath(Path.Combine(Path.GetFullPath(targetDir), safeName));
            if (!IsDirectlyInside(targetDir, candidate))
            {
                error = "File name resolves outside the target folder";
                return false;
            }

            fullPath = candidate;
            return true;
        }

        /// <summary>
        /// Resolves a client-supplied reference to a file the server already stored in <paramref name="targetDir"/>
        /// (for example a layout ZIP in the FrameEngine downloads folder). The reference may be a plain file name,
        /// or a full path that lies directly inside <paramref name="targetDir"/> (as the server returns it).
        /// The name must end in one of <paramref name="allowedExtensions"/>. Separators, '.'/'..', a drive,
        /// percent-encoded bytes and control characters are refused, as is any path outside the folder.
        /// Other characters are allowed, because the server itself names these files after layout names.
        /// </summary>
        public static bool TryResolveStoredFilePath(string targetDir, string? clientPath, IReadOnlyCollection<string> allowedExtensions,
            out string fullPath, out string error)
        {
            fullPath = string.Empty;

            if (string.IsNullOrWhiteSpace(targetDir))
            {
                error = "Target folder is not configured";
                return false;
            }

            if (string.IsNullOrWhiteSpace(clientPath))
            {
                error = "File name is empty";
                return false;
            }

            var name = clientPath;
            if (Path.IsPathRooted(clientPath))
            {
                if (clientPath.Any(char.IsControl) || PercentEncoded.IsMatch(clientPath) ||
                    !IsDirectlyInside(targetDir, clientPath))
                {
                    error = "File path is outside the target folder";
                    return false;
                }
                name = Path.GetFileName(Path.GetFullPath(clientPath));
            }

            if (!CheckPlainName(name, allowedExtensions, strict: false, out error))
                return false;

            var candidate = Path.GetFullPath(Path.Combine(Path.GetFullPath(targetDir), name));
            if (!IsDirectlyInside(targetDir, candidate))
            {
                error = "File name resolves outside the target folder";
                return false;
            }

            fullPath = candidate;
            return true;
        }

        // Structural checks shared by every name. strict also limits the characters to SafeName and refuses
        // any '%' or '..'; the lenient form (for files the server named itself) refuses only what can change
        // the folder: separators, a drive, '.'/'..' as the whole name and percent-encoded bytes.
        private static bool CheckPlainName(string? name, IReadOnlyCollection<string> allowedExtensions, bool strict, out string error)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "File name is empty";
                return false;
            }

            if (name.Length > MaxFileNameLength)
            {
                error = $"File name is longer than {MaxFileNameLength} characters";
                return false;
            }

            var badPathCharacters = name.Contains('/') || name.Contains('\\') || name.Contains(':') ||
                name.Any(char.IsControl) || PercentEncoded.IsMatch(name) || name == "." || name == ".." ||
                (strict && (name.Contains("..") || name.Contains('%')));
            if (badPathCharacters)
            {
                error = "File name must be a plain file name without paths";
                return false;
            }

            var extension = allowedExtensions.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            if (extension == null)
            {
                error = allowedExtensions.Count == 1 && allowedExtensions.First().Equals(".zip", StringComparison.OrdinalIgnoreCase)
                    ? "File must be a ZIP package"
                    : $"File must be a {string.Join(" or ", allowedExtensions)} file";
                return false;
            }

            if (name.Length == extension.Length)
            {
                error = "File name has no name before the extension";
                return false;
            }

            if (strict && !SafeName.IsMatch(name))
            {
                error = "File name may only contain letters, digits, '.', '_', '-', spaces and parentheses";
                return false;
            }

            var stem = name.Split('.')[0].Trim();
            if (WindowsDeviceNames.Contains(stem))
            {
                error = "File name is reserved";
                return false;
            }

            // Belt and braces: the name must be its own base name on this platform.
            if (Path.GetFileName(name) != name || Path.IsPathRooted(name))
            {
                error = "File name must be a plain file name without paths";
                return false;
            }

            error = string.Empty;
            return true;
        }

        /// <summary>True when <paramref name="path"/> is a file directly inside <paramref name="directory"/>.</summary>
        public static bool IsDirectlyInside(string directory, string path)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var full = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(full);
            if (parent == null)
                return false;

            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            return string.Equals(Path.TrimEndingDirectorySeparator(parent), root, comparison)
                && Path.GetFileName(full).Length > 0;
        }

        /// <summary>
        /// Who may upload collector plugins under the auth-mode policy.
        /// "none": anyone, as for every other endpoint in open mode.
        /// "cloud": a token the Cloud API validated (the auth-mode handler marks it "cloud"), or an active local admin
        ///          (the fallback login issues a local token).
        /// "local" and anything else: an active local admin user signed in with a local token.
        /// Local users are all admins: setup creates the one admin account and is refused afterwards.
        /// </summary>
        public static bool IsPluginAdmin(string? authMode, bool isActiveLocalAdmin, bool isCloudValidated)
        {
            return authMode switch
            {
                "none" => true,
                "cloud" => isCloudValidated || isActiveLocalAdmin,
                _ => isActiveLocalAdmin,
            };
        }
    }
}
