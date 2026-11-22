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

using System.Text.Json;
using JunctionRelayServer.Controllers;
using JunctionRelayServer.Services;
using Microsoft.AspNetCore.Mvc;

// Regression: docs content must not follow symlinks out of the site folder or LAB_DOCS_ROOTS.
// The path argument the repo test command passes is ignored.
static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var tmp = Path.Combine(Path.GetTempPath(), "docs-symlink-" + Guid.NewGuid().ToString("N"));
var root = Path.Combine(tmp, "root");
var site = Path.Combine(root, "site");
var outside = Path.Combine(tmp, "outside");
Directory.CreateDirectory(Path.Combine(site, "sub"));
Directory.CreateDirectory(Path.Combine(outside, "dir"));

try
{
    File.WriteAllText(Path.Combine(site, "index.html"), "site index");
    File.WriteAllText(Path.Combine(site, "page.html"), "site page");
    File.WriteAllText(Path.Combine(site, "sub", "page.html"), "sub page");
    File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside secret");
    File.WriteAllText(Path.Combine(outside, "dir", "index.html"), "outside index");

    var fileLink = Path.Combine(site, "leak-file.txt");
    File.CreateSymbolicLink(fileLink, Path.Combine(outside, "secret.txt"));
    var dirLink = Path.Combine(site, "leak-dir");
    Directory.CreateSymbolicLink(dirLink, Path.Combine(outside, "dir"));
    var insideLink = Path.Combine(site, "inside-link");
    Directory.CreateSymbolicLink(insideLink, Path.Combine(site, "sub"));

    // A stored site folder that is itself a symlink pointing outside the root.
    var siteLink = Path.Combine(root, "site-link");
    Directory.CreateSymbolicLink(siteLink, outside);

    Environment.SetEnvironmentVariable(Service_Docs_Sites.RootsVar, root);
    try
    {
        var stored = JsonSerializer.Serialize(new[]
        {
            new { Name = "site", Path = site },
            new { Name = "bad", Path = siteLink },
        });
        var docs = new Service_Docs_Sites(new StubSettings(stored));
        var controller = new Controller_Docs(docs);
        var id = Service_Docs_Sites.Slug("site");
        var badId = Service_Docs_Sites.Slug("bad");

        async Task<IActionResult> Get(string? path) => await controller.GetContent(id, path);

        Check(await Get("") is PhysicalFileResult, "index.html was refused");
        Check(await Get(null) is PhysicalFileResult, "default index.html was refused");
        Check(await Get("index.html") is PhysicalFileResult, "explicit index.html was refused");
        Check(await Get("page.html") is PhysicalFileResult, "normal page was refused");
        Check(await Get("sub/page.html") is PhysicalFileResult, "normal subfolder page was refused");
        Check(await Get("inside-link/page.html") is PhysicalFileResult, "symlink that stays inside the site was refused");
        Check(await Get("leak-file.txt") is NotFoundResult, "symlink to a file outside the root was served");
        Check(await Get("leak-dir") is NotFoundResult, "symlink to a directory outside the root was served");
        Check(await Get("leak-dir/index.html") is NotFoundResult, "file through a symlinked directory outside the root was served");

        // The helper itself makes the same decisions.
        Check(Service_Docs_Sites.ResolveServableFile(site, Path.Combine(site, "page.html")) is not null,
            "helper refused a normal page");
        Check(Service_Docs_Sites.ResolveServableFile(site, fileLink) is null,
            "helper accepted a file symlink outside the root");
        Check(Service_Docs_Sites.ResolveServableFile(site, Path.Combine(dirLink, "index.html")) is null,
            "helper accepted a file through a directory symlink outside the root");

        Check(!Service_Docs_Sites.TryValidateSitePath(siteLink, out _),
            "a site folder that is itself a symlink outside the root was accepted");

        var listed = await docs.SitesAsync();
        Check(listed.Any(s => s.Id == id), "a valid stored site was dropped");
        Check(listed.All(s => s.Id != badId), "a stored site whose folder resolves outside the root was listed");
        Check(await docs.SiteByIdAsync(badId) is null, "SiteByIdAsync still found a stored site outside the root");
    }
    finally
    {
        Environment.SetEnvironmentVariable(Service_Docs_Sites.RootsVar, null);
    }
}
finally
{
    Directory.Delete(tmp, recursive: true);
}

Console.WriteLine("PASS: docs content refuses symlinks out of the site and LAB_DOCS_ROOTS; normal pages, index.html and inside-site links still serve");

sealed class StubSettings : IService_Settings
{
    private readonly string? _stored;
    public StubSettings(string? stored) => _stored = stored;
    public Task<string?> GetSettingAsync(string key) => Task.FromResult(key == Service_Docs_Sites.SettingKey ? _stored : null);
    public Task<bool> GetBoolSettingAsync(string key, bool defaultValue = false) => throw new NotSupportedException();
    public Task<int> GetIntSettingAsync(string key, int defaultValue = 0) => throw new NotSupportedException();
    public Task SetSettingAsync(string key, string value, string? description = null) => throw new NotSupportedException();
    public Task<Dictionary<string, string>> GetAllSettingsAsync() => throw new NotSupportedException();
    public Task<List<Model_Setting>> GetAllSettingsWithMetadataAsync() => throw new NotSupportedException();
    public Task<bool> DeleteSettingAsync(string key) => throw new NotSupportedException();
    public void InvalidateCache(string? key = null) { }
    public Task FlushPendingWritesAsync() => throw new NotSupportedException();
}
