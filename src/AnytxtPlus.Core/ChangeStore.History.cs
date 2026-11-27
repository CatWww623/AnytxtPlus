using Microsoft.Data.Sqlite;

namespace AnytxtPlus.Core;

public sealed partial class ChangeStore
{
    private long? historyCleanup;

    public IndexPage History(IndexPageRequest request)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='history_cleared'),0),
                   COALESCE((SELECT seq FROM sqlite_sequence WHERE name='index_history'),0)
            """;
        long cutoff;
        long latest;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            cutoff = reader.GetInt64(0);
            latest = reader.GetInt64(1);
        }
        command.CommandText = "SELECT id,path,state,error,at FROM index_history WHERE id>$cutoff AND id<$before ORDER BY id DESC LIMIT 81";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.Parameters.AddWithValue("$before", request.Before > 0 ? request.Before : long.MaxValue);
        var items = new List<IndexRecord>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                items.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));
        }
        return new(items.Take(80).ToList(), Math.Max(0, latest - cutoff), items.Count > 80);
    }

    public void ClearHistory()
    {
        using var db = Open();
        Run(db, null, "INSERT INTO metadata VALUES('history_cleared',COALESCE((SELECT seq FROM sqlite_sequence WHERE name='index_history'),0)) ON CONFLICT(key) DO UPDATE SET value=excluded.value");
        historyCleanup = null;
    }

    public void PruneHistory()
    {
        if (historyCleanup == 0)
            return;
        using var db = Open();
        if (historyCleanup == null)
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='history_cleared'),0)";
            historyCleanup = (long)command.ExecuteScalar()!;
        }
        if (historyCleanup > 0 && Run(db, null, "DELETE FROM index_history WHERE id IN (SELECT id FROM index_history WHERE id<=$cutoff ORDER BY id LIMIT 512)", ("$cutoff", historyCleanup.Value)) < 512)
            historyCleanup = 0;
    }

    internal (long Through, long ViewedCutoff, long Count) IssueRetryScope(bool includeViewed, string keyword)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            WITH scope(cutoff) AS (SELECT CASE WHEN $include THEN 0 ELSE COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='issues_viewed'),0) END)
            SELECT COALESCE(MAX(i.id),0),scope.cutoff,COUNT(i.id)
            FROM scope LEFT JOIN index_issues i ON COALESCE(i.first_id,i.id)>scope.cutoff
            """ + " AND " + IndexStore.IssueKeywordCondition(command, keyword);
        command.Parameters.AddWithValue("$include", includeViewed);
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    internal (long After, int Read, int Queued) RetryIssueBatch(long after, long through, long viewedCutoff, string keyword, Func<IssueKey, bool> eligible)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT i.id,i.source,i.path,j.path IS NOT NULL
            FROM index_issues i LEFT JOIN jobs j ON j.source=i.source AND j.path=i.path
            WHERE i.id>$after AND i.id<=$through AND COALESCE(i.first_id,i.id)>$cutoff
            """ + " AND " + IndexStore.IssueKeywordCondition(command, keyword) + " ORDER BY i.id LIMIT 128";
        command.Parameters.AddWithValue("$after", after);
        command.Parameters.AddWithValue("$through", through);
        command.Parameters.AddWithValue("$cutoff", viewedCutoff);
        var pending = new List<IssueKey>();
        var read = 0;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                read++;
                after = reader.GetInt64(0);
                if (!reader.GetBoolean(3))
                {
                    var item = new IssueKey(reader.GetString(1), reader.GetString(2), after);
                    if (eligible(item))
                    {
                        pending.Add(item);
                    }
                }
            }
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var item in pending)
        {
            Queue(db, tx, item.Source, item.Path, true, now);
        }
        tx.Commit();
        return (after, read, pending.Count);
    }

    public int RetryIssues(IReadOnlyList<IssueKey> items)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM index_issues WHERE id=$id AND source=$s AND path=$p)";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var source = command.Parameters.Add("$s", SqliteType.Text);
        var path = command.Parameters.Add("$p", SqliteType.Text);
        var accepted = 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var item in items)
        {
            id.Value = item.Id;
            source.Value = item.Source;
            path.Value = item.Path;
            if ((long)command.ExecuteScalar()! == 0)
                continue;
            Queue(db, tx, item.Source, item.Path, true, now);
            accepted++;
        }
        tx.Commit();
        return accepted;
    }
}
