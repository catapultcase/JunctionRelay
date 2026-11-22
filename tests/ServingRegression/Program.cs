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

using System.Diagnostics;
using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;
using JunctionRelayServer.Models;
using JunctionRelayServer.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var runner = typeof(Service_Models_Serving_Runner);
var quote = runner.GetMethod("ShellQuote", BindingFlags.NonPublic | BindingFlags.Static)!;
var input = "valid; $(printf INJECTED) ' end";
var quoted = (string)quote.Invoke(null, new object[] { input })!;
var command = new ProcessStartInfo("bash") { RedirectStandardOutput = true };
command.ArgumentList.Add("-c");
command.ArgumentList.Add("printf '%s' " + quoted);
using (var process = Process.Start(command)!)
{
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    Check(process.ExitCode == 0 && output == input, "preset escaped its shell argument");
}
var parse = runner.GetMethod("ParseStatus", BindingFlags.NonPublic | BindingFlags.Static)!;
var status = parse.Invoke(null, new object[] { "{\"phase\":\"ready\",\"up\":false}" })!;
Check((string?)status.GetType().GetProperty("Phase")!.GetValue(status) == "failed", "stale ready accepted");
var withImage = runner.GetMethod("WithImage", BindingFlags.NonPublic | BindingFlags.Static)!;
(string? e, string? v) Image(string? engine, string? version, string? image) =>
    ((string?, string?))withImage.Invoke(null, new object?[] { engine, version, image })!;
var moved = Image("TensorFold native Zig (tensorfold-dsv41:exl3-tp2-625d420e24a4)", "exl3-tp2-625d420e24a4", "tensorfold-dsv41:exl3-tp2-8e32557ada53");
Check(moved == ("TensorFold native Zig (tensorfold-dsv41:exl3-tp2-8e32557ada53)", "exl3-tp2-8e32557ada53"), "rebuilt image tag not recorded");
var kept = Image("TensorFold zig-db28187 (tensorfold-qwen38fn:zig-db28187) patches f3e1300f4f62", "zig-db28187", "tensorfold-qwen38fn:zig-db28187");
Check(kept == ("TensorFold zig-db28187 (tensorfold-qwen38fn:zig-db28187) patches f3e1300f4f62", "zig-db28187"), "unchanged image rewrote the row");
Check(Image("vLLM 0.11", "0.11", "vllm/vllm-openai:v0.12") == ("vLLM 0.11 (vllm/vllm-openai:v0.12)", "0.11"), "image not appended or hand version overwritten");
Check(Image("text", "v", null) == ("text", "v"), "no image changed the row");
var withImg = parse.Invoke(null, new object[] { "{\"phase\":\"ready\",\"up\":true,\"image\":\"r:t\"}" })!;
Check((string?)withImg.GetType().GetProperty("Image")!.GetValue(withImg) == "r:t", "status image not read");

using var db = new SqliteConnection("Data Source=:memory:");
db.Open();
db.Execute("CREATE TABLE Models_Catalog (Id INTEGER PRIMARY KEY); INSERT INTO Models_Catalog VALUES (1), (2);");
var source = File.ReadAllText(args[0]);
var start = source.IndexOf("CREATE TABLE IF NOT EXISTS Models_Serving (", StringComparison.Ordinal);
var end = source.IndexOf(");", start, StringComparison.Ordinal) + 2;
db.Execute(source[start..end]);
var manager = new Service_Database_Manager_Models_Serving(db);
var old = new Model_Models_ServingAssignment { ModelId = 1, MachineId = 1, Alias = "box", Status = "active" };
old.Id = await manager.CreateAsync(old);
var next = new Model_Models_ServingAssignment { ModelId = 2, MachineId = 1, Alias = "box", Status = "retired" };
next.Id = await manager.CreateAsync(next);
db.Execute("CREATE TRIGGER fail_retire BEFORE UPDATE OF Status ON Models_Serving WHEN NEW.Status = 'retired' BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
try
{
    await manager.ActivateForMachineAsync(next);
    throw new Exception("fixture should have refused retirement");
}
catch (SqliteException) { }
Check(db.QuerySingle<string>("SELECT Status FROM Models_Serving WHERE Id = @Id", next) == "retired", "activation was not rolled back");
Check(db.QuerySingle<string>("SELECT Status FROM Models_Serving WHERE Id = @Id", old) == "active", "old serving row changed after rollback");
db.Execute("DROP TRIGGER fail_retire");
await manager.ActivateForMachineAsync(next);
Check(db.QuerySingle<int>("SELECT count(*) FROM Models_Serving WHERE Status = 'active'") == 1, "multiple active rows");
Check(db.QuerySingle<string?>("SELECT Alias FROM Models_Serving WHERE Id = @Id", old) == null, "retired alias remains");
await ProfilesRegression.RunAsync(args[0]);
await AgentRegression.RunAsync(args[0]);
Console.WriteLine("PASS: literal shell arguments, stale readiness, running image recorded, atomic activation and rollback");
// An optional second argument: a COPY of a real database, taken through the same migration.
if (args.Length > 1) await ProfilesRegression.MigrateCopyAsync(args[0], args[1]);
