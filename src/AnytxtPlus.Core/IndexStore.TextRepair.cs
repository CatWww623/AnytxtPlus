using Microsoft.Data.Sqlite;

namespace AnytxtPlus.Core;

public sealed partial class IndexStore
{
    private static Dictionary<string,long> EligibleMembers(SqliteConnection db, SqliteTransaction? tx, TextRepairRequest request)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT d.member,MIN(d.id) FROM documents d JOIN files f ON f.source=d.source AND f.path=d.path
            WHERE d.source=$s AND d.path=$p AND f.modified=$m AND f.size=$z
            GROUP BY d.member HAVING count(*)=1 AND d.modified=$m AND d.body='' AND d.state='失败' AND (($stream=1 AND d.format IN ('bz2','gz') AND instr(d.error,'Cannot determine compressed stream type')>0) OR ($stream=0 AND $legacy=0 AND instr(d.error,'DecoderFallbackException')=1) OR ($legacy=1 AND d.format='doc' AND instr(d.error,'内容过滤器')>0))
            """;
        command.Parameters.AddWithValue("$s", request.Source);
        command.Parameters.AddWithValue("$p", request.Path);
        command.Parameters.AddWithValue("$stream", request.CompressedMember ? 1 : 0);
        command.Parameters.AddWithValue("$legacy", request.LegacyDocument ? 1 : 0);
        command.Parameters.AddWithValue("$m", request.Modified);
        command.Parameters.AddWithValue("$z", request.Size);
        var targets = request.Documents.ToDictionary(d => d.Member, d => d.Id, StringComparer.Ordinal);
        var eligible = new Dictionary<string,long>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            var id = reader.GetInt64(1);
            if (targets.TryGetValue(name, out var expected) && expected == id)
            {
                eligible.Add(name, id);
            }
        }
        return eligible;
    }
    internal string[] FailedMembers(TextRepairRequest request)
    {
        using var db = Open();
        return EligibleMembers(db, null, request).Keys.ToArray();
    }
    internal int RepairMembers(TextRepairRequest request, Extraction extraction, int limit, int documentLimit)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        var eligible = EligibleMembers(db, tx, request);
        var changed = 0;
        var limited = 0;
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$s", request.Source);
        command.Parameters.AddWithValue("$p", request.Path);
        command.CommandText = "SELECT body,json_array_length(segments) FROM documents WHERE source=$s AND path=$p AND body<>''";
        var used = 0;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                used = (int)Math.Min(limit, (long)used + reader.GetString(0).Length - Math.Max(0, reader.GetInt32(1) - 1));
            }
        }
        if (request.CompressedMember)
        {
            command.CommandText = "SELECT member FROM documents WHERE source=$s AND path=$p";
            var names = new HashSet<string>(StringComparer.Ordinal);
            var count = 0;
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    count++;
                    names.Add(reader.GetString(0));
                }
            }
            foreach (var (member, id) in eligible)
            {
                var prefix = member + " ! ";
                var selected = extraction.Documents.Where(d => d.Member == member || d.Member.StartsWith(prefix, StringComparison.Ordinal)).ToList();
                if (selected.Count == 0 || count - 1L + selected.Count > documentLimit || selected.Any(d => d.State != "已索引" || d.Member != member && names.Contains(d.Member)) || selected.Select(d => d.Member).Distinct(StringComparer.Ordinal).Count() != selected.Count)
                {
                    continue;
                }
                var next = used;
                var fitted = new List<Extracted>();
                foreach (var doc in selected)
                {
                    fitted.Add(Extractor.FitText(doc, limit, ref next));
                }
                if (fitted.Any(d => d.State != "已索引"))
                {
                    continue;
                }
                DeleteDocuments(db, tx, "id=$id", ("$id", id));
                foreach (var doc in fitted)
                {
                    InsertDocument(db, tx, request.Source, request.Path, request.Modified, doc);
                    names.Add(doc.Member);
                }
                count += fitted.Count - 1;
                used = next;
                changed++;
            }
        }
        foreach (var group in extraction.Documents.Where(_ => !request.CompressedMember).GroupBy(d => d.Member, StringComparer.Ordinal))
        {
            if (group.Count() != 1 || !eligible.TryGetValue(group.Key, out var id))
            {
                continue;
            }
            var extracted = group.First();
            var doc = Fit(extracted);
            if (doc == null)
            {
                if (used >= limit && extracted.Segments.Any(s => s.Text.Length > 0))
                {
                    Execute(db, tx, "UPDATE documents SET state='受限',error=$e WHERE id=$id", ("$e", Extractor.TextLimitError), ("$id", id));
                    limited++;
                }
                continue;
            }
            DeleteDocuments(db, tx, "id=$id", ("$id", id));
            InsertDocument(db, tx, request.Source, request.Path, request.Modified, doc);
            changed++;
        }
        if (changed + limited > 0)
        {
            command.CommandText = """
                SELECT member,state,error FROM documents WHERE source=$s AND path=$p AND state<>'已索引' ORDER BY id
                """;
            var state = "已索引";
            var errors = new List<string>();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var current = reader.GetString(1);
                    if (state == "已索引" || current == "失败")
                    {
                        state = current;
                    }
                    if (errors.Count < 10)
                    {
                        errors.Add(reader.GetString(0) + "：" + reader.GetString(2));
                    }
                }
            }
            Execute(db, tx, "UPDATE files SET state=$state,error=$e WHERE source=$s AND path=$p", ("$state", state), ("$e", string.Join('；', errors)), ("$s", request.Source), ("$p", request.Path));
        }
        tx.Commit();
        return changed;

        Extracted? Fit(Extracted doc)
        {
            if (doc.State is not ("已索引" or "部分索引") || !doc.Segments.Any(s => s.Text.Length > 0))
            {
                return null;
            }
            var next = used;
            doc = Extractor.FitText(doc, limit, ref next);
            if (doc.State == "受限" || (!request.AllowPartial && doc.State != "已索引"))
            {
                return null;
            }
            used = next;
            return doc;
        }
    }
}
