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
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Services;
using JunctionRelayServer.Services.CollectorPlugins;
using JunctionRelayServer.Services.ElementPlugins;
using JunctionRelayServer.Services.PayloadPlugins;
using JunctionRelayServer.Utils;

// Regression for audit L1: client upload/import file names must not escape their target folder.
// The repo test command passes a path argument; this regression does not need it.
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static IFormFile Upload(string? fileName, byte[] content) =>
    new FormFile(new MemoryStream(content), 0, content.Length, "file", fileName!);

static byte[] PluginZip(string folder)
{
    using var buffer = new MemoryStream();
    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
    {
        using var writer = new StreamWriter(zip.CreateEntry($"{folder}/package.json").Open());
        writer.Write($"{{\"name\":\"{folder}\"}}");
    }
    return buffer.ToArray();
}

static int StatusOf(IActionResult? result) => result switch
{
    ObjectResult o => o.StatusCode ?? 200,
    StatusCodeResult s => s.StatusCode,
    _ => throw new Exception($"unexpected result {result?.GetType().Name ?? "null"}"),
};

// Every file under root, relative, so a stray write anywhere shows up.
static string[] Files(string root) =>
    Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).OrderBy(f => f).ToArray();

// '../x', '..\x', '/etc/x', empty and encoded traversal, bare and with the site's extension so the
// extension check alone cannot be what refuses them.
static string?[] BadNames(string ext) => new string?[]
{
    "../x", "../x" + ext, "..\\x", "..\\x" + ext, "/etc/x", "/etc/x" + ext, "", "   ", null,
    "%2e%2e%2fx", "%2e%2e%2fx" + ext, "..%2Fx" + ext, "%2e%2e%5cx" + ext, "sub/x" + ext, "C:\\x" + ext, "..", ext,
};

