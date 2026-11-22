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

using Dapper;
using JunctionRelayServer.Interfaces;

namespace JunctionRelayServer.Services
{
    /// <summary>
    /// The JunctionRelay Cloud account that owns this server in cloud auth mode.
    ///
    /// The owner is fixed: it is bound once, by the first cloud login when no owner is bound,
    /// and is NOT changed by later logins, logout or clearing the cloud session. A login for any
    /// other Cloud account is refused before it can touch the stored cloud session, and cloud
    /// tokens are accepted only for this id. The binding is removed only when the auth mode is
    /// switched away from cloud, which needs an authorized request.
    ///
    /// Every failure is closed: if the binding cannot be read or written, no owner is reported
    /// and no login can claim or match it.
    /// </summary>
    public class Service_CloudOwnerStore
    {
        public const string OwnerSettingKey = "cloud_owner_user_id";

        private readonly IDatabaseConnectionFactory _dbFactory;
        private readonly Service_BackendIdentity _backendIdentity;
        private readonly object _lock = new();
        private bool _loaded;
        private string? _ownerId;

        public Service_CloudOwnerStore(IDatabaseConnectionFactory dbFactory, Service_BackendIdentity backendIdentity)
        {
            _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
            _backendIdentity = backendIdentity ?? throw new ArgumentNullException(nameof(backendIdentity));
        }

        /// <summary>The bound owner's user id, or null when none is bound or it cannot be read.</summary>
        public string? GetOwnerId()
        {
            lock (_lock)
            {
                return TryLoad() ? _ownerId : null;
            }
        }

        /// <summary>
        /// Returns true when <paramref name="userId"/> is the owner. When no owner is bound yet,
        /// binds it (first login claims the server) and returns true. Any other user id, an
        /// empty id or a storage error returns false and changes nothing.
        /// </summary>
        public bool ClaimOrMatch(string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;

            lock (_lock)
            {
                if (!TryLoad()) return false;

                if (!string.IsNullOrEmpty(_ownerId))
                    return string.Equals(_ownerId, userId, StringComparison.Ordinal);

                try
                {
                    Write(userId);
                    _ownerId = userId;
                    Console.WriteLine($"[CLOUD_OWNER] Bound cloud owner: {userId}");
                    return true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CLOUD_OWNER] Failed to bind cloud owner: {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>Removes the owner binding (used when leaving cloud auth mode).</summary>
        public void Clear()
        {
            lock (_lock)
            {
                try
                {
                    using var connection = _dbFactory.CreateConnection();
                    connection.Execute("DELETE FROM Settings WHERE Key = @Key", new { Key = OwnerSettingKey });
                    _ownerId = null;
                    _loaded = true;
                    Console.WriteLine("[CLOUD_OWNER] Cleared cloud owner binding");
                }
                catch (Exception ex)
                {
                    // Keep the old binding: failing to clear must not open the server up.
                    Console.WriteLine($"[CLOUD_OWNER] Failed to clear cloud owner: {ex.Message}");
                }
            }
        }

        private bool TryLoad()
        {
            if (_loaded) return true;

            try
            {
                using var connection = _dbFactory.CreateConnection();
                var owner = connection.QueryFirstOrDefault<string?>(
                    "SELECT Value FROM Settings WHERE Key = @Key ORDER BY Id DESC LIMIT 1",
                    new { Key = OwnerSettingKey });

                if (string.IsNullOrEmpty(owner))
                {
                    // Installs from before the owner binding: adopt the account whose session is
                    // already stored for this backend, so the existing owner is not locked out.
                    owner = connection.QueryFirstOrDefault<string?>(@"
                        SELECT UserId FROM CloudSessions
                        WHERE BackendId = @BackendId
                        ORDER BY UpdatedAt DESC LIMIT 1",
                        new { BackendId = _backendIdentity.GetBackendId() });

                    if (!string.IsNullOrEmpty(owner))
                    {
                        WriteWith(connection, owner);
                        Console.WriteLine($"[CLOUD_OWNER] Adopted existing cloud session user as owner: {owner}");
                    }
                }

                _ownerId = string.IsNullOrEmpty(owner) ? null : owner;
                _loaded = true;
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CLOUD_OWNER] Failed to read cloud owner: {ex.Message}");
                return false;
            }
        }

        private void Write(string userId)
        {
            using var connection = _dbFactory.CreateConnection();
            WriteWith(connection, userId);
        }

        private static void WriteWith(Microsoft.Data.Sqlite.SqliteConnection connection, string userId)
        {
            using var tx = connection.BeginTransaction();
            connection.Execute("DELETE FROM Settings WHERE Key = @Key", new { Key = OwnerSettingKey }, tx);
            connection.Execute(
                "INSERT INTO Settings (Key, Value, Description) VALUES (@Key, @Value, @Description)",
                new { Key = OwnerSettingKey, Value = userId, Description = "JunctionRelay Cloud account that owns this server (cloud auth mode)" },
                tx);
            tx.Commit();
        }
    }
}
