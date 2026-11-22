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

using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Json;

namespace JunctionRelayServer.Services
{
    // The MCP endpoint's ONE place where a tools/call with the wrong arguments is answered.
    //
    // The SDK's binder throws when a required argument is missing or a name is unknown, and the
    // client sees only "An error occurred invoking 'models_contract'." — which tells it nothing,
    // so it guesses a name and files the tool as broken. That happened on 2026-10-25: a whole
    // session called models_contract with target= and recorded it as failing for every shape,
    // while the tool was fine and the parameter is `machine`.
    //
    // This filter runs before the tool is invoked. It reads the tool's own input schema (so it
    // covers every tool, present and future, with no list to maintain) and answers with the real
    // parameter names and their descriptions instead of the framework's opaque message.
    public static class Service_MCP_Argument_Help
    {
        public static McpRequestFilter<CallToolRequestParams, CallToolResult> Filter =>
            next => async (context, cancellationToken) =>
            {
                if (context.MatchedPrimitive is McpServerTool tool &&
                    WrongArguments(tool.ProtocolTool, context.Params.Arguments, out var message))
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = message }]
                    };
                }

                return await next(context, cancellationToken);
            };

        private static bool WrongArguments(Tool tool, IDictionary<string, JsonElement>? arguments,
                                           out string message)
        {
            message = "";
            var schema = tool.InputSchema;
            if (schema.ValueKind != JsonValueKind.Object ||
                !schema.TryGetProperty("properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object)
            {
                return false;   // no declared parameters: nothing to check
            }

            var required = new HashSet<string>(StringComparer.Ordinal);
            if (schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in req.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) required.Add(item.GetString()!);
                }
            }

            var declared = new List<(string Name, bool Required, string? Description)>();
            foreach (var property in properties.EnumerateObject())
            {
                string? description = null;
                if (property.Value.ValueKind == JsonValueKind.Object &&
                    property.Value.TryGetProperty("description", out var d) &&
                    d.ValueKind == JsonValueKind.String)
                {
                    description = d.GetString();
                }
                declared.Add((property.Name, required.Contains(property.Name), description));
            }
            if (declared.Count == 0) return false;

            var given = arguments is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(arguments.Keys, StringComparer.Ordinal);
            var names = declared.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            var missing = declared.Where(p => p.Required && !given.Contains(p.Name)).Select(p => p.Name).ToList();
            var unknown = given.Where(k => !names.Contains(k)).ToList();
            if (missing.Count == 0 && unknown.Count == 0) return false;

            var lines = new List<string> { $"{tool.Name} takes:" };
            foreach (var p in declared)
            {
                lines.Add($"  {p.Name}{(p.Required ? "" : " (optional)")}"
                          + (string.IsNullOrWhiteSpace(p.Description) ? "" : " - " + Shorten(p.Description!)));
            }
            if (missing.Count > 0) lines.Add($"Missing: {string.Join(", ", missing)}.");
            if (unknown.Count > 0) lines.Add($"Not a parameter: {string.Join(", ", unknown)}.");
            message = string.Join("\n", lines);
            return true;
        }

        // The descriptions are written for a human; keep them whole up to a sane width. Do not cut
        // at the first ". " - "Target alias (e.g. 'box-ab') or id." would stop inside the brackets.
        private static string Shorten(string text)
        {
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 160 ? text : text[..157] + "...";
        }
    }
}