var root = Path.Combine(Path.GetTempPath(), "upload-name-" + Guid.NewGuid().ToString("N"));
var dataDir = Path.Combine(root, "data");
Directory.CreateDirectory(dataDir);
try
{
    // ---- 1. OTA firmware upload: Service_Manager_OTA.UploadFirmware -> data/firmware ----
    var firmwareDir = Path.Combine(dataDir, "firmware");
    Directory.CreateDirectory(firmwareDir);
    using var db = new SqliteConnection("Data Source=:memory:");
    db.Open();
    db.Execute("CREATE TABLE Devices (Id INTEGER PRIMARY KEY, Name TEXT); CREATE TABLE Sensors (Id INTEGER PRIMARY KEY, DeviceId INTEGER);" +
               "INSERT INTO Devices (Id, Name) VALUES (1, 'board');");
    var devices = new Service_Database_Manager_Devices(db, null!, null!, null!, null!);
    var ota = new Service_Manager_OTA(null!, devices, null!, new DataDirectoryProvider(dataDir));
    var firmware = new byte[] { 0xE9, 1, 2, 3 };
    foreach (var name in BadNames(".bin"))
    {
        var result = await ota.UploadFirmware(1, Upload(name, firmware));
        Check(result.IsError && result.StatusCode == 400, $"OTA accepted firmware name '{name}' ({result.StatusCode} {result.Message})");
    }
    Check(Files(root).Length == 0, "a refused firmware name wrote a file: " + string.Join(", ", Files(root)));
    var okFirmware = await ota.UploadFirmware(1, Upload("junctionrelay_custom_v1.2.0.bin", firmware));
    Check(!okFirmware.IsError, $"valid firmware upload refused: {okFirmware.Message}");
    Check(File.ReadAllBytes(Path.Combine(firmwareDir, "junctionrelay_custom_v1.2.0.bin")).SequenceEqual(firmware),
        "valid firmware did not land in the firmware folder");
    Check((await ota.UploadFirmware(99, Upload("junctionrelay_custom_v1.2.0.bin", firmware))).StatusCode == 404, "unknown device no longer 404");
    File.Delete(Path.Combine(firmwareDir, "junctionrelay_custom_v1.2.0.bin"));

    // ---- 2. Protocol plugin install: Controller_Protocols.InstallProtocolPlugin -> plugin user folder ----
    var protocolsDir = Path.Combine(dataDir, "protocols");
    var payloads = new Service_PayloadPluginManager(null, protocolsDir, enabled: false);
    var protocols = new Controller_Protocols(new Service_PayloadMetadataRegistry(payloads), payloads);
    var protoZip = PluginZip("junctionrelay.test-protocol");
    foreach (var name in BadNames(".zip"))
        Check(StatusOf(await protocols.InstallProtocolPlugin(Upload(name, protoZip))) == 400, $"protocol install accepted '{name}'");
    Check(Files(root).Length == 0, "a refused protocol name wrote a file: " + string.Join(", ", Files(root)));
    Check(StatusOf(await protocols.InstallProtocolPlugin(Upload("junctionrelay.test-protocol.zip", protoZip))) == 200, "valid protocol install refused");
    Check(File.Exists(Path.Combine(protocolsDir, "junctionrelay.test-protocol", "package.json")), "valid protocol plugin did not install inside its folder");

    // ---- 3. Element plugin install: Controller_Elements.InstallElementPlugin -> elements folder ----
    var elementsDir = Path.Combine(dataDir, "elements");
    var elements = new Controller_Elements(new Service_ElementPluginRegistry(elementsDir, enabled: false));
    var elementZip = PluginZip("junctionrelay.test-element");
    var before = Files(root);
    foreach (var name in BadNames(".zip"))
        Check(StatusOf((await elements.InstallElementPlugin(Upload(name, elementZip))).Result) == 400, $"element install accepted '{name}'");
    Check(Files(root).SequenceEqual(before), "a refused element name wrote a file");
    Check(StatusOf((await elements.InstallElementPlugin(Upload("junctionrelay.test-element (1).zip", elementZip))).Result) == 200, "valid element install refused");
    Check(File.Exists(Path.Combine(elementsDir, "junctionrelay.test-element", "package.json")) &&
          !File.Exists(Path.Combine(elementsDir, "junctionrelay.test-element (1).zip")),
        "valid element plugin did not install inside its folder");

    // ---- 4. FrameEngine import-from-zip: Controller_FrameEngine_ImportExport.ImportFromZip reads data/frameengine/downloads ----
    // Planted ZIPs outside the downloads folder: a traversal that reached them would read them (404/500), not 400.
    var frameDir = Path.Combine(dataDir, "frameengine");
    var downloadsDir = Path.Combine(frameDir, "downloads");
    Directory.CreateDirectory(downloadsDir);
    File.WriteAllBytes(Path.Combine(frameDir, "x.zip"), PluginZip("outside"));
    File.WriteAllBytes(Path.Combine(frameDir, "x"), PluginZip("outside"));
    var importer = new Controller_FrameEngine_ImportExport(null!, null!, null!, new DatabasePathProvider(Path.Combine(dataDir, "app.db")), null!);
    before = Files(root);
    var badImports = BadNames(".zip").Concat(new[]
    {
        "../x.zip", Path.Combine(frameDir, "x.zip"), Path.Combine(downloadsDir, "..", "x.zip"), downloadsDir + "-evil/x.zip", "/etc/passwd",
    });
    foreach (var name in badImports)
    {
        if (string.IsNullOrWhiteSpace(name)) continue; // empty is refused by the existing "zipPath is required" 400 below
        Check(StatusOf(await importer.ImportFromZip(new() { ZipPath = name })) == 400, $"import-from-zip accepted '{name}'");
    }
    foreach (var empty in new[] { "", "   " })
        Check(StatusOf(await importer.ImportFromZip(new() { ZipPath = empty })) == 400, "import-from-zip accepted an empty path");
    Check(Files(root).SequenceEqual(before), "a refused import wrote a file");
    // A valid name, plain or as the full path the server returns, gets past the path check to the file lookup.
    Check(StatusOf(await importer.ImportFromZip(new() { ZipPath = "My Layout (Dark)_1.zip" })) == 404, "valid plain library name refused");
    Check(StatusOf(await importer.ImportFromZip(new() { ZipPath = Path.Combine(downloadsDir, "My Layout.zip") })) == 404, "valid full library path refused");
    // The full import needs the FrameEngine database service, which this console project does not build,
    // so the "lands inside the folder" part is checked on the shared helper with the same folder and extension.
    foreach (var name in new[] { "My Layout (Dark)_1.zip", "Café's Layout #2.zip", "100% Done.zip", Path.Combine(downloadsDir, "Layout.zip") })
    {
        Check(Service_PluginUploadGuard.TryResolveStoredFilePath(downloadsDir, name, new[] { ".zip" }, out var path, out var error),
            $"valid library name '{name}' refused ({error})");
        Check(Path.GetDirectoryName(path) == Path.GetFullPath(downloadsDir) && Path.GetFileName(path) == Path.GetFileName(name),
            $"library name '{name}' resolved outside the downloads folder: {path}");
    }
    foreach (var name in badImports)
        Check(!Service_PluginUploadGuard.TryResolveStoredFilePath(downloadsDir, name, new[] { ".zip" }, out var path, out _) && path == "",
            $"helper accepted library reference '{name}'");

    // ---- Shared helper, per target folder: the same refusals and a normal name directly inside ----
    foreach (var (dir, ext, good) in new[]
    {
        (firmwareDir, ".bin", "junctionrelay_matrix_v0.9.1.bin"),
        (protocolsDir, ".zip", "junctionrelay.mqtt.zip"),
        (elementsDir, ".zip", "my-element (2).zip"),
        (downloadsDir, ".zip", "Clock Layout_3.zip"),
    })
    {
        foreach (var name in BadNames(ext))
            Check(!Service_PluginUploadGuard.TryResolveUploadPath(dir, name, new[] { ext }, out var path, out var error) && path == "" && error != "",
                $"helper accepted '{name}' for {dir}");
        Check(Service_PluginUploadGuard.TryResolveUploadPath(dir, good, new[] { ext }, out var goodPath, out var goodError), $"helper refused '{good}' ({goodError})");
        Check(Path.GetDirectoryName(goodPath) == Path.GetFullPath(dir) && Path.GetFileName(goodPath) == good, $"'{good}' did not land inside {dir}: {goodPath}");
    }
}
finally
{
    Directory.Delete(root, recursive: true);
}

Console.WriteLine("PASS: OTA, protocol, element and FrameEngine import names refuse traversal, absolute, empty and encoded names; valid names land inside their folders");
