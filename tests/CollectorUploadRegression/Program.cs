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

using System.IO.Compression;
using JunctionRelayServer.Services.CollectorPlugins;
using JunctionRelayServer.Services.ElementPlugins;

// The repo test command passes a path argument; this regression does not need it.
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var root = Path.Combine(Path.GetTempPath(), "collector-upload-" + Guid.NewGuid().ToString("N"));
var pluginDir = Path.Combine(root, "collectors");
Directory.CreateDirectory(pluginDir);
try
{
    var bad = new[]
    {
        "../x", "../x.zip", "..\\x", "..\\x.zip", "/etc/x", "/etc/x.zip", "", "   ", null,
        "..%2Fx.zip", "%2e%2e%2fx.zip", "..%5Cx.zip", "%2e%2e/x.zip", "sub/x.zip", "C:\\x.zip", "C:x.zip",
        "..", ".zip", "x.zip\0.txt", "x\n.zip", "-x.zip", "plugin.exe", "CON.zip", new string('a', 200) + ".zip",
    };
    foreach (var name in bad)
    {
        Check(!Service_PluginUploadGuard.TryResolveUploadPath(pluginDir, name, out var path, out var error),
            $"bad name accepted: '{name}' -> '{path}'");
        Check(path == string.Empty && error.Length > 0, $"refusal of '{name}' left a path or no reason");
    }
    Check(Directory.GetFileSystemEntries(root).Length == 1 && Directory.GetFileSystemEntries(pluginDir).Length == 0,
        "a refused name wrote something");

    foreach (var name in new[] { "junctionrelay.system-time.zip", "my_plugin-1.2.0.ZIP", "my-plugin (1).zip" })
    {
        Check(Service_PluginUploadGuard.TryResolveUploadPath(pluginDir, name, out var path, out var error),
            $"valid name refused: '{name}' ({error})");
        Check(Path.GetFileName(path) == name && Path.GetDirectoryName(path) == Path.GetFullPath(pluginDir),
            $"valid name '{name}' did not land directly inside the plugin folder: {path}");
    }

    Check(!Service_PluginUploadGuard.IsDirectlyInside(pluginDir, Path.Combine(pluginDir, "..", "x.zip")), "parent path counted as inside");
    Check(!Service_PluginUploadGuard.IsDirectlyInside(pluginDir, pluginDir + "-evil" + Path.DirectorySeparatorChar + "x.zip"), "sibling prefix counted as inside");
    Check(!Service_PluginUploadGuard.IsDirectlyInside(pluginDir, Path.Combine(pluginDir, "sub", "x.zip")), "nested path counted as directly inside");

    // A normal plugin archive still installs into the plugin folder through the same path.
    Check(Service_PluginUploadGuard.TryResolveUploadPath(pluginDir, "junctionrelay.system-time.zip", out var dest, out _), "archive name refused");
    using (var zip = ZipFile.Open(dest, ZipArchiveMode.Create))
    {
        using var writer = new StreamWriter(zip.CreateEntry("junctionrelay.system-time/package.json").Open());
        writer.Write("{\"name\":\"junctionrelay.system-time\"}");
    }
    Service_PluginZipInstaller.ExtractPendingZips(pluginDir);
    Check(File.Exists(Path.Combine(pluginDir, "junctionrelay.system-time", "package.json")), "valid plugin archive did not install");
    Check(!File.Exists(dest), "installed archive was left behind");

    // Upload permission under the auth-mode policy.
    Check(Service_PluginUploadGuard.IsPluginAdmin("none", false, false), "open mode stopped allowing uploads");
    Check(!Service_PluginUploadGuard.IsPluginAdmin("local", false, false), "local mode allowed a non-admin");
    Check(!Service_PluginUploadGuard.IsPluginAdmin("local", false, true), "local mode accepted a non-local token");
    Check(Service_PluginUploadGuard.IsPluginAdmin("local", true, false), "local admin refused");
    Check(!Service_PluginUploadGuard.IsPluginAdmin("cloud", false, false), "cloud mode allowed an unvalidated caller");
    Check(Service_PluginUploadGuard.IsPluginAdmin("cloud", false, true), "cloud-validated admin refused");
    Check(Service_PluginUploadGuard.IsPluginAdmin("cloud", true, false), "cloud fallback local admin refused");
    Check(!Service_PluginUploadGuard.IsPluginAdmin("unexpected", false, true), "unknown mode was open");
}
finally
{
    Directory.Delete(root, recursive: true);
}

Console.WriteLine("PASS: traversal, absolute, empty and encoded upload names refused; plugin archive installs inside the plugin folder; upload needs a plugin admin");
