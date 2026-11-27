using Microsoft.Data.Sqlite;

namespace AnytxtPlus.Core;

public sealed record IndexJob(string Source, string Path, string Revision, bool Force, int Attempts = 0);
public sealed record MonitorCheckpoint(string Source, string Root, string Journal, long Cursor, string State, string Message);
public sealed record CatalogEntry(string Source, string Id, string Path, bool Directory);

public sealed partial class ChangeStore
{
    private readonly string connection;
    public ChangeStore(Profile profile)
    {
        connection = new SqliteConnectionStringBuilder { DataSource = profile.Database, Pooling = true, DefaultTimeout = 15 }.ToString();
        using var db = Open();
        Run(db, null, """
            CREATE TABLE IF NOT EXISTS monitor(source TEXT PRIMARY KEY,root TEXT NOT NULL,journal TEXT NOT NULL,cursor INTEGER NOT NULL,state TEXT NOT NULL,message TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS catalog(source TEXT NOT NULL,id TEXT NOT NULL,path TEXT NOT NULL,directory INTEGER NOT NULL,generation TEXT NOT NULL,PRIMARY KEY(source,id));
            CREATE INDEX IF NOT EXISTS catalog_path ON catalog(source,path);
            CREATE TABLE IF NOT EXISTS jobs(source TEXT NOT NULL,path TEXT NOT NULL,revision TEXT NOT NULL,force INTEGER NOT NULL,state INTEGER NOT NULL DEFAULT 0,retry INTEGER NOT NULL DEFAULT 0,attempts INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(source,path));
            CREATE INDEX IF NOT EXISTS jobs_ready ON jobs(state,retry);
            CREATE TABLE IF NOT EXISTS index_history(id INTEGER PRIMARY KEY AUTOINCREMENT,worker INTEGER NOT NULL,path TEXT NOT NULL,state TEXT NOT NULL,error TEXT NOT NULL,at INTEGER NOT NULL);
            """);
        using var check = db.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name='attempts'";
        if (Convert.ToInt64(check.ExecuteScalar()) == 0)
            Run(db, null, "ALTER TABLE jobs ADD COLUMN attempts INTEGER NOT NULL DEFAULT 0");
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        db.Open();
        return db;
    }
    private static int Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Key, object Value)[] values)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (key, value) in values)
        {
            command.Parameters.AddWithValue(key, value);
        }
        return command.ExecuteNonQuery();
    }
    private static void Queue(SqliteConnection db, SqliteTransaction? tx, string source, string path, bool force, long retryAt = 0)
    {
        Run(db, tx, "INSERT INTO jobs(source,path,revision,force,retry) VALUES($s,$p,$r,$f,$t) ON CONFLICT(source,path) DO UPDATE SET revision=$r,force=MAX(force,$f),retry=$t,attempts=0", ("$s", source), ("$p", path), ("$r", Guid.NewGuid().ToString("N")), ("$f", force ? 1 : 0), ("$t", retryAt));
    }
    internal void QueueIncompleteWizNotes(Settings settings)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var source in settings.Sources.Where(s => s.Enabled && IndexFormats.Allows("note.ziw", settings, s)))
        {
            var key = "wiz-image-text-v1:" + source.Id;
            if (Run(db, tx, "INSERT OR IGNORE INTO metadata(key,value) VALUES($k,'1')", ("$k", key)) == 0)
            {
                continue;
            }
            // 与版本标记一同提交；只读已有清单，同时保留当前可搜索的标题，直到新提取成功。
            Run(db, tx, """
                INSERT OR IGNORE INTO jobs(source,path,revision,force,retry)
                SELECT f.source,f.path,lower(hex(randomblob(16))),1,0 FROM files f
                WHERE f.source=$s AND f.path LIKE '%.ziw' AND f.state IN ('已索引','部分索引','失败')
                AND (f.state='失败' OR EXISTS (SELECT 1 FROM documents d WHERE d.source=f.source AND d.path=f.path
                    AND d.member='' AND d.format='ziw' AND json_array_length(d.segments)=1 AND json_extract(d.segments,'$[0].Location')='标题'))
                AND NOT EXISTS (SELECT 1 FROM documents d WHERE d.source=f.source AND d.path=f.path
                    AND d.member='' AND d.format='ziw' AND (d.state='需密码' OR (d.state='已索引' AND EXISTS
                        (SELECT 1 FROM json_each(d.segments) seg WHERE json_extract(seg.value,'$.Location')<>'标题' AND length(trim(json_extract(seg.value,'$.Text')))>0))))
                """, ("$s", source.Id));
        }
        tx.Commit();
    }
    public void Recover()
    {
        using var db = Open();
        Run(db, null, "UPDATE jobs SET state=0");
    }
    public void Enqueue(string source, string path, bool force = true)
    {
        using var db = Open();
        Queue(db, null, source, path, force);
    }
    public void Catalog(string source, JournalEntry entry, string path, string generation)
    {
        CatalogBatch(source, [(entry, path)], generation);
    }
    public void CatalogBatch(string source, List<(JournalEntry Entry, string Path)> entries, string generation, bool forceArchives = false)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var (entry, path) in entries)
        {
            Run(db, tx, "INSERT INTO catalog VALUES($s,$id,$p,$d,$g) ON CONFLICT(source,id) DO UPDATE SET path=$p,directory=$d,generation=$g", ("$s", source), ("$id", entry.Id.ToString("X16")), ("$p", path), ("$d", entry.Directory ? 1 : 0), ("$g", generation));
            if (!entry.Directory && path.EndsWith(".ziw", StringComparison.OrdinalIgnoreCase))
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    Run(db, tx, """
                        INSERT OR IGNORE INTO jobs(source,path,revision,force,retry)
                        SELECT $s,$p,$r,1,0 WHERE NOT EXISTS
                        (SELECT 1 FROM files WHERE source=$s AND path=$p AND modified=$m AND size=$z AND state IN ('已索引','部分索引'))
                        """, ("$s", source), ("$p", path), ("$r", Guid.NewGuid().ToString("N")), ("$m", info.LastWriteTimeUtc.Ticks), ("$z", info.Length));
                }
            }
            else if (!entry.Directory)
                Queue(db, tx, source, path, forceArchives && IndexFormats.Groups[5].Extensions.Split(' ').Contains(Extractor.Extension(path)));
        }
        tx.Commit();
    }
    public CatalogEntry? Find(string source, ulong id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT path,directory FROM catalog WHERE source=$s AND id=$id";
        command.Parameters.AddWithValue("$s", source);
        command.Parameters.AddWithValue("$id", id.ToString("X16"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(source, id.ToString("X16"), reader.GetString(0), reader.GetInt32(1) != 0) : null;
    }
    public void FinishBaseline(string source, string generation, MonitorCheckpoint checkpoint)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "SELECT path FROM files WHERE source=$s AND path NOT IN(SELECT path FROM catalog WHERE source=$s AND generation=$g AND directory=0)";
            command.Parameters.AddWithValue("$s", source);
            command.Parameters.AddWithValue("$g", generation);
            var removed = new List<string>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    removed.Add(reader.GetString(0));
            }
            foreach (var path in removed)
                Queue(db, tx, source, path, true);
        }
        Run(db, tx, "DELETE FROM catalog WHERE source=$s AND generation<>$g", ("$s", source), ("$g", generation));
        Save(db, tx, checkpoint);
        tx.Commit();
    }
    private static void Save(SqliteConnection db, SqliteTransaction? tx, MonitorCheckpoint state)
    {
        Run(db, tx, "INSERT INTO monitor VALUES($s,$r,$j,$c,$t,$m) ON CONFLICT(source) DO UPDATE SET root=$r,journal=$j,cursor=$c,state=$t,message=$m", ("$s", state.Source), ("$r", state.Root), ("$j", state.Journal), ("$c", state.Cursor), ("$t", state.State), ("$m", state.Message));
    }
    public void Save(MonitorCheckpoint state)
    {
        using var db = Open();
        Save(db, null, state);
    }
    public List<MonitorCheckpoint> Monitors()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT source,root,journal,cursor,state,message FROM monitor";
        using var reader = command.ExecuteReader();
        var result = new List<MonitorCheckpoint>();
        while (reader.Read())
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetString(5)));
        return result;
    }
    public IndexJob? Claim()
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT source,path,revision,force,attempts FROM jobs WHERE rowid=COALESCE(
                (SELECT rowid FROM jobs WHERE state=0 AND retry>0 AND retry<=$now ORDER BY retry,rowid LIMIT 1),
                (SELECT rowid FROM jobs WHERE state=0 AND retry=0 ORDER BY rowid LIMIT 1))
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        IndexJob? job;
        using (var reader = command.ExecuteReader())
        {
            job = reader.Read() ? new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0, reader.GetInt32(4)) : null;
        }
        if (job != null)
            Run(db, tx, "UPDATE jobs SET state=1 WHERE source=$s AND path=$p", ("$s", job.Source), ("$p", job.Path));
        tx.Commit();
        return job;
    }
    public void Complete(IndexJob job, bool retry = false, WorkerProgress? history = null, TimeSpan? delay = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        if (history != null)
            Run(db, tx, "INSERT INTO index_history(worker,path,state,error,at) SELECT $w,$p,$st,$e,$now WHERE EXISTS(SELECT 1 FROM jobs WHERE source=$s AND path=$p AND state=1)", ("$w", history.Worker), ("$s", job.Source), ("$p", job.Path), ("$st", history.Stage), ("$e", history.Error), ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!retry)
            Run(db, tx, "DELETE FROM jobs WHERE source=$s AND path=$p AND revision=$r", ("$s", job.Source), ("$p", job.Path), ("$r", job.Revision));
        Run(db, tx, "UPDATE jobs SET state=0,retry=CASE WHEN revision=$r THEN $t ELSE retry END,attempts=CASE WHEN revision=$r AND $t>0 THEN MIN(attempts+1,2147483647) ELSE attempts END WHERE source=$s AND path=$p", ("$s", job.Source), ("$p", job.Path), ("$r", job.Revision), ("$t", retry ? (DateTimeOffset.UtcNow + (delay ?? TimeSpan.FromSeconds(30))).ToUnixTimeMilliseconds() : 0));
        tx.Commit();
    }
    public long Pending()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM jobs";
        return (long)command.ExecuteScalar()!;
    }
    public bool Ready()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM jobs WHERE state=0 AND retry<=$now)";
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return (long)command.ExecuteScalar()! != 0;
    }
    public void QueueInvalidated()
    {
        using var db = Open();
        Run(db, null, "INSERT OR IGNORE INTO jobs(source,path,revision,force) SELECT source,path,lower(hex(randomblob(16))),1 FROM files WHERE state='待重试'");
    }
    public List<string> Sources()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT source FROM files UNION SELECT source FROM monitor UNION SELECT source FROM jobs";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }
    public string Policy(string source)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM metadata WHERE key=$s";
        command.Parameters.AddWithValue("$s", "policy:" + source);
        return command.ExecuteScalar() as string ?? "";
    }
    public void SavePolicy(string source, string value)
    {
        using var db = Open();
        Run(db, null, "INSERT INTO metadata VALUES($s,$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$s", "policy:" + source), ("$v", value));
    }
    public void RemoveSource(string source)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var table in new[] { "catalog", "jobs", "monitor" })
            Run(db, tx, "DELETE FROM " + table + " WHERE source=$s", ("$s", source));
        tx.Commit();
    }
    public void RemoveCatalogPath(string source, string path)
    {
        using var db = Open();
        Run(db, null, "DELETE FROM catalog WHERE source=$s AND (path=$p OR substr(path,1,length($p)+1)=$p||char(92))", ("$s", source), ("$p", path));
    }
}
