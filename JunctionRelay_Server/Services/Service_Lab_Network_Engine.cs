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
using System.Text.Json;
using JunctionRelayServer.Models;

namespace JunctionRelayServer.Services
{
    // The Network page's layout engine, run on the server: the page's own geometry, link router, checks and
    // arrange (Lab_Network_Model/Router/Check/Arrange.ts), compiled by the WebUI build into
    // wwwroot/lab-network-engine and run under Node (in the image for collector plugins). One JSON request in
    // on stdin, one result out on stdout - so MCP sees exactly what the page draws, without a browser.
    public sealed class Service_Lab_Network_Engine
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
        private readonly IWebHostEnvironment _env;

        public Service_Lab_Network_Engine(IWebHostEnvironment env) { _env = env; }

        public string ScriptPath => Path.Combine(_env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            "lab-network-engine", "Lab_Network_Engine_Cli.js");

        // op "check": problems (and geometry when asked). op "arrange": a tidied layout as a patch, problems after.
        public async Task<Model_Lab_NetworkEngineResult> RunAsync(Model_Lab_NetworkGraph graph, string op = "check",
            Model_Lab_NetworkLayout? patch = null, bool geometry = false, bool showFree = false, CancellationToken ct = default)
        {
            if (!File.Exists(ScriptPath))
                throw new InvalidOperationException($"The layout engine is not built ({ScriptPath} is missing) - it comes with the WebUI build (npm run build).");
            var request = JsonSerializer.Serialize(new { graph, op, patch, geometry, showFree }, Json);
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "node",
                    Arguments = $"\"{ScriptPath}\"",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    // Node reads and writes UTF-8 whatever the platform's code page (names carry '·' and more)
                    StandardInputEncoding = new System.Text.UTF8Encoding(false),
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                    CreateNoWindow = true,
                },
            };
            proc.Start();
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            await proc.StandardInput.WriteAsync(request.AsMemory(), ct);
            proc.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Limit);
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw new TimeoutException($"The layout engine took longer than {Limit.TotalSeconds:0}s.");
            }
            var err = await stderr;
            if (proc.ExitCode != 0) throw new InvalidOperationException($"The layout engine failed: {err.Trim()}");
            return JsonSerializer.Deserialize<Model_Lab_NetworkEngineResult>(await stdout, Json)
                   ?? throw new InvalidOperationException("The layout engine returned nothing.");
        }
    }
}
