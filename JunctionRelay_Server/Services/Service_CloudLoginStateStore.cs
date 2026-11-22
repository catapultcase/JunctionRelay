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

using System.Security.Cryptography;

namespace JunctionRelayServer.Services
{
    /// <summary>
    /// Server-side store of pending cloud login states. Starting a cloud login issues a
    /// random nonce that is valid for a short time and can be consumed exactly once; the
    /// OAuth callback must present it before the stored cloud session may be replaced.
    /// </summary>
    public class Service_CloudLoginStateStore
    {
        public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

        private sealed class PendingLogin
        {
            public DateTimeOffset ExpiresAt { get; init; }
            public List<string> Keys { get; } = new();
        }

        private readonly TimeProvider _clock;
        private readonly object _lock = new();
        private readonly Dictionary<string, PendingLogin> _pending = new(StringComparer.Ordinal);

        public Service_CloudLoginStateStore() : this(TimeProvider.System) { }

        public Service_CloudLoginStateStore(TimeProvider clock)
        {
            _clock = clock;
        }

        /// <summary>Issues a new random single-use state value.</summary>
        public string Issue()
        {
            var state = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            lock (_lock)
            {
                PruneExpired();
                var pending = new PendingLogin { ExpiresAt = _clock.GetUtcNow() + Lifetime };
                pending.Keys.Add(state);
                _pending[state] = pending;
            }
            return state;
        }

        /// <summary>
        /// Records the state value the Cloud API placed in the auth URL for a login this
        /// server issued, in case the Cloud API echoes its own state instead of ours.
        /// Both values belong to the same login: consuming either one consumes both.
        /// </summary>
        public void Bind(string issuedState, string cloudState)
        {
            if (string.IsNullOrEmpty(issuedState) || string.IsNullOrEmpty(cloudState)) return;

            lock (_lock)
            {
                if (!_pending.TryGetValue(issuedState, out var pending)) return;
                if (_pending.ContainsKey(cloudState)) return; // never let one login take over another's key
                pending.Keys.Add(cloudState);
                _pending[cloudState] = pending;
            }
        }

        /// <summary>
        /// Consumes a state value. Returns true only for a value this store issued (or bound),
        /// that has not expired and has not been used before.
        /// </summary>
        public bool TryConsume(string? state)
        {
            if (string.IsNullOrEmpty(state)) return false;

            lock (_lock)
            {
                if (!_pending.TryGetValue(state, out var pending)) return false;

                foreach (var key in pending.Keys)
                    _pending.Remove(key);

                return _clock.GetUtcNow() < pending.ExpiresAt;
            }
        }

        private void PruneExpired()
        {
            var now = _clock.GetUtcNow();
            var expired = _pending.Where(p => now >= p.Value.ExpiresAt).Select(p => p.Key).ToList();
            foreach (var key in expired)
                _pending.Remove(key);
        }
    }
}
