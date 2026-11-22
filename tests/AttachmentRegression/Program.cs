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

using Microsoft.AspNetCore.Http;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;

// Audit M2: an attachment's content type comes from a server allow-list keyed by extension,
// never from the client, and only allow-listed types are ever served inline.
// The argument (the database initializer path) is not needed here and is ignored.

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

const string Octet = "application/octet-stream";

// What the store records: the extension decides, never the client's claim.
Check(Service_Lab_Attachment_Store.SafeContentType("evil.html") == Octet, "html stored with a renderable type");
Check(Service_Lab_Attachment_Store.SafeContentType("evil.HTM") == Octet, "htm stored with a renderable type");
Check(Service_Lab_Attachment_Store.SafeContentType("evil.svg") == Octet, "svg stored with a renderable type");
Check(Service_Lab_Attachment_Store.SafeContentType("evil.xhtml") == Octet, "xhtml stored with a renderable type");
Check(Service_Lab_Attachment_Store.SafeContentType("noextension") == Octet, "unknown extension not octet-stream");
Check(Service_Lab_Attachment_Store.SafeContentType("photo.png") == "image/png", "png lost its type");
Check(Service_Lab_Attachment_Store.SafeContentType("photo.JPG") == "image/jpeg", "jpg lost its type");
Check(Service_Lab_Attachment_Store.SafeContentType("invoice.pdf") == "application/pdf", "pdf lost its type");

// What the download sends, for rows whatever ContentType they hold (a client could have
// claimed image/png for an .html or .svg before this fix, or text/html outright).
(string? Type, string? Disposition, string? DownloadName, string? NoSniff) Serve(
    string fileName, string? storedType, bool inline)
{
    var context = new DefaultHttpContext();
    var row = new Model_Lab_Attachment { FileName = fileName, StoredName = "abc" + Path.GetExtension(fileName), ContentType = storedType };
    var result = Service_Lab_Attachment_Store.BuildDownload(context.Response, "/nonexistent/abc", row, inline);
    var name = string.IsNullOrEmpty(result.FileDownloadName) ? null : result.FileDownloadName;
    var disposition = name != null ? "attachment" : context.Response.Headers["Content-Disposition"].ToString();
    return (result.ContentType, disposition, name, context.Response.Headers["X-Content-Type-Options"].ToString());
}

foreach (var (file, claimed) in new[]
{
    ("evil.html", "text/html"), ("evil.html", "image/png"),
    ("evil.svg", "image/svg+xml"), ("evil.svg", "image/png"),
    ("evil.htm", "text/html; charset=utf-8"), ("noext", "image/png"),
})
{
    foreach (var inline in new[] { true, false })
    {
        var served = Serve(file, claimed, inline);
        Check(served.Type == Octet, $"{file} claimed {claimed} served as {served.Type}");
        Check(served.Disposition == "attachment" && served.DownloadName == file,
              $"{file} claimed {claimed} not served as an attachment (inline={inline})");
        Check(served.NoSniff == "nosniff", $"{file} served without nosniff");
    }
}

var png = Serve("photo.png", "image/png", inline: true);
Check(png.Type == "image/png" && png.Disposition == "inline" && png.DownloadName == null, "png no longer shows inline");
Check(png.NoSniff == "nosniff", "png served without nosniff");

var pdf = Serve("invoice.pdf", "application/pdf", inline: true);
Check(pdf.Type == "application/pdf" && pdf.Disposition == "inline", "pdf no longer shows inline");

// A legacy row whose stored type was a lie still gets the extension's type.
var lied = Serve("photo.png", "text/html", inline: true);
Check(lied.Type == "image/png" && lied.Disposition == "inline", "png stored as text/html not corrected");

var saved = Serve("photo.png", "image/png", inline: false);
Check(saved.Type == "image/png" && saved.Disposition == "attachment" && saved.DownloadName == "photo.png", "download lost its filename");
Check(saved.NoSniff == "nosniff", "download served without nosniff");

Console.WriteLine("PASS");
