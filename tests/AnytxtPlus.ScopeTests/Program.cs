using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using AnytxtPlus.Core;
using Microsoft.Data.Sqlite;

var root = Path.Combine(Environment.CurrentDirectory, "artifacts", "scope-tests", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
var samples = Path.Combine(root, "samples");
Directory.CreateDirectory(samples);
var text = Path.Combine(samples, "unchanged.txt");
var csv = Path.Combine(samples, "unchanged.csv");
File.WriteAllText(text, "UnchangedTextNeedle", new UTF8Encoding(false));
File.WriteAllText(csv, "UnchangedCsvNeedle", new UTF8Encoding(false));
var zip = Path.Combine(samples, "members.zip");
using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
{
    using var writer = new StreamWriter(archive.CreateEntry("inside.csv").Open(), new UTF8Encoding(false));
    writer.Write("ArchivedCsvNeedle");
}
var stamp = File.GetLastWriteTimeUtc(text);
var profile = new Profile(Path.Combine(root, "profile"));
var settings = new Settings { ExclusionsVersion = 1, Ocr = false, MaxFileBytes = 4096, MaxTextChars = 1024, Extensions = ["txt", "zip"], Sources = [new("scope", samples, Excludes: "*.txt")] };
profile.Save(settings);
var hostPath = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Environment.CurrentDirectory, "src/AnytxtPlus.Host/bin/Debug/net10.0-windows10.0.19041.0/AnytxtPlus.Host.exe");
var start = new ProcessStartInfo(hostPath) { UseShellExecute = false, CreateNoWindow = true };
start.ArgumentList.Add("--profile");
start.ArgumentList.Add(profile.Root);
using var process = Process.Start(start)!;
var client = new PipeClient(profile);
var passed = 0;
void Check(bool value, string name)
{
    if (!value)
        throw new InvalidOperationException(name);
    passed++;
    Console.WriteLine("通过：" + name);
}
async Task Wait(Func<Task<bool>> predicate, string name)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed.TotalSeconds < 90)
    {
        try
        {
            if (await predicate())
            {
                Check(true, name);
                return;
            }
        }
        catch (TimeoutException) { }
        await Task.Delay(250);
    }
    throw new TimeoutException(name);
}
async Task<long> Hits(string query) => (await client.Call<SearchResponse>("search", new SearchRequest(query))).Hits.Count;
try
{
    await Wait(async () => { var state = await client.Call<IndexStatus>("status"); return state.Monitors?.Any(m => m.State == "监控中") == true && !state.Discovering && state.Pending == 0; }, "默认后缀和排除规则首次范围核对结束");
    Check(await Hits("UnchangedTextNeedle") == 0 && await Hits("UnchangedCsvNeedle") == 0 && await Hits("ArchivedCsvNeedle") == 0, "排除文件、未选择后缀和归档成员均不索引");
    settings = settings with
    {
        Sources = [settings.Sources[0] with { Excludes = "" }]
    };
    await client.Call<bool>("save", settings);
    await Wait(async () => await Hits("UnchangedTextNeedle") == 1, "撤销排除规则后未修改的文件重新进入索引");
    Check(File.GetLastWriteTimeUtc(text) == stamp, "重新收录没有修改源文件");
    settings = settings with
    {
        Extensions = ["txt", "csv", "zip"]
    };
    await client.Call<bool>("save", settings);
    await Wait(async () => await Hits("UnchangedCsvNeedle") == 1 && await Hits("ArchivedCsvNeedle") == 1, "全局启用后缀后原文件和未变化归档成员重新收录");
    var textLimitedPath = Path.Combine(samples, "text-limit.csv");
    var byteLimitedPath = Path.Combine(samples, "byte-limit.csv");
    File.WriteAllText(textLimitedPath, "CsvPrefixNeedle" + new string('t', 1560) + "CsvPlainTextBudgetRecoveredNeedle");
    File.WriteAllText(byteLimitedPath, new string('b', 5000) + "ByteLimitStillAppliesNeedle");
    using (var archive = ZipFile.Open(Path.Combine(samples, "text-budget.zip"), ZipArchiveMode.Create))
    {
        using (var first = new StreamWriter(archive.CreateEntry("first.csv").Open()))
            first.Write("ArchiveFirstMemberNeedle");
        using var last = new StreamWriter(archive.CreateEntry("last.csv").Open());
        last.Write("ArchivePrefixNeedle" + new string('a', 1560) + "ArchiveTextLimitRecoveredNeedle");
    }
    await Wait(async () =>
    {
        var issues = await client.Call<IndexPage>("issues", new IndexPageRequest());
        return issues.Items.Any(item => item.Path == textLimitedPath && item.Error.Contains("文字总量")) &&
               issues.Items.Any(item => item.Path == byteLimitedPath && item.Error.Contains("单文件大小")) &&
               issues.Items.Any(item => item.Path.EndsWith("text-budget.zip") && item.Error.Contains("文字总量")) &&
               await Hits("ArchiveFirstMemberNeedle") == 1 && (await client.Call<IndexStatus>("status")).Pending == 0;
    }, "文字限额、字节限额及归档部分收录分别登记");
    var prefixHit = (await client.Call<SearchResponse>("search", new SearchRequest("CsvPrefixNeedle"))).Hits.Single();
    var prefixPreview = await client.Call<Preview>("preview", prefixHit.Id);
    Check(prefixHit.State == "部分索引" && prefixPreview.Segments.Single().Text.Length == 1024 && prefixPreview.Error.Contains("已收录前段") && await Hits("CsvPlainTextBudgetRecoveredNeedle") == 0, "超长文本仅收录可搜索和预览的前段");
    var archivePrefix = (await client.Call<SearchResponse>("search", new SearchRequest("ArchivePrefixNeedle"))).Hits.Single();
    var archivePreview = await client.Call<Preview>("preview", archivePrefix.Id);
    Check(archivePrefix.State == "部分索引" && archivePrefix.Member == "last.csv" && archivePreview.Segments.Single().Text.Length == 1024 - "ArchiveFirstMemberNeedle".Length && await Hits("ArchiveTextLimitRecoveredNeedle") == 0, "归档成员共享上限并保留末个成员的可搜索前段");
    var normalId = (await client.Call<SearchResponse>("search", new SearchRequest("UnchangedCsvNeedle"))).Hits.Single().Id;
    var checksBeforeRaise = (await client.Call<IndexStatus>("status")).Baselines;
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = profile.Database, Mode = SqliteOpenMode.ReadOnly }.ToString()))
    {
        db.Open();
        using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT id FROM documents WHERE path=$path";
        lookup.Parameters.AddWithValue("$path", byteLimitedPath);
        var byteLimitedId = (long)lookup.ExecuteScalar()!;
        settings = settings with { MaxTextChars = 2048 };
        await client.Call<bool>("save", settings);
        await Wait(async () => await Hits("CsvPlainTextBudgetRecoveredNeedle") == 1 && await Hits("ArchiveTextLimitRecoveredNeedle") == 1 && (await client.Call<IndexStatus>("status")).Pending == 0, "提高文字上限只补录受影响文件和归档成员");
        Check((await client.Call<SearchResponse>("search", new SearchRequest("UnchangedCsvNeedle"))).Hits.Single().Id == normalId && (long)lookup.ExecuteScalar()! == byteLimitedId, "已完成文件及仅触发字节上限的文件没有重建");
        Check((await client.Call<IndexStatus>("status")).Baselines == checksBeforeRaise, "单独提高文字上限不重新核对主文件表");
    }
    settings = settings with { SearchResultLimit = 1, SearchResultCeiling = 2, SearchBudgetSeconds = 12 };
    await client.Call<bool>("save", settings);
    var limitedSearch = await client.Call<SearchResponse>("search", new SearchRequest("Needle", Limit: 5000));
    Check(limitedSearch.Hits.Count == 2 && limitedSearch.Limited, "后台搜索按保存的结果上限截断超额请求");
    Check((await client.Call<SearchResponse>("search", new SearchRequest("UnchangedCsvNeedle"))).Hits.Single().Id == normalId && (await client.Call<IndexStatus>("status")).Pending == 0, "修改搜索参数保留现有索引和空闲队列");

    var archiveId = (await client.Call<SearchResponse>("search", new SearchRequest("ArchivedCsvNeedle"))).Hits.Single().Id;
    var passwordBaselines = (await client.Call<IndexStatus>("status")).Baselines;
    var changePassword = new ArchivePassword(zip, "scope-test-password");
    Check(await client.Call<bool>("password", changePassword), "保存新密码为对应归档排队");
    await Wait(async () => (await client.Call<SearchResponse>("search", new SearchRequest("ArchivedCsvNeedle"))).Hits.Single().Id != archiveId && (await client.Call<IndexStatus>("status")).Pending == 0, "密码变更只触发对应归档重新提取");
    Check((await client.Call<SearchResponse>("search", new SearchRequest("UnchangedCsvNeedle"))).Hits.Single().Id == normalId && (await client.Call<IndexStatus>("status")).Baselines == passwordBaselines, "保存密码不重建其他文档或触发主文件表核对");
    Check(!await client.Call<bool>("password", changePassword) && (await client.Call<IndexStatus>("status")).Pending == 0, "重复保存相同密码不重新排队");
    settings = settings with
    {
        Sources = [settings.Sources[0] with { Extensions = ["csv"] }]
    };
    await client.Call<bool>("save", settings);
    await Wait(async () => await Hits("UnchangedCsvNeedle") == 1 && await Hits("UnchangedTextNeedle") == 0 && await Hits("ArchivedCsvNeedle") == 0, "来源后缀覆盖全局并移除新禁止格式的旧索引");
    await Wait(async () => (await client.Call<IndexStatus>("status")).Pending == 0, "范围变更任务已经结算");
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = profile.Database, DefaultTimeout = 5 }.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TRIGGER test_completion_failure BEFORE DELETE ON jobs WHEN old.path LIKE '%bug-a-blocked.csv' BEGIN SELECT RAISE(ABORT, 'test completion failure'); END";
        command.ExecuteNonQuery();
        File.WriteAllText(Path.Combine(samples, "bug-a-blocked.csv"), "BugACommittedNeedle", new UTF8Encoding(false));
        await Wait(async () =>
        {
            var status = await client.Call<IndexStatus>("status");
            return status.Recovering && status.Pending > 0 && status.Message.Contains("结算索引队列失败") && await Hits("BugACommittedNeedle") == 1;
        }, "正文提交后队列结算失败，后台报告恢复状态，已提交正文可搜索");
        command.CommandText = "SELECT MAX(id) FROM documents WHERE path LIKE '%bug-a-blocked.csv'";
        var committedId = (long)command.ExecuteScalar()!;
        using (var writeLock = db.BeginTransaction())
        {
            await Wait(async () =>
            {
                var status = await client.Call<IndexStatus>("status");
                return status.Recovering && status.Message.Contains("结算索引队列失败，正在重试：SQLite Error 5");
            }, "外部 SQLite 写事务造成真实写锁，后台保留任务并显示结算重试");
            using var unblock = db.CreateCommand();
            unblock.Transaction = writeLock;
            unblock.CommandText = "DROP TRIGGER test_completion_failure";
            unblock.ExecuteNonQuery();
            writeLock.Commit();
        }
        await Wait(async () =>
        {
            var status = await client.Call<IndexStatus>("status");
            return !status.Recovering && status.Pending == 0 && status.Workers?.Count == 0;
        }, "解除写锁后后台自动完成结算，清除工作线程恢复状态");
        Check((long)command.ExecuteScalar()! == committedId && await Hits("BugACommittedNeedle") == 1, "重试结算未重提取正文或生成新的文档记录");
        File.WriteAllText(Path.Combine(samples, "bug-a-followup.csv"), "BugAFollowupNeedle", new UTF8Encoding(false));
        await Wait(async () => (await client.Call<IndexStatus>("status")).Pending == 0 && await Hits("BugAFollowupNeedle") == 1, "恢复后继续索引新文件");
        var lockedPath = Path.Combine(samples, "exclusive.csv");
        File.WriteAllText(lockedPath, "ExclusiveFileNeedle", new UTF8Encoding(false));
        await Wait(async () => (await client.Call<IndexStatus>("status")).Pending == 0 && await Hits("ExclusiveFileNeedle") == 1, "占用测试文件已建立正文索引");
        async Task<IndexRecord?> LockedIssue() => (await client.Call<IndexPage>("issues", new IndexPageRequest())).Items.SingleOrDefault(item => item.Path == lockedPath);
        using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            new ChangeStore(profile).Enqueue("scope", lockedPath);
            command.Parameters.AddWithValue("$path", lockedPath);
            var attempt = command.Parameters.Add("$attempt", SqliteType.Integer);
            foreach (var (number, seconds) in new[] { (1, 30), (2, 120), (3, 600) })
            {
                await Wait(async () =>
                {
                    if (await LockedIssue() is not { Queued: true } problem || !problem.Error.Contains("占用"))
                        return false;
                    var remaining = problem.RetryAt - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    return remaining <= seconds * 1000 && remaining > (seconds - 8) * 1000;
                }, $"独占文件第 {number} 次自动重试延迟 {seconds} 秒");
                command.CommandText = "UPDATE jobs SET retry=1 WHERE path=$path AND state=0 AND attempts=$attempt";
                attempt.Value = number;
                if (command.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("无法推进隔离测试的重试时钟。");
            }
            await Wait(async () => await LockedIssue() is { Queued: false } problem && problem.Error.Contains("占用"), "达到自动重试上限后保留问题且释放队列");
            Check(await Hits("ExclusiveFileNeedle") == 1, "独占期间保留旧正文索引");
        }
        var lockedIssue = (await LockedIssue())!;
        Check(await client.Call<int>("retryIssues", new[] { new IssueKey(lockedIssue.Source, lockedIssue.Path, lockedIssue.Id) }) == 1, "问题文件窗口接口可手动重试");
        await Wait(async () => await LockedIssue() == null && await Hits("ExclusiveFileNeedle") == 1, "解除独占后手动重试成功并移出问题列表");
        var history = await client.Call<IndexPage>("history", new IndexPageRequest());
        Check(history.Items.Any(item => item.Path == lockedPath && item.State == "已索引"), "重试成功写入持久完成历史");
    }
    await Wait(async () => (await client.Call<IndexStatus>("status")).Pending == 0, "批量重试验证前原任务已结算");
    Check(await client.Call<bool>("pause", true), "暂停隔离索引以核对批量入队");
    var bulkStore = new IndexStore(profile);
    bulkStore.ClearIssues();
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = profile.Database, DefaultTimeout = 5 }.ToString()))
    {
        db.Open();
        using var seed = db.CreateCommand();
        seed.Parameters.AddWithValue("$root", samples + Path.DirectorySeparatorChar);
        seed.Parameters.AddWithValue("$outside", Path.Combine(root, "outside.csv"));
        seed.CommandText = """
            WITH RECURSIVE nums(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM nums WHERE n<7)
            INSERT INTO files(source,path,modified,size,generation,state,error) SELECT 'scope',$root||'bulk-viewed-'||n||'.csv',1,1,'live','失败','旧问题' FROM nums;
            """;
        seed.ExecuteNonQuery();
        bulkStore.ClearIssues();
        seed.CommandText = """
            WITH RECURSIVE nums(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM nums WHERE n<135)
            INSERT INTO files(source,path,modified,size,generation,state,error) SELECT 'scope',$root||'bulk-unread-'||n||'.csv',1,1,'live',CASE n%3 WHEN 0 THEN '需密码' WHEN 1 THEN '失败' ELSE '受限' END,CASE WHEN n=3 THEN '新问题%_Cased' ELSE '新问题' END FROM nums;
            INSERT INTO files VALUES ('scope',$root||'excluded.txt',1,1,'live','失败','后缀已排除'),('scope',$outside,1,1,'live','失败','不在来源内');
            INSERT INTO jobs(source,path,revision,force,state,retry,attempts) VALUES
            ('scope',$root||'bulk-unread-1.csv','active-test',1,1,0,0),('scope',$root||'bulk-unread-2.csv','scheduled-test',1,0,4102444800000,2);
            """;
        seed.ExecuteNonQuery();
        var unread = await client.Call<IndexPage>("issues", new IndexPageRequest());
        Check(unread.Items.Count == 80 && unread.More && unread.Total == 137, "批量重试样本跨多个写入批次并保留已查看问题");
        var matched = await client.Call<IndexPage>("issues", new IndexPageRequest(Keyword: "BULK-UNREAD-"));
        var last = await client.Call<IndexPage>("issues", new IndexPageRequest(matched.Items[^1].Id, Keyword: "bulk-unread-"));
        Check(matched.Total == 135 && matched.Items.Count == 80 && last.Items.Count == 55 && !last.More && !matched.Items.Intersect(last.Items).Any(), "问题关键词跨页匹配且计数准确");
        Check((await client.Call<IndexPage>("issues", new IndexPageRequest(Keyword: "旧问题"))).Total == 0 && (await client.Call<IndexPage>("issues", new IndexPageRequest(IncludeViewed: true, Keyword: "旧问题"))).Total == 7, "问题描述搜索遵循已查看范围");
        Check((await client.Call<IndexPage>("issues", new IndexPageRequest(Keyword: "需密码"))).Total == 45 && (await client.Call<IndexPage>("issues", new IndexPageRequest(Keyword: "%_cAsEd"))).Total == 1, "支持按状态筛选且通配字符按字面匹配");
        var hiddenRetry = await client.Call<RetryAllIssuesResult>("retryMatchingIssues", new RetryAllIssuesRequest(Keyword: "旧问题"));
        var viewedRetry = await client.Call<RetryAllIssuesResult>("retryMatchingIssues", new RetryAllIssuesRequest(IncludeViewed: true, Keyword: "旧问题"));
        Check(hiddenRetry == new RetryAllIssuesResult(0, 0) && viewedRetry == new RetryAllIssuesResult(7, 0), "重试匹配遵循查看范围且跳过其他可重试文件");
        var unreadRetry = await client.Call<RetryAllIssuesResult>("retryMatchingIssues", new RetryAllIssuesRequest(Keyword: "新问题"));
        Check(unreadRetry == new RetryAllIssuesResult(133, 2), "全部匹配只统计命中文件并跨页排队");
        var remainingRetry = await client.Call<RetryAllIssuesResult>("retryAllIssues", new RetryAllIssuesRequest());
        Check(remainingRetry == new RetryAllIssuesResult(0, 137), "空关键词覆盖所有未查看记录且跳过不符合范围的文件");
        var beforeViewed = await client.Call<IndexPage>("issues", new IndexPageRequest(IncludeViewed: true));
        var allRetry = await client.Call<RetryAllIssuesResult>("retryAllIssues", new RetryAllIssuesRequest(IncludeViewed: true));
        // 之前验证的超限 CSV 也在已查看范围内，与七条专用样本一起排队。
        Check(allRetry.Queued == 1 && allRetry.Skipped == beforeViewed.Total - 1, "全部重试补充此前关键词未命中的已查看文件");
        seed.CommandText = "SELECT count(*) FROM jobs WHERE path LIKE '%bulk-viewed-%'";
        Check((long)seed.ExecuteScalar()! == 7, "七条已查看样本全部进入重试队列");
        seed.CommandText = "SELECT count(*) FROM jobs WHERE (revision='active-test' AND state=1) OR (revision='scheduled-test' AND state=0 AND retry=4102444800000 AND attempts=2)";
        Check((long)seed.ExecuteScalar()! == 2, "全部重试保留进行中的任务和自动重试时间");
        var again = await client.Call<RetryAllIssuesResult>("retryAllIssues", new RetryAllIssuesRequest(IncludeViewed: true));
        Check(again.Queued == 0 && again.Skipped == beforeViewed.Total, "重复点击全部重试不会重复排队");
    }
    settings = settings with
    {
        Sources = []
    };
    await client.Call<bool>("save", settings);
    await Task.Delay(1000);
    var removed = await client.Call<IndexStatus>("status");
    Check(removed.Pending == 0 && removed.Indexed == 0 && removed.Failed == 0 && removed.Discovered == 0 && removed.Workers?.Count == 0, "移除来源后当前任务、索引、错误和计数全部清空");
    Check(File.Exists(text) && File.Exists(csv) && File.Exists(zip), "移除索引来源保留全部源文件");
    Console.WriteLine($"范围验证全部通过：{passed}；{root}");
}
finally
{
    await client.Call<bool>("stop");
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
}
