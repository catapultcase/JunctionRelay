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

using System.Collections.Concurrent;
using JunctionRelayServer.Interfaces;

namespace JunctionRelayServer.Services
{
    // Models module (MODELS) — the MODEL SERVER KEYS: one per model server, the bearer key JR presents
    // to that server's agent (ModelServerAgent/CONTRACT.md). Same storage and lifecycle as the Local
    // MCP and Integration keys (Service_Lab_McpKey): encrypted at rest with Data Protection on its own
    // settings rows, decrypted into memory only when JR calls the agent.
    //
    // ⛔ A key is shown ONCE, in the answer to the request that generated it. It is never logged,
    // never returned by a read, and never part of a control block (the Guard refuses 'key' there).
    // No password protection: JR must reach the agent unattended (an activation, a reconcile).
    public class Service_Models_ServerKeys
    {
        public const string SettingPrefix = "Models.ServerKey.";
        // The agent contract's minimum.
        public const int MinKeyLength = 32;

        private readonly IService_Settings _settings;
        private readonly ISecretsService _secrets;
        private readonly ConcurrentDictionary<int, ServerKey> _keys = new();

        public Service_Models_ServerKeys(IService_Settings settings, ISecretsService secrets)
        {
            _settings = settings;
            _secrets = secrets;
        }

        // The shared key machinery on one model server's own rows.
        private sealed class ServerKey : Service_Lab_McpKey
        {
            public ServerKey(IService_Settings settings, ISecretsService secrets, int targetId)
                : base(settings, secrets, $"{SettingPrefix}{targetId}", $"{SettingPrefix}{targetId}.Protection", $"Model server #{targetId} agent")
            {
            }
        }

        private ServerKey For(int targetId) => _keys.GetOrAdd(targetId, id => new ServerKey(_settings, _secrets, id));

        public static string Generate() => Service_Lab_McpKey.GenerateKey("jrms_");

        public async Task<bool> IsSetAsync(int targetId) => (await For(targetId).GetStatusAsync()).Configured;

        // The plaintext key for a call to the agent, or null when none is stored (or it cannot be
        // decrypted on this install). Never logged by any caller.
        public Task<string?> ResolveAsync(int targetId) => For(targetId).ResolveKeyAsync();

        // A new key, stored; the caller shows it once and forgets it. Saving rotates: the old one stops.
        public async Task<string> GenerateAsync(int targetId)
        {
            var key = Generate();
            await For(targetId).SetKeyAsync(key, null);
            return key;
        }

        // A key the agent's owner made on the box (its README's `secrets.token_urlsafe(32)`).
        public async Task SetAsync(int targetId, string key)
        {
            key = (key ?? "").Trim();
            if (key.Length < MinKeyLength)
                throw new ArgumentException($"A model server key must be at least {MinKeyLength} characters. Use Generate rather than inventing one.");
            if (key.Any(char.IsWhiteSpace))
                throw new ArgumentException("A model server key cannot contain spaces.");
            await For(targetId).SetKeyAsync(key, null);
        }

        public Task RevokeAsync(int targetId) => For(targetId).ClearAsync();
    }
}
