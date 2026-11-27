using Microsoft.Data.Sqlite;

namespace AnytxtPlus.Core;

public sealed partial class IndexStore
{
    private static void InitializeIssues(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='index_issues')";
        if (Convert.ToInt64(check.ExecuteScalar()) != 0)
            return;
        using var tx = db.BeginTransaction();
        Execute(db, tx, """
            CREATE TABLE index_issues(id INTEGER PRIMARY KEY AUTOINCREMENT,source TEXT NOT NULL,path TEXT NOT NULL,modified INTEGER NOT NULL,size INTEGER NOT NULL,state TEXT NOT NULL,error TEXT NOT NULL,at INTEGER NOT NULL,first_id INTEGER,UNIQUE(source,path));
            CREATE INDEX index_issues_first ON index_issues(COALESCE(first_id,id));
            INSERT INTO index_issues(source,path,modified,size,state,error,at) SELECT source,path,modified,size,state,error,0 FROM files WHERE state NOT IN ('已索引','待重试');
            CREATE TRIGGER index_issues_delete AFTER DELETE ON files BEGIN
                DELETE FROM index_issues WHERE source=old.source AND path=old.path;
            END;
            CREATE TRIGGER index_issues_move AFTER UPDATE OF path ON files WHEN old.path<>new.path BEGIN
                UPDATE index_issues SET path=new.path WHERE source=old.source AND path=old.path;
            END;
            """);
        const string updateIssue = """
            DELETE FROM index_issues WHERE source=new.source AND path=new.path AND new.state='已索引';
            INSERT INTO index_issues(source,path,modified,size,state,error,at)
            SELECT new.source,new.path,new.modified,new.size,new.state,new.error,CAST(unixepoch('subsec')*1000 AS INTEGER)
            WHERE new.state NOT IN ('已索引','待重试')
            ON CONFLICT(source,path) DO UPDATE SET
                first_id=CASE WHEN index_issues.modified=excluded.modified AND index_issues.size=excluded.size
                                   AND index_issues.state=excluded.state AND index_issues.error=excluded.error
                              THEN COALESCE(index_issues.first_id,index_issues.id) ELSE NULL END,
                id=excluded.id,modified=excluded.modified,size=excluded.size,state=excluded.state,error=excluded.error,at=excluded.at;
            """;
        Execute(db, tx, "CREATE TRIGGER index_issues_insert AFTER INSERT ON files WHEN new.state NOT IN ('已索引','待重试') BEGIN " + updateIssue + " END");
        Execute(db, tx, "CREATE TRIGGER index_issues_update AFTER UPDATE OF modified,size,state,error ON files WHEN new.state<>'待重试' BEGIN " + updateIssue + " END");
        tx.Commit();
    }

    internal static string IssueKeywordCondition(SqliteCommand command, string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return "1";
        }
        command.Parameters.AddWithValue("$keyword", keyword.Trim());
        return "(instr(lower(i.path),lower($keyword))>0 OR instr(lower(i.state),lower($keyword))>0 OR instr(lower(i.error),lower($keyword))>0)";
    }

    public IndexPage Issues(IndexPageRequest request)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='issues_viewed'),0)";
        var cutoff = (long)command.ExecuteScalar()!;
        var filter = IssueKeywordCondition(command, request.Keyword) + (request.IncludeViewed ? "" : " AND COALESCE(i.first_id,i.id)>$cutoff");
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.Parameters.AddWithValue("$before", request.Before > 0 ? request.Before : long.MaxValue);
        command.CommandText = "SELECT COUNT(*) FROM index_issues i WHERE " + filter;
        var total = (long)command.ExecuteScalar()!;
        command.CommandText = """
            SELECT i.id,i.path,i.state,i.error,i.at,i.source,COALESCE(i.first_id,i.id)<=$cutoff,COALESCE(j.retry,0),j.state IS NOT NULL
            FROM index_issues i LEFT JOIN jobs j ON j.source=i.source AND j.path=i.path WHERE
            """ + " " + filter + " AND i.id<$before ORDER BY i.id DESC LIMIT 81";
        var items = new List<IndexRecord>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                items.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5), reader.GetBoolean(6), reader.GetInt64(7), reader.GetBoolean(8)));
        }
        return new(items.Take(80).ToList(), total, items.Count > 80);
    }

    public void ClearIssues()
    {
        using var db = Open();
        Execute(db, null, "INSERT INTO metadata VALUES('issues_viewed',COALESCE((SELECT seq FROM sqlite_sequence WHERE name='index_issues'),0)) ON CONFLICT(key) DO UPDATE SET value=excluded.value");
    }
}
