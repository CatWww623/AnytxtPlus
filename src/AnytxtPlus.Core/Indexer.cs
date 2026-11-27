using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace AnytxtPlus.Core;

public sealed class Indexer : IDisposable
{
    private readonly Profile profile;
    private readonly IndexStore store;
    private readonly ChangeStore changes;
    private readonly string hostPath;
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly object recognitionLock = new();
    private TaskCompletionSource recognitionChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int activeRecognition;
    private readonly SemaphoreSlim workSignal = new(0, 8);
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly ConcurrentDictionary<string, (string Source, string Path)> notifications = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, WorkerProgress> workers = new();
    private readonly ConcurrentDictionary<int, string> workerErrors = new();
    private static readonly TimeSpan[] FileRetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];
    private sealed class TransientFileException(string message) : IOException(message);
    private readonly ConcurrentDictionary<string, string> watcherErrors = new();
    private Settings settings;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> scopes = new();
    private readonly Dictionary<string, string> policies = [];
    private bool sourcesAudited;
    private volatile bool watchersDirty = true;
    private volatile bool paused;
    private volatile bool running;
    private volatile bool discovering;
    private volatile bool requested;
    private string current = "";
    private string message = "等待索引目录";
    private long discovered;
    private long processed;
    private long unchanged;
    private long succeeded;
    private long failed;
    private long baselineCount;
    public Indexer(Profile profile, string hostPath)
    {
        this.profile = profile;
        store = new(profile);
        changes = new(profile);
        changes.Recover();
        store.UpgradeRecognition(PaddleTextRecognizer.Revision);
        settings = new();
        var loaded = profile.Load();
        profile.Save(loaded);
        ApplySettings(loaded);
        this.hostPath = hostPath;
        changes.QueueIncompleteWizNotes(loaded);
    }
    public void ApplySettings(Settings updated, bool retryTextLimited = false)
    {
        writer.Wait();
        var changed = false;
        try
        {
            foreach (var id in policies.Keys.Union(sourcesAudited ? [] : changes.Sources()).Distinct().ToList())
            {
                var source = updated.Sources.FirstOrDefault(s => s.Id == id && s.Enabled);
                var revision = source == null ? "" : IndexFormats.Fingerprint(updated, source);
                if (source != null && !policies.ContainsKey(id))
                    continue;
                if (source != null && policies.TryGetValue(id, out var old) && old == revision)
                    continue;
                if (source != null && policies.TryGetValue(id, out var prior) && IndexFormats.OnlyAddedWizNotes(updated, source, prior))
                {
                    policies[id] = revision;
                    changed = true;
                    continue;
                }
                changes.RemoveSource(id);
                if (scopes.TryRemove(id, out var cancellation))
                    cancellation.Cancel();
                policies.Remove(id);
                if (source == null)
                    store.RemoveSource(id);
                changed = true;
            }
            if (retryTextLimited)
                store.RetryTextLimited();
            sourcesAudited = true;
            lock (recognitionLock)
            {
                var concurrencyChanged = settings.OcrConcurrency != updated.OcrConcurrency;
                settings = updated;
                if (concurrencyChanged)
                    WakeRecognition();
            }
            foreach (var source in updated.Sources.Where(s => s.Enabled))
            {
                if (scopes.ContainsKey(source.Id))
                    continue;
                scopes[source.Id] = new CancellationTokenSource();
                policies[source.Id] = IndexFormats.Fingerprint(updated, source);
                changed = true;
            }
            if (changed)
            {
                watchersDirty = true;
                notifications.Clear();
                Interlocked.Exchange(ref discovered, 0);
                Interlocked.Exchange(ref processed, 0);
                Interlocked.Exchange(ref succeeded, 0);
                Interlocked.Exchange(ref unchanged, 0);
                Interlocked.Exchange(ref failed, 0);
            }
        }
        finally
        {
            writer.Release();
        }
        if (changed || retryTextLimited)
            Wake();
    }
    private CancellationToken ScopeToken(string id)
    {
        return scopes.TryGetValue(id, out var scope) ? scope.Token : new CancellationToken(true);
    }
    private void CommitScope(Source source, CancellationToken token, Action action)
    {
        writer.Wait(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!settings.Sources.Any(s => s.Id == source.Id && s.Enabled))
                throw new OperationCanceledException(token);
            action();
        }
        finally
        {
            writer.Release();
        }
    }
    public void Wake()
    {
        if (signal.CurrentCount == 0)
        {
            try
            {
                signal.Release();
            }
            catch (SemaphoreFullException) { }
        }
    }
    public void RequestScan()
    {
        requested = !discovering;
        Wake();
    }
    public void Pause(bool value)
    {
        paused = value;
        Wake();
    }
    public IndexStatus Status()
    {
        var counts = store.Counts();
        var pending = changes.Pending();
        var active = workers.Values.OrderBy(w => w.Worker).ToList();
        var errors = workerErrors.Values.Distinct().ToArray();
        return new(running || pending > 0 || active.Count > 0, paused, active.FirstOrDefault()?.Path ?? current, Interlocked.Read(ref discovered), Interlocked.Read(ref processed), counts.Indexed, counts.Failed, errors.Length == 0 ? message : string.Join("；", errors), counts.Issues, pending, Interlocked.Read(ref succeeded), Interlocked.Read(ref unchanged), Interlocked.Read(ref failed), discovering, active, null, changes.Monitors(), Interlocked.Read(ref baselineCount), errors.Length > 0);
    }
    public async Task Run(CancellationToken token)
    {
        var tasks = Enumerable.Range(0, 8).Select(id => Worker(id, token)).ToArray();
        Settings? previous = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var sourcesChanged = previous == null || string.Join('|', previous.Sources.Select(s => IndexFormats.Fingerprint(previous, s))) != string.Join('|', settings.Sources.Select(s => IndexFormats.Fingerprint(settings, s)));
                    if (sourcesChanged || watchersDirty)
                    {
                        watchersDirty = false;
                        ResetWatchers();
                    }
                    var manual = requested;
                    requested = false;
                    foreach (var source in settings.Sources.Where(s => s.Enabled))
                    {
                        if (!Directory.Exists(source.Path))
                        {
                            SetMonitorProblem(source, "离线", "目录离线，保留已有索引。");
                            continue;
                        }
                        var checkpoint = changes.Monitors().FirstOrDefault(m => m.Source == source.Id);
                        var oldSource = previous?.Sources.FirstOrDefault(s => s.Id == source.Id);
                        var rulesChanged = previous != null && oldSource != null && IndexFormats.Fingerprint(previous, oldSource) != IndexFormats.Fingerprint(settings, source);
                        using var sourceCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, ScopeToken(source.Id));
                        var sourceToken = sourceCancellation.Token;
                        try
                        {
                            sourceToken.ThrowIfCancellationRequested();
                            using var journal = new NtfsJournal(source.Path);
                            if (checkpoint == null || manual || rulesChanged || changes.Policy(source.Id) != IndexFormats.Fingerprint(settings, source))
                            {
                                var wizOnly = checkpoint != null && !manual && IndexFormats.OnlyAddedWizNotes(settings, source, changes.Policy(source.Id));
                                await Baseline(source, journal, sourceToken, wizOnly);
                            }
                            await Replay(source, journal, sourceToken);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            var previousError = changes.Monitors().FirstOrDefault(m => m.Source == source.Id)?.Message;
                            SetMonitorProblem(source, "需要核对", ex.Message + "；未自动遍历整个目录，可在权限恢复后点击核对清单。");
                            if (previousError != changes.Monitors().FirstOrDefault(m => m.Source == source.Id)?.Message)
                                Log(source.Path + "：" + ex);
                        }
                    }
                    foreach (var item in notifications.ToArray())
                    {
                        if (!notifications.TryRemove(item.Key, out var change))
                            continue;
                        var source = settings.Sources.FirstOrDefault(s => s.Id == change.Source && s.Enabled);
                        if (source == null || !Directory.Exists(source.Path))
                            continue;
                        if (Directory.Exists(change.Path))
                        {
                            if (changes.Find(source.Id, NtfsJournal.IdOf(change.Path)) == null)
                                await DiscoverSubtree(source, change.Path, ScopeToken(source.Id));
                        }
                        else
                        {
                            var candidate = Extractor.PrimaryVolume(change.Path);
                            if (IndexFormats.Allows(candidate, settings, source))
                                CommitScope(source, ScopeToken(source.Id), () => changes.Enqueue(source.Id, candidate));
                        }
                    }
                    await Write(() => { changes.QueueInvalidated(); changes.PruneHistory(); return true; }, token);
                    if (changes.Ready())
                        NotifyWorkers();
                    previous = settings;
                    var problems = changes.Monitors().Where(m => m.State != "监控中").Select(m => m.Root + "：" + m.Message).ToList();
                    message = problems.Count > 0 ? string.Join("；", problems.Take(3)) : settings.Sources.Count == 0 ? "请添加搜索目录" : "USN 断点增量与目录通知运行中；不进行周期全目录遍历";
                    await signal.WaitAsync(TimeSpan.FromSeconds(2), token);
                    await Task.Delay(250, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    message = "后台异常：" + ex.Message;
                    Log(ex.ToString());
                    await Task.Delay(2000, token);
                }
            }
        }
        finally
        {
            await Task.WhenAll(tasks);
        }
    }
    private void SetMonitorProblem(Source source, string state, string error)
    {
        CommitScope(source, ScopeToken(source.Id), () =>
        {
            var old = changes.Monitors().FirstOrDefault(m => m.Source == source.Id);
            if (old?.State == state && old.Message == error)
                return;
            changes.Save(old == null ? new(source.Id, source.Path, "", 0, state, error) : old with { State = state, Message = error });
            message = error;
        });
    }
    public void Invalidate()
    {
        writer.Wait();
        try { store.Invalidate(); }
        finally { writer.Release(); }
        Wake();
    }
    public async Task<bool> SavePassword(ArchivePassword item, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(item.Path))
        {
            throw new ArgumentException("请输入外层归档或 PDF 文件的完整路径。");
        }
        var path = Extractor.PrimaryVolume(Path.GetFullPath(item.Path));
        if (Extractor.Extension(path) != "pdf" && !IndexFormats.Groups[5].Extensions.Split(' ').Contains(Extractor.Extension(path)))
        {
            throw new ArgumentException("密码只用于归档或 PDF 文件。");
        }
        var queued = await Write(() =>
        {
            try
            {
                if (profile.PasswordFor(path) == item.Password)
                {
                    return false;
                }
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // 旧密码无法解密时允许覆盖。
            }
            profile.SavePassword(item with { Path = path });
            var eligible = settings.Sources.Where(source => source.Enabled && Within(path, source.Path) && !Excluded(path, source, profile.Root) && IndexFormats.Allows(path, settings, source)).ToList();
            if (eligible.Count == 0 || !File.Exists(path))
            {
                return false;
            }
            foreach (var source in eligible)
            {
                changes.Enqueue(source.Id, path, true);
            }
            return true;
        }, token);
        if (queued)
        {
            NotifyWorkers();
        }
        return queued;
    }
    public SearchResponse Search(SearchRequest request, CancellationToken token) => store.Search(request, token, settings);
    public Preview? GetPreview(long id) => store.GetPreview(id);
    public IndexPage History(IndexPageRequest request) => changes.History(request);
    public IndexPage Issues(IndexPageRequest request) => store.Issues(request);
    public Task<bool> ClearHistory(CancellationToken token) => Write(() => { changes.ClearHistory(); return true; }, token);
    public Task<bool> ClearIssues(CancellationToken token) => Write(() => { store.ClearIssues(); return true; }, token);
    private readonly SemaphoreSlim textRepair = new(1, 1);
    public async Task<int> RepairFailedText(TextRepairRequest request, CancellationToken token)
    {
        if (request.Documents == null || request.Documents.Count is < 1 or > 10000 || request.Documents.Select(d => d.Member).Distinct(StringComparer.Ordinal).Count() != request.Documents.Count)
        {
            throw new ArgumentException("成员清单为空、重复或过大。");
        }
        await textRepair.WaitAsync(token);
        try
        {
            var configured = settings;
            if (!CanRetryIssue(new(request.Source, request.Path, 0)))
            {
                return 0;
            }
            using var file = new FileStream(request.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var version = Extractor.Version(request.Path);
            if (version.Modified != request.Modified || version.Signature != request.Size)
            {
                return 0;
            }
            var members = store.FailedMembers(request);
            if (members.Length == 0)
            {
                return 0;
            }
            var extracted = await Extract(request.Path, token, new(request.Source, members, request.AllowPartial, request.CompressedMember));
            return await Write(() => settings == configured && CanRetryIssue(new(request.Source, request.Path, 0)) && Extractor.Version(request.Path) == version ? store.RepairMembers(request, extracted, configured.MaxTextChars, configured.MaxArchiveDocuments) : 0, token);
        }
        finally
        {
            textRepair.Release();
        }
    }
    public async Task<int> RetryIssues(List<IssueKey> items, CancellationToken token)
    {
        if (items.Count > 80)
            throw new ArgumentException("一次最多重试一页选中的文件。");
        var count = await Write(() =>
        {
            var accepted = items.Distinct().Where(CanRetryIssue).ToArray();
            return changes.RetryIssues(accepted);
        }, token);
        if (count > 0)
            NotifyWorkers();
        return count;
    }
    public async Task<RetryAllIssuesResult> RetryAllIssues(RetryAllIssuesRequest request, CancellationToken token)
    {
        var scope = await Write(() => changes.IssueRetryScope(request.IncludeViewed, request.Keyword), token);
        long after = 0;
        long queued = 0;
        while (after < scope.Through)
        {
            var batch = await Write(() => changes.RetryIssueBatch(after, scope.Through, scope.ViewedCutoff, request.Keyword, CanRetryIssue), token);
            if (batch.Read == 0)
            {
                break;
            }
            after = batch.After;
            queued += batch.Queued;
            if (batch.Queued > 0)
            {
                NotifyWorkers();
            }
            // 大量问题分批提交，让监控通知和索引工作线程也能获得写入机会。
            await Task.Yield();
        }
        return new(queued, scope.Count - queued);
    }
    private bool CanRetryIssue(IssueKey item)
    {
        return settings.Sources.Any(source => source.Id == item.Source && source.Enabled && Within(item.Path, source.Path) && !Excluded(item.Path, source, profile.Root) && IndexFormats.Allows(item.Path, settings, source));
    }
    private void ResetWatchers()
    {
        foreach (var watcher in watchers)
            watcher.Dispose();
        watchers.Clear();
        foreach (var source in settings.Sources.Where(s => s.Enabled && Directory.Exists(s.Path)))
        {
            try
            {
                var watcher = new FileSystemWatcher(source.Path) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size, InternalBufferSize = 32 * 1024 };
                void Changed(string path)
                {
                    if (!Excluded(path, source, profile.Root))
                        notifications[source.Id + "|" + path] = (source.Id, path);
                    Wake();
                }
                watcher.Changed += (_, e) => { if (!Directory.Exists(e.FullPath)) Changed(e.FullPath); };
                watcher.Created += (_, e) => Changed(e.FullPath);
                watcher.Deleted += (_, e) => Changed(e.FullPath);
                watcher.Renamed += (_, e) => { Changed(e.OldFullPath); Changed(e.FullPath); };
                watcher.Error += (_, e) => { watcherErrors[source.Id] = e.GetException().Message; Wake(); };
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
            catch (Exception ex) { watcherErrors[source.Id] = ex.Message; }
        }
    }
    public static bool Excluded(string path, Source source, string profileRoot)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var profilePath = Path.GetFullPath(profileRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (full.Equals(profilePath, StringComparison.OrdinalIgnoreCase) || full.StartsWith(profilePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var relative = Path.GetRelativePath(source.Path, full);
        var components = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (IndexFormats.ExcludedRelative(relative, source.Excludes))
            return true;
        foreach (var raw in source.Excludes.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.TrimEnd('\\', '/').Contains('\\') || raw.TrimEnd('\\', '/').Contains('/'))
            {
                var excluded = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(source.Path, raw)).TrimEnd('\\', '/');
                if (full.Equals(excluded, StringComparison.OrdinalIgnoreCase) || full.StartsWith(excluded + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            else if (components.Any(c => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(raw, c, true)))
            {
                return true;
            }
        }
        return false;
    }
    private static bool Within(string path, string root)
    {
        var clean = root.TrimEnd('\\');
        return path.Equals(clean, StringComparison.OrdinalIgnoreCase) || path.StartsWith(clean + "\\", StringComparison.OrdinalIgnoreCase);
    }
    public async Task Scan(CancellationToken token)
    {
        foreach (var source in settings.Sources.Where(s => s.Enabled))
        {
            using var journal = new NtfsJournal(source.Path);
            await Baseline(source, journal, token);
        }
    }
    private async Task Baseline(Source source, NtfsJournal journal, CancellationToken token, bool wizOnly = false)
    {
        discovering = true;
        running = true;
        Interlocked.Increment(ref baselineCount);
        var generation = Guid.NewGuid().ToString("N");
        var start = journal.Query();
        var forceArchives = changes.Policy(source.Id) != IndexFormats.Fingerprint(settings, source);
        var sourceRootId = NtfsJournal.IdOf(source.Path);
        var directories = new Dictionary<ulong, JournalEntry>();
        var resolved = new Dictionary<ulong, string?>();
        string? Resolve(ulong id, HashSet<ulong> visited)
        {
            if (id == sourceRootId)
                return source.Path.TrimEnd('\\');
            if (resolved.TryGetValue(id, out var known))
                return known;
            if (!visited.Add(id) || visited.Count > 1024 || !directories.TryGetValue(id, out var node) || node.Reparse)
                return null;
            if (node.Parent == node.Id || node.Name == ".")
                return resolved[id] = null;
            var parent = Resolve(node.Parent, visited);
            return resolved[id] = parent == null ? null : Path.Combine(parent, node.Name);
        }
        try
        {
            message = "正在读取主文件表目录关系，尚未确定文件总数";
            foreach (var entry in journal.Enumerate(token))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Directory)
                    directories[entry.Id] = entry;
                if (paused)
                    await WaitResumed(token);
            }
            message = "正在通过主文件表建立文件清单，内容提取可并行进行";
            if (!wizOnly && directories.TryGetValue(sourceRootId, out var rootEntry))
                CommitScope(source, token, () => changes.Catalog(source.Id, rootEntry, source.Path.TrimEnd('\\'), generation));
            var batch = new List<(JournalEntry, string)>();
            foreach (var entry in journal.Enumerate(token))
            {
                token.ThrowIfCancellationRequested();
                if (wizOnly && (entry.Directory || !entry.Name.EndsWith(".ziw", StringComparison.OrdinalIgnoreCase)))
                    continue;
                var parent = Resolve(entry.Parent, []);
                if (parent == null || entry.Reparse)
                    continue;
                var path = entry.Directory && entry.Name == "." ? journal.Root.TrimEnd('\\') : Path.Combine(parent, entry.Name);
                if (!Within(path, source.Path) || Excluded(path, source, profile.Root) || (!entry.Directory && !IndexFormats.Allows(path, settings, source)) || Extractor.SecondaryVolume(path))
                    continue;
                batch.Add((entry, path));
                if (!entry.Directory)
                    Interlocked.Increment(ref discovered);
                if (batch.Count >= 256)
                {
                    CommitScope(source, token, () => changes.CatalogBatch(source.Id, batch, generation, forceArchives));
                    NotifyWorkers();
                    batch.Clear();
                    await Task.Delay(4, token);
                }
                if (paused)
                    await WaitResumed(token);
            }
            if (batch.Count > 0)
                CommitScope(source, token, () => changes.CatalogBatch(source.Id, batch, generation, forceArchives));
            var end = journal.Query();
            if (end.Id != start.Id || start.Next < end.First)
                throw new IOException("首次清单建立期间变更日志已断档，需要重新核对。");
            CommitScope(source, token, () =>
            {
                if (!wizOnly)
                    changes.FinishBaseline(source.Id, generation, new(source.Id, source.Path, start.Id.ToString("X16"), start.Next, "监控中", "主文件表清单已完成"));
                changes.SavePolicy(source.Id, IndexFormats.Fingerprint(settings, source));
            });
        }
        finally
        {
            discovering = false;
            running = false;
        }
    }
    private async Task Replay(Source source, NtfsJournal journal, CancellationToken token)
    {
        var checkpoint = changes.Monitors().First(m => m.Source == source.Id);
        var position = journal.Query();
        if (checkpoint.Journal != position.Id.ToString("X16") || checkpoint.Cursor < position.First || checkpoint.Cursor > position.Next)
        {
            throw new IOException("日志标识变化或游标已被覆盖，历史变化不完整，需要手动核对清单。");
        }
        var cursor = checkpoint.Cursor;
        var started = Stopwatch.StartNew();
        while (cursor < position.Next)
        {
            token.ThrowIfCancellationRequested();
            var page = journal.Read(position, cursor);
            foreach (var entry in page.Entries)
            {
                token.ThrowIfCancellationRequested();
                // 过滤无关的关闭、读取和安全属性通知，仅跟进内容、名称、创建删除及链接变化。
                if ((entry.Reason & 0x00113307) == 0)
                    continue;
                var old = changes.Find(source.Id, entry.Id);
                var path = (entry.Reason & 0x200) != 0 ? null : journal.Resolve(entry.Id);
                var recordPath = path ?? old?.Path;
                if (recordPath == null)
                {
                    var parent = journal.Resolve(entry.Parent);
                    if (parent != null)
                        recordPath = Path.Combine(parent, entry.Name);
                }
                if (recordPath != null && Within(recordPath, source.Path) && !Excluded(recordPath, source, profile.Root) && Extractor.SecondaryVolume(recordPath))
                {
                    CommitScope(source, token, () => changes.Enqueue(source.Id, Extractor.PrimaryVolume(recordPath)));
                    continue;
                }
                var allowed = path != null && Within(path, source.Path) && !entry.Reparse && !Excluded(path, source, profile.Root) && (entry.Directory || IndexFormats.Allows(path, settings, source));
                if (old != null && (!allowed || !old.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    if (allowed)
                    {
                        await writer.WaitAsync(token);
                        try
                        {
                            store.MovePath(source.Id, old.Path, path!);
                        }
                        finally { writer.Release(); }
                    }
                    else
                    {
                        CommitScope(source, token, () => { changes.Enqueue(source.Id, old.Path); changes.RemoveCatalogPath(source.Id, old.Path); });
                    }
                }
                if (!allowed)
                    continue;
                if (entry.Directory && old == null)
                    await DiscoverSubtree(source, path!, token);
                CommitScope(source, token, () => changes.Catalog(source.Id, entry, path!, "live"));
                if (!entry.Directory && (entry.Reason & 7) != 0)
                    CommitScope(source, token, () => changes.Enqueue(source.Id, path!, true));
            }
            if (page.Next <= cursor)
                throw new IOException("变更日志游标没有前进。");
            cursor = page.Next;
            // 所有任务已先持久化，崩溃时重放同一批仍然幂等，不会先推进游标再丢任务。
            CommitScope(source, token, () => changes.Save(checkpoint with
            {
                Cursor = cursor,
                State = "监控中",
                Message = "日志游标已同步"
            }));
            await Task.Delay(8, token);
            if (started.Elapsed > TimeSpan.FromSeconds(2))
                break;
        }
        if (watcherErrors.TryRemove(source.Id, out _))
            Log(source.Path + "：目录通知异常，已由持久变更日志补漏。");
    }
    private async Task DiscoverSubtree(Source source, string root, CancellationToken token)
    {
        if (root.Equals(source.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || Excluded(item.FullName, source, profile.Root))
                    continue;
                if (Extractor.SecondaryVolume(item.FullName))
                    continue;
                var entry = new JournalEntry(NtfsJournal.IdOf(item.FullName), 0, item.Name, (uint)item.Attributes, 0, 0);
                if (!entry.Directory && !IndexFormats.Allows(item.FullName, settings, source))
                    continue;
                CommitScope(source, token, () => changes.Catalog(source.Id, entry, item.FullName, "live"));
                if (entry.Directory)
                    stack.Push(item.FullName);
            }
            await Task.Delay(10, token);
        }
    }
    private async Task WaitResumed(CancellationToken token)
    {
        while (paused)
            await Task.Delay(200, token);
    }
    private void NotifyWorkers()
    {
        var count = Math.Max(0, settings.ExtractConcurrency - workSignal.CurrentCount);
        if (count > 0)
        {
            try
            {
                workSignal.Release(count);
            }
            catch (SemaphoreFullException) { }
        }
    }
    private async Task<T> Write<T>(Func<T> action, CancellationToken token)
    {
        await writer.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            return action();
        }
        finally { writer.Release(); }
    }
    private void ReportWorkerError(int id, string operation, Exception error)
    {
        var detail = operation + "：" + error.Message;
        if (!workerErrors.TryGetValue(id, out var previous) || previous != detail)
            Log($"索引线程 {id + 1}，{detail}");
        workerErrors[id] = detail;
    }
    private async Task<T> WriteQueue<T>(int id, string operation, Func<T> action, CancellationToken token)
    {
        var delay = 250;
        while (true)
        {
            try
            {
                var result = await Write(action, token);
                workerErrors.TryRemove(id, out _);
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                ReportWorkerError(id, operation, ex);
                await Task.Delay(delay, token);
                delay = Math.Min(delay * 2, 5000);
            }
        }
    }
    private async Task Worker(int id, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await ProcessJobs(id, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    ReportWorkerError(id, "索引工作线程异常，正在恢复", ex);
                    await Task.Delay(2000, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    private async Task ProcessJobs(int id, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (paused || id >= settings.ExtractConcurrency)
                {
                    await Task.Delay(1000, token);
                    continue;
                }
                var (job, scope) = await WriteQueue(id, "领取索引任务失败，正在重试", () =>
                {
                    var claimed = paused || id >= settings.ExtractConcurrency ? null : changes.Claim();
                    return (claimed, claimed == null ? default : ScopeToken(claimed.Source));
                }, token);
                if (job == null)
                {
                    await workSignal.WaitAsync(TimeSpan.FromSeconds(30), token);
                    continue;
                }
                using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(token, scope);
                var jobToken = jobCancellation.Token;
                var source = settings.Sources.FirstOrDefault(s => s.Enabled && s.Id == job.Source);
                TimeSpan? retryDelay = null;
                var offline = false;
                var state = "已完成";
                var error = "";
                var version = (Modified: 0L, Signature: 0L, Bytes: 0L);
                workers[id] = new(id + 1, job.Path, "检查文件版本");
                try
                {
                    jobToken.ThrowIfCancellationRequested();
                    if (source == null)
                        continue;
                    offline = !Directory.Exists(source.Path);
                    if (offline)
                        throw new IOException("根目录离线，保留已有索引。");
                    if (!File.Exists(job.Path) || Excluded(job.Path, source, profile.Root) || !IndexFormats.Allows(job.Path, settings, source))
                    {
                        await writer.WaitAsync(jobToken);
                        try
                        {
                            store.RemovePath(source.Id, job.Path);
                        }
                        finally { writer.Release(); }
                        state = "已移除索引";
                    }
                    else
                    {
                        version = Extractor.Version(job.Path);
                        if (!job.Force && store.Unchanged(source.Id, job.Path, version.Modified, version.Signature, "live", false))
                        {
                            Interlocked.Increment(ref unchanged);
                            state = "未变化";
                        }
                        else
                        {
                            // 同步文件稳定后再提取；强制通知不依赖时间戳与大小是否变化。
                            if (job.Force)
                                await Task.Delay(150, jobToken);
                            if (Extractor.Version(job.Path) != version)
                                throw new TransientFileException("文件仍在写入。");
                            var extractionSettings = settings;
                            Extraction extraction;
                            if (version.Bytes > settings.MaxFileBytes)
                                extraction = new([new("", Extractor.Extension(job.Path), [], "受限", "超过单文件大小限制。")]);
                            else if (!Extractor.Supported(job.Path))
                                extraction = new([new("", Extractor.Extension(job.Path), [], "不支持", "没有适用于该格式的内容解析器。")]);
                            else if (Extractor.SmallText(job.Path, version.Bytes))
                            {
                                workers[id] = new(id + 1, job.Path, "提取文本");
                                extraction = new Extractor(extractionSettings with
                                {
                                    Extensions = source.Extensions ?? extractionSettings.Extensions
                                }, null, source.Excludes).Extract(job.Path);
                            }
                            else
                            {
                                var heavy = settings.Ocr && Extractor.Extension(job.Path) is "ziw" or "pdf" or "png" or "jpg" or "jpeg" or "bmp" or "tif" or "tiff" or "webp" or "zip" or "zipx" or "7z" or "rar" or "tar" or "gz" or "tgz" or "bz2" or "tbz2" or "xz" or "txz";
                                workers[id] = new(id + 1, job.Path, heavy ? "等待图像识别配额" : "文档内容提取");
                                if (heavy)
                                    await EnterRecognition(jobToken);
                                try
                                {
                                    workers[id] = new(id + 1, job.Path, heavy ? "本地内容提取与文字识别" : "文档内容提取");
                                    extraction = await Extract(job.Path, jobToken);
                                }
                                finally
                                {
                                    if (heavy)
                                        LeaveRecognition();
                                }
                            }
                            if (extraction.Documents.FirstOrDefault(d => d.Transient) is { } transient)
                                throw new TransientFileException(transient.Error);
                            if (!File.Exists(job.Path) || Extractor.Version(job.Path) != version)
                                throw new TransientFileException("文件仍在写入。");
                            workers[id] = new(id + 1, job.Path, "写入全文索引");
                            await writer.WaitAsync(jobToken);
                            try
                            {
                                jobToken.ThrowIfCancellationRequested();
                                if (!File.Exists(job.Path) || Extractor.Version(job.Path) != version)
                                    throw new TransientFileException("文件仍在写入。");
                                var enabled = settings.Sources.FirstOrDefault(s => s.Enabled && s.Id == source.Id);
                                if (enabled != null && !Excluded(job.Path, enabled, profile.Root) && IndexFormats.Allows(job.Path, settings, enabled))
                                {
                                    if (extractionSettings.MaxTextChars < settings.MaxTextChars && extraction.Documents.Any(doc => Extractor.IsTextLimit(doc.Error)))
                                    {
                                        changes.Enqueue(source.Id, job.Path, true);
                                        state = "已按新文字上限重新排队";
                                        continue;
                                    }
                                    store.Replace(source.Id, job.Path, version.Modified, version.Signature, "live", extraction);
                                }
                            }
                            finally { writer.Release(); }
                            var issue = extraction.Documents.FirstOrDefault(d => d.State != "已索引");
                            state = issue?.State ?? "已索引";
                            error = issue?.Error ?? "";
                            Interlocked.Increment(ref succeeded);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) when (jobToken.IsCancellationRequested) { state = "已取消"; }
                catch (Exception ex)
                {
                    var busy = ex is IOException io && Extractor.IsFileBusy(io);
                    if (offline || ex is Microsoft.Data.Sqlite.SqliteException)
                        retryDelay = TimeSpan.FromSeconds(30);
                    else if ((busy || ex is TransientFileException) && job.Attempts < FileRetryDelays.Length)
                        retryDelay = FileRetryDelays[job.Attempts];
                    state = retryDelay.HasValue ? "等待自动重试" : "等待手动重试";
                    error = busy ? "文件正被其他程序占用。" : ex.Message;
                    Interlocked.Increment(ref failed);
                    if (!jobToken.IsCancellationRequested && source != null && Directory.Exists(source.Path))
                    {
                        try
                        {
                            await WriteQueue(id, "登记问题文件失败，正在重试", () =>
                            {
                                store.Failure(source.Id, job.Path, version.Modified, version.Signature, "live", error);
                                return true;
                            }, jobToken);
                        }
                        catch (OperationCanceledException) when (jobToken.IsCancellationRequested) { }
                    }
                    Log(job.Path + "：" + ex.Message);
                }
                finally
                {
                    try
                    {
                        workers[id] = new(id + 1, job.Path, "结算索引队列");
                        await WriteQueue(id, "结算索引队列失败，正在重试", () =>
                        {
                            changes.Complete(job, retryDelay.HasValue, new(id + 1, job.Path, state, error), retryDelay);
                            Interlocked.Increment(ref processed);
                            return true;
                        }, jobToken);
                    }
                    catch (OperationCanceledException) when (jobToken.IsCancellationRequested)
                    {
                        workerErrors.TryRemove(id, out _);
                    }
                    finally
                    {
                        workers.TryRemove(id, out _);
                    }
                }
                await Task.Delay(20, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    private async Task EnterRecognition(CancellationToken token)
    {
        while (true)
        {
            Task changed;
            lock (recognitionLock)
            {
                token.ThrowIfCancellationRequested();
                if (activeRecognition < settings.OcrConcurrency)
                {
                    activeRecognition++;
                    return;
                }
                changed = recognitionChanged.Task;
            }
            await changed.WaitAsync(token);
        }
    }
    private void LeaveRecognition()
    {
        lock (recognitionLock)
        {
            activeRecognition--;
            WakeRecognition();
        }
    }
    private void WakeRecognition()
    {
        recognitionChanged.TrySetResult();
        recognitionChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private async Task<Extraction> Extract(string path, CancellationToken token, TextSelection? selection = null)
    {
        var start = new ProcessStartInfo(hostPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--extract");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add("--profile");
        start.ArgumentList.Add(profile.Root);
        if (selection != null)
        {
            start.ArgumentList.Add("--repair-input");
            start.RedirectStandardInput = true;
            start.StandardInputEncoding = new System.Text.UTF8Encoding(false);
        }
        var pdfOutput = Extractor.Extension(path) == "pdf" ? new PdfWorkerOutput() : null;
        if (pdfOutput != null)
        {
            start.ArgumentList.Add("--pdf-progress");
        }
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动内容提取进程。");
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (InvalidOperationException) { }
        var stdout = pdfOutput?.Read(process.StandardOutput, token) ?? process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        var watch = Stopwatch.StartNew();
        string? limitReason = null;
        try
        {
            if (selection != null)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(selection).AsMemory(), token);
                process.StandardInput.Close();
            }
            while (!process.HasExited)
            {
                token.ThrowIfCancellationRequested();
                if (watch.Elapsed.TotalSeconds > settings.ExtractTimeoutSeconds)
                {
                    limitReason = $"提取超时，已用 {watch.Elapsed.TotalSeconds:N1} 秒，单文件上限 {settings.ExtractTimeoutSeconds} 秒。";
                    break;
                }
                long memory;
                try
                {
                    process.Refresh();
                    memory = process.PrivateMemorySize64;
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // 子进程可能在退出检查和内存采样之间结束，继续接收输出和退出码。
                    break;
                }
                if (memory > settings.WorkerMemoryBytes)
                {
                    limitReason = $"提取超过内存限制，进程私有内存 {memory / 1048576.0:N1} MiB，上限 {settings.WorkerMemoryBytes / 1048576.0:N1} MiB。";
                    break;
                }
                await Task.Delay(100, token);
            }
            if (limitReason != null && !process.HasExited)
            {
                try
                {
                    process.Kill(true);
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(token);
            }
            var output = await stdout;
            var error = await stderr;
            token.ThrowIfCancellationRequested();
            if (limitReason != null)
            {
                return pdfOutput?.Recover(limitReason) ?? throw new TimeoutException(limitReason);
            }
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException("提取进程失败：" + error[..Math.Min(error.Length, 1500)]);
            }
            if (string.IsNullOrWhiteSpace(output))
            {
                throw new InvalidDataException("提取进程已退出，未收到最终结果。");
            }
            return JsonSerializer.Deserialize<Extraction>(output) ?? throw new InvalidDataException("提取进程返回了空结果。");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
    private void Log(string text)
    {
        try
        {
            // 按日分文件，不删除用户目录中的任何文件。
            File.AppendAllText(Path.Combine(profile.Root, "host-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log"), DateTimeOffset.Now + " " + text.ReplaceLineEndings(" ") + "\r\n", new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
    public void Dispose()
    {
        foreach (var watcher in watchers)
        {
            watcher.Dispose();
        }
        signal.Dispose();
        writer.Dispose();
        workSignal.Dispose();
    }
}
