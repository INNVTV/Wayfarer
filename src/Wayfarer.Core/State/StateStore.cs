using Microsoft.Data.Sqlite;

namespace Wayfarer.Core.State;

public interface IStateStore : IDisposable
{
    Dictionary<string, BaseEntry> LoadAll();
    void Upsert(BaseEntry entry);
    void Remove(string path);
    void Clear();
}

public sealed class InMemoryStateStore : IStateStore
{
    readonly Dictionary<string, BaseEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, BaseEntry> LoadAll() { lock (_entries) return new(_entries, StringComparer.OrdinalIgnoreCase); }
    public void Upsert(BaseEntry entry) { lock (_entries) _entries[entry.Path] = entry; }
    public void Remove(string path) { lock (_entries) _entries.Remove(path); }
    public void Clear() { lock (_entries) _entries.Clear(); }
    public void Dispose() { }
}

/// <summary>SQLite file holding the base snapshot of one sync pair.</summary>
public sealed class SqliteStateStore : IStateStore
{
    readonly SqliteConnection _db;
    readonly object _lock = new();

    public SqliteStateStore(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;");
        Exec("""
             CREATE TABLE IF NOT EXISTS entries(
               path TEXT NOT NULL PRIMARY KEY COLLATE NOCASE,
               is_dir INTEGER NOT NULL, etag TEXT NOT NULL, size INTEGER NOT NULL,
               mtime INTEGER NOT NULL, marker INTEGER NOT NULL);
             """);
    }

    void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public Dictionary<string, BaseEntry> LoadAll()
    {
        var result = new Dictionary<string, BaseEntry>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT path,is_dir,etag,size,mtime,marker FROM entries";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                result[r.GetString(0)] = new BaseEntry(r.GetString(0), r.GetInt64(1) != 0, r.GetString(2),
                    r.GetInt64(3), r.GetInt64(4), r.GetInt64(5) != 0);
        }
        return result;
    }

    public void Upsert(BaseEntry e)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO entries(path,is_dir,etag,size,mtime,marker) VALUES($p,$d,$e,$s,$m,$k)";
            cmd.Parameters.AddWithValue("$p", e.Path);
            cmd.Parameters.AddWithValue("$d", e.IsDirectory ? 1 : 0);
            cmd.Parameters.AddWithValue("$e", e.ETag);
            cmd.Parameters.AddWithValue("$s", e.Size);
            cmd.Parameters.AddWithValue("$m", e.LocalMtimeTicks);
            cmd.Parameters.AddWithValue("$k", e.HasMarker ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void Remove(string path)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM entries WHERE path=$p";
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
    }

    public void Clear() { lock (_lock) Exec("DELETE FROM entries"); }

    public void Dispose() { lock (_lock) _db.Dispose(); }
}
