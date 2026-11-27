using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace AnytxtPlus.Core;

public sealed partial class IndexStore
{
    private const string NextSearchRevision = "COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='search_revision'),0)+1";
    private readonly string connectionString;
    public IndexStore(Profile profile)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = profile.Database, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true, DefaultTimeout = 15 }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS files(source TEXT NOT NULL,path TEXT NOT NULL,modified INTEGER NOT NULL,size INTEGER NOT NULL,generation TEXT NOT NULL,state TEXT NOT NULL,error TEXT NOT NULL,PRIMARY KEY(source,path));
            CREATE TABLE IF NOT EXISTS documents(id INTEGER PRIMARY KEY AUTOINCREMENT,source TEXT NOT NULL,path TEXT NOT NULL,member TEXT NOT NULL,format TEXT NOT NULL,body TEXT NOT NULL,segments TEXT NOT NULL,modified INTEGER NOT NULL,state TEXT NOT NULL,error TEXT NOT NULL,prefilter INTEGER NOT NULL DEFAULT 1,search_changed_revision INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS documents_path ON documents(source,path);
            CREATE INDEX IF NOT EXISTS documents_modified ON documents(modified DESC,id);
            CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE VIRTUAL TABLE IF NOT EXISTS grams USING fts5(tokens,content='',detail=none);
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='index_counts'";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            using var tx = db.BeginTransaction();
            Execute(db, tx, "CREATE TABLE index_counts(key TEXT PRIMARY KEY,value INTEGER NOT NULL)");
            Execute(db, tx, "INSERT INTO index_counts VALUES('indexed',(SELECT COUNT(*) FROM documents WHERE body<>'')),('failed',(SELECT COUNT(*) FROM files WHERE state<>'已索引'))");
            Execute(db, tx, """
                CREATE TRIGGER documents_count_insert AFTER INSERT ON documents BEGIN UPDATE index_counts SET value=value+(NEW.body<>'') WHERE key='indexed'; END;
                CREATE TRIGGER documents_count_delete AFTER DELETE ON documents BEGIN UPDATE index_counts SET value=value-(OLD.body<>'') WHERE key='indexed'; END;
                CREATE TRIGGER documents_count_update AFTER UPDATE OF body ON documents BEGIN UPDATE index_counts SET value=value+(NEW.body<>'')-(OLD.body<>'') WHERE key='indexed'; END;
                CREATE TRIGGER files_count_insert AFTER INSERT ON files BEGIN UPDATE index_counts SET value=value+(NEW.state<>'已索引') WHERE key='failed'; END;
                CREATE TRIGGER files_count_delete AFTER DELETE ON files BEGIN UPDATE index_counts SET value=value-(OLD.state<>'已索引') WHERE key='failed'; END;
                CREATE TRIGGER files_count_update AFTER UPDATE OF state ON files BEGIN UPDATE index_counts SET value=value+(NEW.state<>'已索引')-(OLD.state<>'已索引') WHERE key='failed'; END;
                CREATE INDEX IF NOT EXISTS files_state ON files(state,path);
                """);
            tx.Commit();
        }
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('documents') WHERE name='prefilter'";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "ALTER TABLE documents ADD COLUMN prefilter INTEGER NOT NULL DEFAULT 1";
            command.ExecuteNonQuery();
        }
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('documents') WHERE name='search_changed_revision'";
        if (Convert.ToInt32(command.ExecuteScalar()) == 0)
        {
            Execute(db, null, "ALTER TABLE documents ADD COLUMN search_changed_revision INTEGER NOT NULL DEFAULT 0");
        }
        Execute(db, null, "CREATE INDEX IF NOT EXISTS documents_without_grams ON documents(id) WHERE prefilter=0");
        InitializeIssues(db);
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }
    private static void Execute(SqliteConnection db, SqliteTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        command.ExecuteNonQuery();
    }
    public bool Unchanged(string source, string path, long modified, long size, string generation, bool markGeneration = true)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT state FROM files WHERE source=$s AND path=$p AND modified=$m AND size=$z";
        command.Parameters.AddWithValue("$s", source);
        command.Parameters.AddWithValue("$p", path);
        command.Parameters.AddWithValue("$m", modified);
        command.Parameters.AddWithValue("$z", size);
        var state = command.ExecuteScalar() as string;
        if (state == null)
        {
            return false;
        }
        if (markGeneration)
        {
            Execute(db, null, "UPDATE files SET generation=$g WHERE source=$s AND path=$p", ("$g", generation), ("$s", source), ("$p", path));
        }
        return state is "已索引" or "不支持" or "受限" or "部分索引";
    }
    public bool UpgradeRecognition(string revision)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT value FROM metadata WHERE key='recognition'";
        if (command.ExecuteScalar() as string == revision)
        {
            return false;
        }
        const string formats = "'pdf','png','jpg','jpeg','bmp','tif','tiff','webp'";
        // 归档中的图片也需要更新，普通文本文件不受识别引擎升级影响。
        Execute(db, tx, "UPDATE files SET state='待重试' WHERE EXISTS(SELECT 1 FROM documents d WHERE d.source=files.source AND d.path=files.path AND d.format IN (" + formats + "))");
        Execute(db, tx, "UPDATE documents SET state='过期',error='文字识别引擎已更新，等待重新提取。',search_changed_revision=" + NextSearchRevision + " WHERE format IN (" + formats + ")");
        BumpSearchRevisionIfChanged(db, tx);
        Execute(db, tx, "INSERT INTO metadata(key,value) VALUES('recognition',$v) ON CONFLICT(key) DO UPDATE SET value=$v", ("$v", revision));
        tx.Commit();
        return true;
    }
    private static void BumpSearchRevision(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, "INSERT INTO metadata(key,value) VALUES('search_revision','1') ON CONFLICT(key) DO UPDATE SET value=CAST(value AS INTEGER)+1");
    }
    private static void BumpSearchRevisionIfChanged(SqliteConnection db, SqliteTransaction tx)
    {
        Execute(db, tx, "INSERT INTO metadata(key,value) SELECT 'search_revision','1' WHERE changes()>0 ON CONFLICT(key) DO UPDATE SET value=CAST(value AS INTEGER)+1");
    }
    private static void DeleteDocuments(SqliteConnection db, SqliteTransaction tx, string where, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT id,body FROM documents WHERE " + where;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        }
        var removed = new List<(long Id, string Text)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                removed.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }
        foreach (var row in removed)
        {
            Execute(db, tx, "INSERT INTO grams(grams,rowid,tokens) VALUES('delete',$id,$t)", ("$id", row.Id), ("$t", string.Join(' ', QueryPlan.Tokens(row.Text))));
        }
        Execute(db, tx, "DELETE FROM documents WHERE " + where, parameters);
        if (removed.Any(row => row.Text.Length > 0))
        {
            BumpSearchRevision(db, tx);
        }
    }
    private static void InsertDocument(SqliteConnection db, SqliteTransaction tx, string source, string path, long modified, Extracted doc)
    {
        var body = string.Join('\n', doc.Segments.Select(s => s.Text));
        var tokens = string.Join(' ', QueryPlan.Tokens(body));
        Execute(db, tx, "INSERT INTO documents(source,path,member,format,body,segments,modified,state,error) VALUES($s,$p,$member,$format,$body,$segments,$m,$state,$error)", ("$s", source), ("$p", path), ("$member", doc.Member), ("$format", doc.Format), ("$body", body), ("$segments", JsonSerializer.Serialize(doc.Segments)), ("$m", modified), ("$state", doc.State), ("$error", doc.Error));
        Execute(db, tx, "UPDATE documents SET prefilter=$filter WHERE id=last_insert_rowid()", ("$filter", tokens.Length == 0 ? 0 : 1));
        Execute(db, tx, "INSERT INTO grams(rowid,tokens) VALUES(last_insert_rowid(),$t)", ("$t", tokens));
    }
    public void Replace(string source, string path, long modified, long size, string generation, Extraction extraction)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        DeleteDocuments(db, tx, "source=$s AND path=$p", ("$s", source), ("$p", path));
        foreach (var doc in extraction.Documents)
        {
            InsertDocument(db, tx, source, path, modified, doc);
        }
        var problems = extraction.Documents.Where(d => d.State != "已索引").ToList();
        var fileState = problems.Count == 0 ? "已索引" : problems.Any(d => d.State == "失败") ? "失败" : problems[0].State;
        var error = string.Join("；", problems.Take(10).Select(d => d.Member + "：" + d.Error));
        Execute(db, tx, "INSERT INTO files VALUES($s,$p,$m,$z,$g,$state,$error) ON CONFLICT(source,path) DO UPDATE SET modified=$m,size=$z,generation=$g,state=$state,error=$error", ("$s", source), ("$p", path), ("$m", modified), ("$z", size), ("$g", generation), ("$state", fileState), ("$error", error));
        tx.Commit();
    }
    public void Failure(string source, string path, long modified, long size, string generation, string error)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Execute(db, tx, "UPDATE documents SET state='过期',error=$e,search_changed_revision=" + NextSearchRevision + " WHERE source=$s AND path=$p AND (state<>'过期' OR error<>$e)", ("$s", source), ("$p", path), ("$e", error));
        BumpSearchRevisionIfChanged(db, tx);
        Execute(db, tx, "INSERT INTO files VALUES($s,$p,$m,$z,$g,'失败',$e) ON CONFLICT(source,path) DO UPDATE SET modified=$m,size=$z,generation=$g,state='失败',error=$e", ("$s", source), ("$p", path), ("$m", modified), ("$z", size), ("$g", generation), ("$e", error));
        tx.Commit();
    }
    public void Reconcile(string source, string generation)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        DeleteDocuments(db, tx, "source=$s AND path IN (SELECT path FROM files WHERE source=$s AND generation<>$g)", ("$s", source), ("$g", generation));
        Execute(db, tx, "DELETE FROM files WHERE source=$s AND generation<>$g", ("$s", source), ("$g", generation));
        tx.Commit();
    }
    public void RemoveSource(string source)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        DeleteDocuments(db, tx, "source=$s", ("$s", source));
        Execute(db, tx, "DELETE FROM files WHERE source=$s", ("$s", source));
        tx.Commit();
    }
    public void RemovePath(string source, string path)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        const string condition = "source=$s AND (path=$p OR substr(path,1,length($p)+1)=$p||char(92))";
        DeleteDocuments(db, tx, condition, ("$s", source), ("$p", path));
        Execute(db, tx, "DELETE FROM files WHERE " + condition, ("$s", source), ("$p", path));
        tx.Commit();
    }
    public void MovePath(string source, string oldPath, string newPath)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        DeleteDocuments(db, tx, "source=$s AND (path=$p OR substr(path,1,length($p)+1)=$p||char(92))", ("$s", source), ("$p", newPath));
        Execute(db, tx, "DELETE FROM files WHERE source=$s AND (path=$p OR substr(path,1,length($p)+1)=$p||char(92))", ("$s", source), ("$p", newPath));
        foreach (var table in new[] { "files", "documents", "catalog" })
        {
            var revisionUpdate = table == "documents" ? ",search_changed_revision=" + NextSearchRevision : "";
            Execute(db, tx, "UPDATE " + table + " SET path=$new||substr(path,length($old)+1)" + revisionUpdate + " WHERE source=$s AND (path=$old OR substr(path,1,length($old)+1)=$old||char(92))", ("$s", source), ("$old", oldPath), ("$new", newPath));
            if (table == "documents")
            {
                BumpSearchRevisionIfChanged(db, tx);
            }
        }
        tx.Commit();
    }
    public (long Indexed, long Failed, List<Issue> Issues) Counts()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT (SELECT value FROM index_counts WHERE key='indexed'),(SELECT value FROM index_counts WHERE key='failed')";
        long indexed;
        long failed;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            indexed = reader.GetInt64(0);
            failed = reader.GetInt64(1);
        }
        return (indexed, failed, []);
    }
    public void Invalidate()
    {
        using var db = Open();
        Execute(db, null, "UPDATE files SET state='待重试'");
    }
    public void RetryTextLimited()
    {
        using var db = Open();
        Execute(db, null, """
            UPDATE files SET state='待重试' WHERE (source,path) IN (
                SELECT i.source,i.path FROM index_issues i
                WHERE EXISTS(SELECT 1 FROM documents d WHERE d.source=i.source AND d.path=i.path AND (d.error LIKE $text OR d.error LIKE $partial OR d.error IN ($sheet,$legacy)))
            ) AND state NOT IN ('已索引','待重试')
            """, ("$text", Extractor.TextLimitError + "%"), ("$partial", Extractor.PartialTextLimitError + "%"), ("$sheet", Extractor.SheetTextLimitError), ("$legacy", LegacyFilter.TextLimitError));
    }
    public Preview? GetPreview(long id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT path,member,state,error,modified,segments FROM documents WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(id, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), JsonSerializer.Deserialize<List<Segment>>(reader.GetString(5)) ?? []) : null;
    }
    public SearchResponse Search(SearchRequest request, CancellationToken token, Settings? settings = null)
    {
        token.ThrowIfCancellationRequested();
        settings ??= new Settings();
        var watch = Stopwatch.StartNew();
        var cursor = request.Paged ? request.Cursor : null;
        var previousMs = cursor?.ElapsedMs ?? 0;
        var previousHits = cursor?.Matched ?? 0;
        var budget = TimeSpan.FromSeconds(settings.SearchBudgetSeconds);
        var queryKey = request.Paged ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Request = request with { Cursor = null }, settings.RegexTimeoutMilliseconds, settings.SearchBudgetSeconds, settings.SearchResultCeiling })))) : "";
        if (cursor != null && (cursor.QueryKey != queryKey || previousMs < 0 || previousHits < 0 || cursor.Examined < previousHits || cursor.RegexTimeouts < 0 || cursor.RegexTimeouts > cursor.Examined || cursor.Id <= 0 || cursor.Id > cursor.MaxId))
        {
            throw new ArgumentException("分页条件已变化，请重新搜索。");
        }
        if (previousHits >= settings.SearchResultCeiling)
        {
            return new([], cursor?.Examined ?? 0, previousHits, true, "已达到整次搜索的结果上限。", previousMs);
        }
        var plan = new QueryPlan(request, settings.RegexTimeoutMilliseconds);
        var resultLimit = Math.Clamp(request.Limit, 1, settings.SearchResultCeiling - previousHits);
        using var db = Open();
        using var transaction = request.Paged ? db.BeginTransaction(deferred: true) : null;
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var revision = 0L;
        var maxId = 0L;
        var indexChanged = false;
        var where = new List<string> { "octet_length(d.body)>0" };
        if (request.Paged)
        {
            using var version = db.CreateCommand();
            version.Transaction = transaction;
            version.CommandText = "SELECT COALESCE((SELECT CAST(value AS INTEGER) FROM metadata WHERE key='search_revision'),0),COALESCE((SELECT seq FROM sqlite_sequence WHERE name='documents'),0)";
            using var snapshot = version.ExecuteReader();
            snapshot.Read();
            var currentRevision = snapshot.GetInt64(0);
            var currentMaxId = snapshot.GetInt64(1);
            revision = cursor?.Revision ?? currentRevision;
            maxId = cursor?.MaxId ?? currentMaxId;
            indexChanged = revision != currentRevision || maxId != currentMaxId;
            // 编号上界排除新记录，版本上界排除仍沿用原编号的改名或失效记录。
            where.Add("d.id<=$maxId AND d.search_changed_revision<=$searchRevision");
            command.Parameters.AddWithValue("$maxId", maxId);
            command.Parameters.AddWithValue("$searchRevision", revision);
        }
        var from = "documents d";
        if (plan.Candidate != null)
        {
            // 先合并倒排命中和必须精确扫描的文档，再按主键读文档元数据。
            from = """
                (SELECT rowid AS id FROM grams WHERE grams MATCH $match
                 UNION SELECT id FROM documents WHERE prefilter=0) candidates
                CROSS JOIN documents d ON d.id=candidates.id
                """;
            command.Parameters.AddWithValue("$match", plan.Candidate);
        }
        if (request.SourceId.Length > 0)
        {
            where.Add("d.source=$s");
            command.Parameters.AddWithValue("$s", request.SourceId);
        }
        if (request.Extension.Length > 0)
        {
            where.Add("d.format=$f");
            command.Parameters.AddWithValue("$f", request.Extension.TrimStart('.').ToLowerInvariant());
        }
        if (request.PathFilter.Length > 0)
        {
            where.Add("instr(lower(d.path),lower($p))>0");
            command.Parameters.AddWithValue("$p", request.PathFilter);
        }
        var order = request.Sort == "修改时间" ? "d.modified DESC,d.id" : request.Sort == "文件名" ? "d.path COLLATE NOCASE,d.member,d.id" : "d.id DESC";
        if (cursor != null)
        {
            where.Add(request.Sort switch
            {
                "修改时间" => "(d.modified<$cursorModified OR (d.modified=$cursorModified AND d.id>$cursorId))",
                "文件名" => "(d.path COLLATE NOCASE,d.member,d.id)>($cursorPath,$cursorMember,$cursorId)",
                _ => "d.id<$cursorId"
            });
            command.Parameters.AddWithValue("$cursorId", cursor.Id);
            if (request.Sort == "修改时间")
            {
                command.Parameters.AddWithValue("$cursorModified", cursor.Modified);
            }
            if (request.Sort == "文件名")
            {
                command.Parameters.AddWithValue("$cursorPath", cursor.Path);
                command.Parameters.AddWithValue("$cursorMember", cursor.Member);
            }
        }
        command.CommandText = "SELECT d.id FROM " + from + " WHERE " + string.Join(" AND ", where) + " ORDER BY " + order;
        using var content = db.CreateCommand();
        content.Transaction = transaction;
        content.CommandText = "SELECT id,path,member,format,body,segments,modified,state,error FROM documents WHERE id=$id";
        var documentId = content.Parameters.Add("$id", SqliteType.Integer);
        var hits = new List<Hit>();
        var examined = cursor?.Examined ?? 0;
        long matched = previousHits;
        var timeLimited = false;
        var resultLimited = false;
        var more = false;
        (long Id, long Modified, string Path, string Member)? lastExamined = null;
        var timedOut = cursor?.RegexTimeouts ?? 0;
        var handle = db.Handle!;
        raw.sqlite3_progress_handler(handle, 1024, _ => token.IsCancellationRequested || watch.Elapsed >= budget ? 1 : 0, null);
        try
        {
            using var registration = token.Register(() => raw.sqlite3_interrupt(handle));
            using var candidates = command.ExecuteReader();
            while (candidates.Read())
            {
                token.ThrowIfCancellationRequested();
                if (watch.Elapsed >= budget)
                {
                    timeLimited = true;
                    break;
                }
                documentId.Value = candidates.GetInt64(0);
                using var reader = content.ExecuteReader();
                if (!reader.Read())
                    continue;
                var body = reader.GetString(4);
                examined++;
                if (request.Paged)
                {
                    // 超时后从最后核对过的候选续查，也跳过已经排除的候选。
                    lastExamined = (reader.GetInt64(0), reader.GetInt64(6), reader.GetString(1), reader.GetString(2));
                }
                (bool Matched, int Start, int Length) result;
                try
                {
                    result = reader.GetString(8).Contains(Extractor.FragmentError, StringComparison.Ordinal) ? plan.MatchFragments(JsonSerializer.Deserialize<List<Segment>>(reader.GetString(5)) ?? []) : plan.Match(body);
                }
                catch (RegexMatchTimeoutException)
                {
                    timedOut++;
                    continue;
                }
                if (!result.Matched)
                    continue;
                matched++;
                var segments = JsonSerializer.Deserialize<List<Segment>>(reader.GetString(5)) ?? [];
                var offset = 0;
                var location = "全文";
                foreach (var segment in segments)
                {
                    if (result.Start < offset + segment.Text.Length + 1)
                    {
                        location = segment.Location;
                        break;
                    }
                    offset += segment.Text.Length + 1;
                }
                var start = Math.Max(0, result.Start - 70);
                var snippet = body.Substring(start, Math.Min(260, body.Length - start));
                var path = reader.GetString(1);
                var member = reader.GetString(2);
                hits.Add(new(reader.GetInt64(0), System.IO.Path.GetFileName(member.Length > 0 ? member : path), path, member, reader.GetString(3), location, snippet, result.Start - start, Math.Min(result.Length, Math.Max(0, snippet.Length - (result.Start - start))), reader.GetInt64(6), reader.GetString(7)));
                if (hits.Count >= resultLimit)
                {
                    if (request.Paged)
                    {
                        // 只确认是否还有候选，下一页再核对正文。
                        more = candidates.Read();
                    }
                    else
                    {
                        resultLimited = true;
                    }
                    break;
                }
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT)
        {
            token.ThrowIfCancellationRequested();
            if (watch.Elapsed < budget)
                throw;
            timeLimited = true;
        }
        finally
        {
            raw.sqlite3_progress_handler(handle, 0, null, null);
        }
        token.ThrowIfCancellationRequested();
        var pageElapsedMs = (long)Math.Ceiling(watch.Elapsed.TotalMilliseconds);
        var elapsed = previousMs + pageElapsedMs;
        timeLimited |= more && pageElapsedMs >= budget.TotalMilliseconds;
        more |= timeLimited;
        resultLimited |= request.Paged && more && matched >= settings.SearchResultCeiling;
        var next = request.Paged && more && !resultLimited && lastExamined is { } last
            ? new SearchCursor(queryKey, revision, maxId, last.Id, last.Modified, last.Path, last.Member, examined, (int)matched, timedOut, elapsed)
            : null;
        var warning = timeLimited ? next != null ? "本页搜索时间达到上限，可点击「下一页」继续。" : request.Paged ? "本页搜索时间达到上限，显示的是部分结果。" : "搜索时间达到上限，显示的是部分结果。" : "";
        if (resultLimited)
        {
            warning += "结果数量达到上限，显示的是部分结果。";
        }
        if (timedOut > 0)
        {
            warning += $" {timedOut} 个文档正则超时，结果不完整。";
        }
        if (request.Regex)
        {
            warning += plan.Candidate == null ? " 此正则无法安全生成索引条件，使用精确扫描。" : " 正则已使用必含文字索引加速。";
        }
        if (indexChanged)
        {
            warning += (warning.Length == 0 ? "" : "\n") + (next != null ? "索引已更新，可继续翻页。重新搜索可查看最新结果。" : "索引已更新。重新搜索可查看最新结果。");
        }
        var limited = timeLimited || resultLimited || timedOut > 0 || indexChanged;
        return new(hits, examined, matched, limited, warning, elapsed, next, request.Paged && !more && !limited ? matched : null, pageElapsedMs);
    }
}
