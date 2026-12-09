using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.State
{
    public sealed class LocalStateDb : IDisposable
    {
        private readonly string _connectionString;
        private readonly object _syncLock = new object();

        /// <summary>
        /// Dosya üzerinde süren kullanıcı işlemleri. Bu kaydı paylaşan tüm servisler (check-in, kilit, çakışma) ve senkron
        /// aynı izleyiciyi görür: senkron işlemdeki dosyaya dokunmaz (bkz. <see cref="LocalOperationTracker"/>).
        /// </summary>
        public LocalOperationTracker Operations { get; } = new LocalOperationTracker();

        public LocalStateDb(string dbFilePath)
        {
            var dir = Path.GetDirectoryName(dbFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = dbFilePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            };
            _connectionString = builder.ToString();
            InitializeSchema();
        }

        private SqliteConnection OpenConnection()
        {
            var conn = new SqliteConnection(_connectionString);
            conn.Open();
            return conn;
        }

        private void InitializeSchema()
        {
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS files (
    rel_path TEXT PRIMARY KEY COLLATE NOCASE,
    file_id TEXT NOT NULL,
    base_revision_id TEXT NOT NULL,
    remote_revision_id TEXT NOT NULL,
    md5 TEXT NOT NULL,
    local_mtime_ticks INTEGER NOT NULL,
    size INTEGER NOT NULL,
    lock_id TEXT NOT NULL,
    lock_owner_email TEXT NOT NULL,
    lock_owner_name TEXT NOT NULL,
    lock_machine TEXT NOT NULL,
    state INTEGER NOT NULL,
    rev TEXT NOT NULL,
    ver INTEGER NOT NULL,
    last_checkin_by TEXT NOT NULL,
    approved_by TEXT NOT NULL,
    approved_at_utc TEXT NULL,
    last_updated_utc TEXT NOT NULL,
    status INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_files_file_id ON files(file_id);

CREATE TABLE IF NOT EXISTS meta (
    key TEXT PRIMARY KEY COLLATE NOCASE,
    value TEXT NOT NULL
);";
                cmd.ExecuteNonQuery();

                // Sonradan eklenen sütunlar: eski veritabanlarına eklenir (veri kaybı yok).
                using var info = conn.CreateCommand();
                info.CommandText = "PRAGMA table_info(files);";
                var columns = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var r = info.ExecuteReader())
                {
                    while (r.Read())
                        columns.Add(r.GetString(1));
                }
                if (!columns.Contains("rejected_for"))
                {
                    using var alter = conn.CreateCommand();
                    alter.CommandText = "ALTER TABLE files ADD COLUMN rejected_for TEXT NOT NULL DEFAULT '';";
                    alter.ExecuteNonQuery();
                }
                if (!columns.Contains("description"))
                {
                    using var alter = conn.CreateCommand();
                    alter.CommandText = "ALTER TABLE files ADD COLUMN description TEXT NOT NULL DEFAULT '';";
                    alter.ExecuteNonQuery();
                }
            }
        }

        public void UpsertFile(VaultFile file)
        {
            var norm = VaultPathResolver.Normalize(file.RelativePath);
            file.RelativePath = norm;

            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO files (
    rel_path, file_id, base_revision_id, remote_revision_id, md5,
    local_mtime_ticks, size, lock_id, lock_owner_email, lock_owner_name,
    lock_machine, state, rev, ver, last_checkin_by, approved_by,
    approved_at_utc, last_updated_utc, status, rejected_for, description
) VALUES (
    $rel_path, $file_id, $base_revision_id, $remote_revision_id, $md5,
    $local_mtime_ticks, $size, $lock_id, $lock_owner_email, $lock_owner_name,
    $lock_machine, $state, $rev, $ver, $last_checkin_by, $approved_by,
    $approved_at_utc, $last_updated_utc, $status, $rejected_for, $description
)
ON CONFLICT(rel_path) DO UPDATE SET
    file_id = excluded.file_id,
    base_revision_id = excluded.base_revision_id,
    remote_revision_id = excluded.remote_revision_id,
    md5 = excluded.md5,
    local_mtime_ticks = excluded.local_mtime_ticks,
    size = excluded.size,
    lock_id = excluded.lock_id,
    lock_owner_email = excluded.lock_owner_email,
    lock_owner_name = excluded.lock_owner_name,
    lock_machine = excluded.lock_machine,
    state = excluded.state,
    rev = excluded.rev,
    ver = excluded.ver,
    last_checkin_by = excluded.last_checkin_by,
    approved_by = excluded.approved_by,
    approved_at_utc = excluded.approved_at_utc,
    last_updated_utc = excluded.last_updated_utc,
    status = excluded.status,
    rejected_for = excluded.rejected_for,
    description = excluded.description;";

                cmd.Parameters.AddWithValue("$rel_path", norm);
                cmd.Parameters.AddWithValue("$file_id", file.FileId ?? string.Empty);
                cmd.Parameters.AddWithValue("$base_revision_id", file.BaseRevisionId ?? string.Empty);
                cmd.Parameters.AddWithValue("$remote_revision_id", file.RemoteRevisionId ?? string.Empty);
                cmd.Parameters.AddWithValue("$md5", file.Md5 ?? string.Empty);
                cmd.Parameters.AddWithValue("$local_mtime_ticks", file.LocalMtimeTicks);
                cmd.Parameters.AddWithValue("$size", file.Size);
                cmd.Parameters.AddWithValue("$lock_id", file.LockId ?? string.Empty);
                cmd.Parameters.AddWithValue("$lock_owner_email", file.LockOwnerEmail ?? string.Empty);
                cmd.Parameters.AddWithValue("$lock_owner_name", file.LockOwnerDisplayName ?? string.Empty);
                cmd.Parameters.AddWithValue("$lock_machine", file.LockMachine ?? string.Empty);
                cmd.Parameters.AddWithValue("$state", (int)file.State);
                cmd.Parameters.AddWithValue("$rev", file.Revision ?? "00");
                cmd.Parameters.AddWithValue("$ver", file.Version);
                cmd.Parameters.AddWithValue("$last_checkin_by", file.LastCheckInBy ?? string.Empty);
                cmd.Parameters.AddWithValue("$approved_by", file.ApprovedBy ?? string.Empty);
                cmd.Parameters.AddWithValue("$approved_at_utc",
                    file.ApprovedAtUtc.HasValue
                        ? (object)file.ApprovedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture)
                        : DBNull.Value);
                cmd.Parameters.AddWithValue("$last_updated_utc",
                    (file.LastUpdatedUtc == default ? DateTime.UtcNow : file.LastUpdatedUtc)
                        .ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$status", (int)file.Status);
                cmd.Parameters.AddWithValue("$rejected_for", file.RejectedFor ?? string.Empty);
                cmd.Parameters.AddWithValue("$description", file.Description ?? string.Empty);

                cmd.ExecuteNonQuery();
            }
        }

        public VaultFile? GetByRelativePath(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM files WHERE rel_path = $rel_path LIMIT 1;";
                cmd.Parameters.AddWithValue("$rel_path", norm);
                using var reader = cmd.ExecuteReader();
                return reader.Read() ? ReadVaultFile(reader) : null;
            }
        }

        public VaultFile? GetByFileId(string fileId)
        {
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM files WHERE file_id = $file_id LIMIT 1;";
                cmd.Parameters.AddWithValue("$file_id", fileId);
                using var reader = cmd.ExecuteReader();
                return reader.Read() ? ReadVaultFile(reader) : null;
            }
        }

        public IReadOnlyList<VaultFile> GetAllFiles()
        {
            var list = new List<VaultFile>();
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM files ORDER BY rel_path ASC;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(ReadVaultFile(reader));
                }
            }
            return list;
        }

        public void DeleteByRelativePath(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM files WHERE rel_path = $rel_path;";
                cmd.Parameters.AddWithValue("$rel_path", norm);
                cmd.ExecuteNonQuery();
            }
        }

        public void DeleteByFileId(string fileId)
        {
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM files WHERE file_id = $file_id;";
                cmd.Parameters.AddWithValue("$file_id", fileId);
                cmd.ExecuteNonQuery();
            }
        }

        public string? GetMeta(string key)
        {
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT value FROM meta WHERE key = $key LIMIT 1;";
                cmd.Parameters.AddWithValue("$key", key);
                var val = cmd.ExecuteScalar();
                return val as string;
            }
        }

        public void SetMeta(string key, string value)
        {
            lock (_syncLock)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO meta(key, value) VALUES($key, $value)
ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$value", value);
                cmd.ExecuteNonQuery();
            }
        }

        private static VaultFile ReadVaultFile(SqliteDataReader r)
        {
            DateTime? approvedAt = null;
            var approvedOrd = r.GetOrdinal("approved_at_utc");
            if (!r.IsDBNull(approvedOrd))
            {
                var raw = r.GetString(approvedOrd);
                if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                    approvedAt = dt;
            }

            DateTime updatedUtc = DateTime.UtcNow;
            var updatedRaw = r.GetString(r.GetOrdinal("last_updated_utc"));
            if (DateTime.TryParse(updatedRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var uDt))
                updatedUtc = uDt;

            return new VaultFile
            {
                RelativePath = r.GetString(r.GetOrdinal("rel_path")),
                FileId = r.GetString(r.GetOrdinal("file_id")),
                BaseRevisionId = r.GetString(r.GetOrdinal("base_revision_id")),
                RemoteRevisionId = r.GetString(r.GetOrdinal("remote_revision_id")),
                Md5 = r.GetString(r.GetOrdinal("md5")),
                LocalMtimeTicks = r.GetInt64(r.GetOrdinal("local_mtime_ticks")),
                Size = r.GetInt64(r.GetOrdinal("size")),
                LockId = r.GetString(r.GetOrdinal("lock_id")),
                LockOwnerEmail = r.GetString(r.GetOrdinal("lock_owner_email")),
                LockOwnerDisplayName = r.GetString(r.GetOrdinal("lock_owner_name")),
                LockMachine = r.GetString(r.GetOrdinal("lock_machine")),
                State = (WorkflowState)r.GetInt32(r.GetOrdinal("state")),
                Revision = r.GetString(r.GetOrdinal("rev")),
                Version = r.GetInt32(r.GetOrdinal("ver")),
                LastCheckInBy = r.GetString(r.GetOrdinal("last_checkin_by")),
                ApprovedBy = r.GetString(r.GetOrdinal("approved_by")),
                ApprovedAtUtc = approvedAt,
                LastUpdatedUtc = updatedUtc,
                Status = (LocalSyncStatus)r.GetInt32(r.GetOrdinal("status")),
                RejectedFor = r.GetString(r.GetOrdinal("rejected_for")),
                Description = r.GetString(r.GetOrdinal("description"))
            };
        }

        public void Dispose()
        {
        }
    }
}
