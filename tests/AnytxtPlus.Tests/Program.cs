using System.IO.Compression;
using System.IO;
using System.Text;
using System.Diagnostics;
using AnytxtPlus.Core;
using Microsoft.Data.Sqlite;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;
using UglyToad.PdfPig.Fonts.Standard14Fonts;

var root = Path.Combine(AppContext.BaseDirectory, "test-runs", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
Directory.CreateDirectory(root);
var profile = new Profile(Path.Combine(root, "profile"));
var settings = new Settings { Ocr = false, ExclusionsVersion = 1, Extensions = IndexFormats.All };
profile.Save(settings);
var store = new IndexStore(profile);
var passed = 0;
void Check(bool condition, string name)
{
    if (!condition)
    {
        throw new InvalidOperationException("验证失败：" + name);
    }
    passed++;
    Console.WriteLine("通过：" + name);
}
Check(IndexFormats.Defaults.Contains("txt") && !IndexFormats.Defaults.Contains("log") && !IndexFormats.Defaults.Contains("png"), "默认六类格式启用但日志和图片单项不选");
foreach (var excluded in new[] { "deep/Debug/a.txt", "deep/.svn/a.txt", "deep/tags/a.txt", "a.ba iduyun.downloading".Replace(" ", ""), "deep/a.opensdf", "deep/desktop.ini", "deep/.history/a.txt" }) Check(IndexFormats.ExcludedRelative(excluded, IndexFormats.DefaultExcludes), "默认排除匹配任意层级：" + excluded);
Check(!IndexFormats.ExcludedRelative("deep/MyDebug/a.txt", IndexFormats.DefaultExcludes), "默认目录排除不误伤相似目录名");
var notePath = Path.Combine(root, "笔记.ziw");
using (var note = ZipFile.Open(notePath, ZipArchiveMode.Create))
{
    using (var html = new StreamWriter(note.CreateEntry("index.html").Open(), Encoding.Unicode))
    {
        html.Write("<html><head><title>笔记标题</title><style>HiddenStyle</style></head><body><p>第一段</p><div>第二段 &amp; 标记</div><script>HiddenScript</script></body></html>");
    }
    using var asset = new StreamWriter(note.CreateEntry("index_files/private.txt").Open());
    asset.Write("HiddenAttachment");
}
var noteResult = new Extractor(settings).Extract(notePath).Documents.Single();
Check(noteResult.State == "已索引" && noteResult.Format == "ziw" && noteResult.Segments is [{ Text: "笔记标题" }, { Text: "第一段\n第二段 & 标记" }], "为知笔记识别 UTF-16 正文和标题，保留分段并过滤附件、脚本和样式");
var noteProfile = new Profile(Path.Combine(root, "wiz-catalog"));
var noteQueue = new ChangeStore(noteProfile);
var noteIndex = new IndexStore(noteProfile);
var noteVersion = Extractor.Version(notePath);
noteIndex.Replace("wiz", notePath, noteVersion.Modified, noteVersion.Signature, "first", new([noteResult]));
noteQueue.Catalog("wiz", new(123, 1, "笔记.ziw", 0, 1, 0), notePath, "second");
Check(noteQueue.Pending() == 0 && noteIndex.Search(new("第二段", Extension: "ziw"), default).Hits.Count == 1, "相同版本的笔记核对后仍可搜索且无需排队");
var encryptedNote = new byte[256];
"ZIWR"u8.CopyTo(encryptedNote);
encryptedNote[4] = 1;
encryptedNote[8] = 128;
var lockedNote = Path.Combine(root, "加密.ziw");
File.WriteAllBytes(lockedNote, encryptedNote);
Check(new Extractor(settings).Extract(lockedNote).Documents is [{ State: "需密码", Segments: [] }], "加密为知笔记报告证书要求");
var oldDoc = Path.Combine(root, "实际是文本.doc");
File.WriteAllText(oldDoc, "文档格式识别 LegacyDocToken");
Check(new Extractor(settings).Extract(oldDoc).Documents.Single().Segments.Single().Text.Contains("LegacyDocToken"), "文本内容的旧 DOC 可检索");
foreach (var (suffix, encoded) in new[] { ("bz2", "QlpoOTFBWSZTWbbpMF8AAAFHgAAQCAAEADIm3GAgADFMABNCIaA9DKVOFQzzfo1TBiWcOUuvHxdyRThQkLbpMF8="), ("xz", "/Td6WFoAAATm1rRGAgEDAQIhARby6M1EAQAbQ29tLQP4AwEK/9AA+y3yB/kB9QMHCw3r8f8gpQCjM/yRjlwLuwABNByTGq2PH7bzfQEAAAAABFla") })
{
    var streamPath = Path.Combine(root, "compressed.txt." + suffix);
    File.WriteAllBytes(streamPath, Convert.FromBase64String(encoded));
    Check(new Extractor(settings).Extract(streamPath).Documents.Single().Segments.Single().Text == "CompressorCompatibilityText\n", suffix + " 压缩流可检索正文");
}
var path = Path.Combine(root, "中文样本.txt");
File.WriteAllText(path, "这是中文检索样本，包含故障与冻结。\nAlphaBeta\n跨行\n结束\n100%_literal", new UTF8Encoding(false));
var extract = new Extractor(settings).Extract(path);
Check(extract.Documents.Single().Segments.Single().Text.Contains("冻结"), "UTF-8 中文提取");
Extracted ReadTextSample(string name, byte[] data)
{
    var file = Path.Combine(root, name);
    File.WriteAllBytes(file, data);
    return new Extractor(settings).Extract(file).Documents.Single();
}
var russian = Encoding.GetEncoding(1251);
var russianPage = ReadTextSample("legacy.htm", russian.GetBytes("<meta charset=\"windows-1251\"><p>Привет</p>"));
Check(russianPage.State == "已索引" && russianPage.Segments.Single().Text.Contains("Привет"), "网页按声明的西里尔代码页提取");
var folded = ReadTextSample("legacy-fold.htm", Encoding.GetEncoding(1252).GetBytes("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=windows-\r\n1252\"><p>“Test”</p>"));
Check(folded.State == "已索引" && folded.Segments.Single().Text.Contains("“Test”"), "旧网页折行的代码页声明");
var rcBytes = Encoding.GetEncoding(1252).GetBytes("#pragma code_page(1252)\r\ncafé\r\n").Concat(russian.GetBytes("#pragma code_page(1251)\r\nПривет")).ToArray();
Check(ReadTextSample("switch.rc", rcBytes).Segments.Single().Text.Contains("café\r\n#pragma code_page(1251)\r\nПривет"), "资源脚本分段切换代码页");
Check(ReadTextSample("cookie.py", Encoding.Latin1.GetBytes("#!/usr/bin/python\n# coding: latin-1\ns='café'")).Segments.Single().Text.EndsWith("café'"), "脚本第二行的编码声明");
Check(ReadTextSample("unicode.xml", Encoding.BigEndianUnicode.GetBytes("<note>中文</note>")).Segments.Single().Text == "<note>中文</note>", "无字节序标记的 UTF-16 大端文档");
Check(ReadTextSample("symbols.h", Encoding.Latin1.GetBytes("// Copyright © 2010")).Segments.Single().Text.EndsWith("© 2010"), "版权符号的有条件西文回退");
Check(ReadTextSample("unknown.txt", [0xe9, 0x20]).State == "失败", "模糊单字节文本保留失败");
var mixedText = Encoding.UTF8.GetBytes("合法正文合法正文合法正文后续段落").Concat(new byte[] { 0xff }).Concat(" END"u8.ToArray()).ToArray();
var damaged = ReadTextSample("partial.txt", mixedText);
Check(damaged.State == "部分索引" && damaged.Segments.Single().Text.EndsWith("� END"), "局部损坏时保留有效正文并标明替代位置");
var sidecar = ReadTextSample("._file.txt", [0, 5, 22, 7, 0, 2, 0, 0]);
Check(sidecar.State == "跳过" && sidecar.Segments.Count == 0, "AppleDouble 元数据不写入正文");
var source = "test";
store.Replace(source, path, File.GetLastWriteTimeUtc(path).Ticks, new FileInfo(path).Length, "first", extract);
Check(store.Search(new("冻"), default).Hits.Count == 1, "中文单字索引命中");
Check(store.Search(new("冻结"), default).Hits.Count == 1, "中文双字索引命中");
Check(store.Search(new("phaB"), default).Hits.Count == 1, "英文任意子串");
Check(store.Search(new("alphabeta", CaseSensitive: true), default).Hits.Count == 0, "大小写精确验证");
Check(store.Search(new("冻结 Alpha"), default).Hits.Count == 1, "多条件且");
Check(store.Search(new("冻结 -故障"), default).Hits.Count == 0, "排除条件");
Check(store.Search(new("不存在 Alpha", Operator: "任一词"), default).Hits.Count == 1, "多条件或");
Check(store.Search(new("跨行.*结束", Regex: true, Multiline: true), default).Hits.Count == 1, "全文跨行正则");
Check(store.Search(new("100%_"), default).Hits.Count == 1, "通配字符按字面量查询");
Check(store.Search(new("冻结", Extension: "pdf"), default).Hits.Count == 0, "格式筛选");
var hit = store.Search(new("冻结"), default).Hits.Single();
Check(store.GetPreview(hit.Id)!.Segments.Single().Text.Contains("冻结"), "预览与命中来源一致");
var regexProfile = new Profile(Path.Combine(root, "regex-profile"));
var regexStore = new IndexStore(regexProfile);
var corpus = new[] { "ERROR42 timeout", "ERROR99 failed", "跨行\n结束", "冻结故障", "abc", "abbbc", "acb", "ab", "foo", "bar", "ſignal", "Kernel", "nothing", "a]b", "aab", "x y", "FOO42", "42ERROR", "é", "E42", "a\nb" };
for (var i = 0; i < corpus.Length; i++) regexStore.Replace("r", "r" + i, 1, corpus[i].Length, "r", new([new("", "txt", [new("正文", corpus[i])])]));
var expressions = new[] { "ERROR.*42", "(?:ERROR|FOO)[0-9]+", "foo|bar", "foo|.*", "ab+c", "ac?b", "a{0,2}b", "(ab)+c", "(?:foo)?bar", @"ERROR\d+", "跨行.*结束", "冻结|故障", "[a-z-[ae]]+", "(?i:foo)", "(?x)x y", "ſignal|signal", "kernel", "a[]]b", @"\bERROR\b", "a{2,3}b", "a.+b", "[^a]+b", "^foo$", "(?=foo)foo", @"(a)\1", @"\u0045.*42" };
foreach (var expression in expressions)
{
    var regex = new System.Text.RegularExpressions.Regex(expression, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Multiline);
    var expected = corpus.Select((text, i) => (text, i)).Where(x => regex.IsMatch(x.text)).Select(x => "r" + x.i).Order().ToArray();
    var actual = regexStore.Search(new(expression, Regex: true, Multiline: true), default).Hits.Select(h => h.Path).Order().ToArray();
    Check(actual.SequenceEqual(expected), "正则索引与直接匹配一致：" + expression);
}
var accelerated = regexStore.Search(new("ERROR.*42", Regex: true), default);
Check(accelerated.Examined < corpus.Length && accelerated.Warning.Contains("索引加速"), "正则必含文字减少候选文档");
Check(new QueryPlan(new(".*", Regex: true)).Candidate == null, "无必含文字正则安全回退");
var candidateProfile = new Profile(Path.Combine(root, "candidate-profile"));
var candidateStore = new IndexStore(candidateProfile);
const string commandText = "timedatectl set-timezone Asia/Shanghai";
candidateStore.Replace("selected", "z-match.txt", 20, 1, "live", new([new("", "txt", [new("正文", commandText)])]));
candidateStore.Replace("selected", "a-fallback.txt", 10, 1, "live", new([new("", "txt", [new("正文", commandText)])]));
candidateStore.Replace("other", "b-outside.txt", 30, 1, "live", new([new("", "txt", [new("正文", commandText)])]));
using (var db = new SqliteConnection($"Data Source={candidateProfile.Database}"))
{
    db.Open();
    using var mark = db.CreateCommand();
    mark.CommandText = "UPDATE documents SET prefilter=0 WHERE path='a-fallback.txt'";
    mark.ExecuteNonQuery();
}
var commandSearch = new SearchRequest("timedatectl set-timezone", SourceId: "selected", Sort: "修改时间");
Check(candidateStore.Search(commandSearch, default).Hits.Select(item => item.Path).SequenceEqual(new[] { "z-match.txt", "a-fallback.txt" }), "候选优先搜索保留选定目录、修改时间排序和去重");
Check(candidateStore.Search(commandSearch with { Sort = "文件名" }, default).Hits.Select(item => item.Path).SequenceEqual(new[] { "a-fallback.txt", "z-match.txt" }), "候选优先搜索保留文件名排序");
var largeTail = string.Concat(Enumerable.Range(0x10000, 70000).Select(char.ConvertFromUtf32));
candidateStore.Replace("selected", "c-only-fallback.txt", 40, 1, "live", new([new("", "txt", [new("正文", commandText + largeTail)])]));
Check(candidateStore.Search(commandSearch, default).Hits.First().Path == "c-only-fallback.txt", "超过词项上限的正文仍能通过精确回退命中");

var pagedProfile = new Profile(Path.Combine(root, "paged-profile"));
File.WriteAllText(pagedProfile.Config, """{"SearchResultLimit":500,"SearchResultCeiling":5000}""", new UTF8Encoding(false));
Check(new Settings().SearchResultLimit == 100 && pagedProfile.Load().SearchResultLimit == 100, "新版和旧默认设置均使用每页100条");
pagedProfile.Save(pagedProfile.Load() with { SearchResultLimit = 500 });
Check(pagedProfile.Load().SearchResultLimit == 500, "新版保存后保留自定义分页条数");
var pagedStore = new IndexStore(pagedProfile);
for (var i = 0; i < 103; i++)
{
    var name = $"part-{i / 2:D3}.zip";
    pagedStore.Replace("page", name + (i % 2 == 0 ? "" : "x"), i % 5, 1, "live", new([new($"member-{i}.txt", "txt", [new("正文", "PageNeedle")])]));
}
foreach (var sort in new[] { "相关度", "修改时间", "文件名" })
{
    var all = pagedStore.Search(new("PageNeedle", SourceId: "page", Limit: 200, Sort: sort), default);
    var request = new SearchRequest("PageNeedle", SourceId: "page", Limit: 100, Sort: sort, Paged: true);
    var first = pagedStore.Search(request, default);
    var second = pagedStore.Search(request with { Cursor = first.Next }, default);
    Check(first.Hits.Count == 100 && first.Examined == 100 && first.Total == null && first.Next != null && second.Hits.Count == 3 && second.Total == 103 && second.Examined == 103 && second.Next == null && first.Hits.Concat(second.Hits).Select(h => h.Id).SequenceEqual(all.Hits.Select(h => h.Id)), "按排序位置翻页，无漏项或重复：" + sort);
}
var boundedRequest = new SearchRequest("PageNeedle", SourceId: "page", Limit: 100, Sort: "文件名", Paged: true);
var boundedSettings = new Settings { SearchResultCeiling = 101, SearchBudgetSeconds = 1 };
var pageOne = pagedStore.Search(boundedRequest, default, boundedSettings);
var pageTwo = pagedStore.Search(boundedRequest with { Cursor = pageOne.Next }, default, boundedSettings);
Check(pageTwo.Hits.Count == 1 && pageTwo.Matched == 101 && pageTwo.Total == null && pageTwo.Next == null && pageTwo.Warning.Contains("数量达到上限"), "搜索结果总上限跨页累计");
var continued = pagedStore.Search(boundedRequest with { Cursor = pageOne.Next! with { ElapsedMs = 9000 } }, default, boundedSettings);
Check(continued.Hits.Select(hit => hit.Id).SequenceEqual(pageTwo.Hits.Select(hit => hit.Id)) && continued.Examined == 101 && continued.ElapsedMs > 9000 && continued.PageElapsedMs < 1000, "上一页累计超过预算后下一页仍按独立预算扫描");
var timedPageStore = new IndexStore(new Profile(Path.Combine(root, "timed-page-profile")));
const string timedPageQuery = "(a+)+$|^PageDeadlineNeedle$";
var slowCandidate = new string('a', 20000) + "!";
var timedPageSettings = new Settings { SearchBudgetSeconds = 1, RegexTimeoutMilliseconds = 100 };
timedPageStore.Replace("timed", "000.txt", 0, 1, "live", new([new("", "txt", [new("正文", "PageDeadlineNeedle")])]));
for (var i = 1; i <= 20; i++)
{
    timedPageStore.Replace("timed", $"{i:D3}.txt", i, 1, "live", new([new("", "txt", [new("正文", slowCandidate)])]));
}
timedPageStore.Replace("timed", "021.txt", 21, 1, "live", new([new("", "txt", [new("正文", "PageDeadlineNeedle")])]));
var timedRequest = new SearchRequest(timedPageQuery, Regex: true, Limit: 100, Sort: "文件名", Paged: true);
var timedPage = timedPageStore.Search(timedRequest, default, timedPageSettings);
Check(timedPage.Hits is [{ Path: "000.txt" }] && timedPage.Next is { Matched: 1 } && timedPage.Next.Path != "000.txt" && timedPage.Warning.Contains("下一页"), "单页超时保留已找到的结果，从最后检查的候选继续");
var timedMatches = new List<string>();
var timedExamined = timedPage.Examined;
for (var i = 0; i < 5 && timedPage.Next != null; i++)
{
    timedPage = timedPageStore.Search(timedRequest with { Cursor = timedPage.Next }, default, timedPageSettings);
    timedMatches.AddRange(timedPage.Hits.Select(hit => hit.Path));
    Check(timedPage.Examined > timedExamined, "超时续页继续推进候选检查位置");
    timedExamined = timedPage.Examined;
}
Check(timedMatches.SequenceEqual(new[] { "021.txt" }) && timedPage.Next == null && timedPage.Examined == 22, "超时续页最终找到后续命中，既不重复也不跳过候选");
pagedStore.Replace("page", "z-new.txt", 1, 1, "live", new([new("", "txt", [new("正文", "PageNeedle")])]));
var afterAppend = pagedStore.Search(boundedRequest with { Cursor = pageOne.Next }, default, boundedSettings);
Check(afterAppend.Hits.Select(h => h.Id).SequenceEqual(pageTwo.Hits.Select(h => h.Id)) && afterAppend.Warning.Contains("索引已更新"), "新文档不会插入已有搜索的分页范围");
var evolvingProfile = new Profile(Path.Combine(root, "evolving-page-profile"));
var evolvingStore = new IndexStore(evolvingProfile);
var evolvingHit = new Extraction([new("", "txt", [new("正文", "EvolvingPageNeedle")])]);
foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt", "f.txt", "g.txt", "h.txt" })
{
    evolvingStore.Replace("evolving", name, 1, 1, "live", evolvingHit);
}
using (var legacyDb = new SqliteConnection($"Data Source={evolvingProfile.Database}"))
{
    legacyDb.Open();
    using var legacy = legacyDb.CreateCommand();
    legacy.CommandText = "ALTER TABLE documents DROP COLUMN search_changed_revision";
    legacy.ExecuteNonQuery();
}
evolvingStore = new IndexStore(evolvingProfile);
_ = new ChangeStore(evolvingProfile);
var evolvingRequest = new SearchRequest("EvolvingPageNeedle", SourceId: "evolving", Limit: 2, Sort: "文件名", Paged: true);
var evolvingFirst = evolvingStore.Search(evolvingRequest, default);
Check(evolvingFirst.Hits.Select(h => h.Path).SequenceEqual(new[] { "a.txt", "b.txt" }) && evolvingFirst.Next != null, "旧索引增加变更版本后可直接搜索已有正文");
evolvingStore.MovePath("evolving", "a.txt", "y-moved.txt");
evolvingStore.MovePath("evolving", "c.txt", "cz-moved.txt");
evolvingStore.Replace("evolving", "d.txt", 2, 1, "live", evolvingHit);
evolvingStore.RemovePath("evolving", "e.txt");
evolvingStore.Failure("evolving", "f.txt", 2, 1, "live", "内容已过期");
evolvingStore.Replace("evolving", "bz-new.txt", 2, 1, "live", evolvingHit);
var evolvingNext = evolvingStore.Search(evolvingRequest with { Limit = 2, Cursor = evolvingFirst.Next }, default);
Check(evolvingNext.Hits.Select(h => h.Path).SequenceEqual(new[] { "g.txt", "h.txt" }) && evolvingNext.Total == null && evolvingNext.Limited && evolvingNext.Warning.Contains("重新搜索"), "原搜索继续翻页并排除新增、重提取、改名、删除和过期文档");
var ongoingRequest = evolvingRequest with { Limit = 1 };
var ongoingFirst = evolvingStore.Search(ongoingRequest, default);
evolvingStore.Replace("evolving", "zz-new.txt", 3, 1, "live", evolvingHit);
var ongoingNext = evolvingStore.Search(ongoingRequest with { Cursor = ongoingFirst.Next }, default);
Check(ongoingNext.Next != null && ongoingNext.Next.Revision == ongoingFirst.Next!.Revision && ongoingNext.Next.MaxId == ongoingFirst.Next.MaxId && ongoingNext.Warning.Contains("可继续翻页"), "索引更新后继续提供翻页位置，并沿用搜索开始时的上界");
var latestEvolving = evolvingStore.Search(evolvingRequest with { Limit = 20 }, default);
Check(latestEvolving.Hits.Select(h => h.Path).SequenceEqual(new[] { "b.txt", "bz-new.txt", "cz-moved.txt", "d.txt", "f.txt", "g.txt", "h.txt", "y-moved.txt", "zz-new.txt" }), "重新搜索后纳入最新索引");
var configuredTimeout = false;
try
{
    new QueryPlan(new("(a+)+$", Regex: true), 2).Match(new string('a', 10000) + "!");
}
catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex)
{
    configuredTimeout = ex.MatchTimeout == TimeSpan.FromMilliseconds(2);
}
Check(configuredTimeout, "单文档正则使用配置的超时");
var treeProfile = new Profile(Path.Combine(root, "tree-profile"));
var treeIndex = new IndexStore(treeProfile);
var treeQueue = new ChangeStore(treeProfile);
var treeOld = Path.Combine(root, "tree-old");
var treeNew = Path.Combine(root, "tree-new");
var treeFile = Path.Combine(treeOld, "child.txt");
treeIndex.Replace("tree", treeFile, 1, 1, "t", new([new("", "txt", [new("正文", "TreeMoveToken")]) ]));
treeQueue.Catalog("tree", new(123, 1, "child.txt", 0, 1, 0), treeFile, "t");
treeIndex.MovePath("tree", treeOld, treeNew);
Check(treeIndex.Search(new("TreeMoveToken"), default).Hits.Single().Path == Path.Combine(treeNew, "child.txt") && treeQueue.Find("tree", 123)!.Path == Path.Combine(treeNew, "child.txt"), "目录前缀替换同时更新子文件及持久目录映射");
treeIndex.RemovePath("tree", treeNew);
Check(treeIndex.Search(new("TreeMoveToken"), default).Hits.Count == 0, "目录前缀移除正确覆盖子文件");
var queue = new ChangeStore(regexProfile);
queue.Enqueue("r", "one");
var claimed = queue.Claim()!;
queue.Enqueue("r", "one");
Check(queue.Claim() == null, "同一路径处理中不会重复分配给其他线程");
queue.Complete(claimed);
Check(queue.Pending() == 1, "处理期间的新变化不会被旧任务完成覆盖");
claimed = queue.Claim()!;
queue.Recover();
Check(queue.Claim() != null, "中断任务可从持久队列恢复");
queue.Complete(claimed);
Check(queue.Pending() == 0, "同版本任务完成后移除");
var recordsProfile = new Profile(Path.Combine(root, "records"));
var recordsIndex = new IndexStore(recordsProfile);
var recordsQueue = new ChangeStore(recordsProfile);
for (var i = 0; i < 175; i++)
{
    var sample = $"sample-{i:D3}.txt";
    recordsIndex.Failure("r", sample, 1, 1, "r", "测试问题");
    recordsQueue.Enqueue("r", sample);
    recordsQueue.Complete(recordsQueue.Claim()!, history: new(1, sample, "等待手动重试", "测试问题"));
}
List<IndexRecord> ReadAll(Func<IndexPageRequest, IndexPage> read)
{
    var rows = new List<IndexRecord>();
    var request = new IndexPageRequest();
    while (true)
    {
        var page = read(request);
        rows.AddRange(page.Items);
        if (!page.More)
            return rows;
        request = request with { Before = page.Items[^1].Id };
    }
}
Check(ReadAll(recordsQueue.History).Select(i => i.Path).SequenceEqual(Enumerable.Range(0, 175).Reverse().Select(i => $"sample-{i:D3}.txt")), "历史跨越100条，逐页完整且最新在前");
Check(ReadAll(recordsIndex.Issues).Select(i => i.Path).Distinct().Count() == 175, "问题列表跨越100条，逐页完整");
var reopened = new ChangeStore(recordsProfile);
Check(reopened.History(new()).Total == 175, "重开数据库后历史仍然可读");
const string latestProblem = "sample-174.txt";
recordsQueue.Enqueue("r", latestProblem);
var activeRecord = recordsQueue.Claim()!;
recordsQueue.ClearHistory();
recordsIndex.ClearIssues();
Check(recordsQueue.History(new()).Total == 0 && recordsIndex.Issues(new()).Total == 0 && recordsIndex.Issues(new(IncludeViewed: true)).Total == 175 && recordsQueue.Pending() == 1, "分别清空两种列表，已查看问题与运行任务保留");
recordsQueue.PruneHistory();
recordsIndex.Failure("r", latestProblem, 1, 1, "r", "测试问题");
recordsQueue.Complete(activeRecord, history: new(1, latestProblem, "等待手动重试"));
Check(recordsIndex.Issues(new()).Total == 0 && recordsQueue.History(new()).Items.Single().Path == latestProblem, "同版本同原因仍为已查看，清空后的完成记录可见");
recordsIndex.Failure("r", latestProblem, 2, 1, "r", "测试问题");
Check(recordsIndex.Issues(new()).Items.Single().Path == latestProblem, "文件版本变化后问题重新显示");
recordsIndex.ClearIssues();
recordsIndex.Failure("r", latestProblem, 2, 1, "r", "其他原因");
var issueToRetry = recordsIndex.Issues(new()).Items.Single();
Check(issueToRetry.Error == "其他原因" && recordsQueue.RetryIssues([new(issueToRetry.Source, issueToRetry.Path, issueToRetry.Id)]) == 1, "失败原因改变后重新显示并可提交重试");
var manual = recordsQueue.Claim()!;
Check(manual.Force && manual.Attempts == 0 && manual.Path == latestProblem, "手动重试强制提取并重置退避次数");
recordsIndex.Replace("r", latestProblem, 2, 1, "r", new([new("", "txt", [new("正文", "RetryRecoveredNeedle")])]));
recordsQueue.Complete(manual, history: new(1, latestProblem, "已索引"));
Check(recordsIndex.Issues(new(IncludeViewed: true)).Total == 174 && recordsIndex.Search(new("RetryRecoveredNeedle"), default).Hits.Count == 1, "重试成功移除问题并恢复正文搜索");
using (var journal = new NtfsJournal(root))
{
    Check(journal.Resolve(NtfsJournal.IdOf(root))?.Equals(root, StringComparison.OrdinalIgnoreCase) == true, "文件标识解析回原路径");
    var before = journal.Query();
    var journalFile = Path.Combine(root, "journal-native.txt");
    File.WriteAllText(journalFile, "NativeJournalNeedle", new UTF8Encoding(false));
    var after = journal.Query();
    var cursor = before.Next;
    var found = false;
    while (cursor < after.Next)
    {
        var page = journal.Read(after, cursor);
        found |= page.Entries.Any(e => e.Id == NtfsJournal.IdOf(journalFile));
        if (page.Next <= cursor) break;
        cursor = page.Next;
    }
    Check(found, "系统变更日志原生接口捕获真实文件创建");
}
var zipPath = Path.Combine(root, "outer.zip");
using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
{
    var item = zip.CreateEntry("子目录/inside.txt");
    using var writer = new StreamWriter(item.Open(), new UTF8Encoding(false));
    writer.Write("归档成员独特内容");
}
var archive = new Extractor(settings).Extract(zipPath);
Check(archive.Documents.Any(d => d.Member == "子目录/inside.txt" && d.Segments.Any(s => s.Text.Contains("独特"))), "归档成员提取和路径");
var zipAllowed = new Extractor(settings with { Extensions = ["zip", "txt"] }, null, "inside.txt").Extract(zipPath);
Check(zipAllowed.Documents.All(d => !d.Segments.Any(segment => segment.Text.Contains("独特"))), "压缩包成员使用排除规则");
Check(new Extractor(settings with { Extensions = ["zip"] }).Extract(zipPath).Documents.All(d => d.Segments.Count == 0), "压缩包成员使用后缀选择");
Check(new Extractor(settings with { Extensions = ["zip", "txt"] }).Extract(zipPath).Documents.Any(d => d.Segments.Any(segment => segment.Text.Contains("独特"))), "恢复成员后缀选择后原压缩包可重新提取");
var archiveLimitPath = Path.Combine(root, "archive-limit.zip");
using (var zip = ZipFile.Open(archiveLimitPath, ZipArchiveMode.Create))
{
    foreach (var name in new[] { "first.txt", "second.txt" })
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(name);
    }
}
var archiveLimited = new Extractor(settings with { MaxArchiveDocuments = 1 }).Extract(archiveLimitPath);
Check(archiveLimited.Documents.Count(doc => doc.Segments.Count > 0) == 1 && archiveLimited.Documents.Any(doc => doc.Error.Contains("超过 1 项")), "归档条数上限生效并保留已提取成员");
var gzPath = Path.Combine(root, "wrapped.txt.gz");
using (var gzip = new GZipStream(File.Create(gzPath), CompressionLevel.SmallestSize))
{
    gzip.Write(Encoding.UTF8.GetBytes("压缩流文字验证"));
}
Check(new Extractor(settings).Extract(gzPath).Documents.Any(d => d.Segments.Any(s => s.Text.Contains("压缩流文字"))), "GZip 无名称头的成员识别");
var tarPath = Path.Combine(root, "archive.tar");
using (var tar = new System.Formats.Tar.TarWriter(File.Create(tarPath)))
{
    tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "member.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("组合归档文字")) });
}
var tgzPath = Path.Combine(root, "archive.tgz");
using (var gzip = new GZipStream(File.Create(tgzPath), CompressionLevel.SmallestSize))
using (var inputTar = File.OpenRead(tarPath))
{
    inputTar.CopyTo(gzip);
}
Check(new Extractor(settings).Extract(tgzPath).Documents.Any(d => d.Segments.Any(s => s.Text.Contains("组合归档"))), "TAR 与 GZip 组合归档");
var tarGzipPath = Path.Combine(root, "archive.tar.gz");
using (var gzip = new GZipStream(File.Create(tarGzipPath), CompressionLevel.SmallestSize))
using (var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Ustar))
{
    using var script = new MemoryStream(Encoding.UTF8.GetBytes("TarScriptCompatibilityNeedle"));
    using var binary = new MemoryStream(new byte[8192]);
    tar.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "bin/prepare.sh") { DataStream = script });
    tar.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "bin/payload.bin") { DataStream = binary });
}
var tarSettings = settings with { Extensions = ["gz", "sh"] };
var tarGzip = new Extractor(tarSettings).Extract(tarGzipPath);
Check(tarGzip.Documents is [{ Member: "bin/prepare.sh", State: "已索引" }] && tarGzip.Documents[0].Segments.Single().Text == "TarScriptCompatibilityNeedle", "双后缀归档读取脚本并跳过未启用的二进制成员");
var excludedTar = new Extractor(tarSettings, null, "prepare.sh").Extract(tarGzipPath);
Check(excludedTar.Documents.All(d => d.State == "已索引" && d.Segments.Count == 0), "双后缀归档继续应用成员排除规则");
var tarBudget = new Extractor(tarSettings with { MaxExpandedBytes = 4096 }).Extract(tarGzipPath);
Check(tarBudget.Documents is [{ State: "失败" }] && tarBudget.Documents[0].Error.Contains("超过解压") && tarBudget.Documents[0].Segments.Count == 0, "跳过的归档成员仍受累计解压限额约束");
var shortTarGzipPath = Path.Combine(root, "short-footer.tar.gz");
File.WriteAllBytes(shortTarGzipPath, File.ReadAllBytes(tarGzipPath)[..^4]);
var shortTarGzip = new Extractor(tarSettings).Extract(shortTarGzipPath);
Check(shortTarGzip.Documents is [{ State: "失败" }] && shortTarGzip.Documents[0].Segments.Count == 0, "压缩尾部截断时不入库前面已读出的脚本");
var nestedTar = Path.Combine(root, "nested.tar.gz");
using (var gzip = new GZipStream(File.Create(nestedTar), CompressionLevel.SmallestSize))
using (var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Ustar))
using (var innerTar = File.OpenRead(tarPath))
{
    tar.WriteEntry(new System.Formats.Tar.UstarTarEntry(System.Formats.Tar.TarEntryType.RegularFile, "inner.tar") { DataStream = innerTar });
}
Check(new Extractor(settings).Extract(nestedTar).Documents.Any(d => d.Member == "inner.tar ! member.txt" && d.Segments.Single().Text == "组合归档文字"), "内层 TAR 保留成员链和正文");
var standaloneXz = Path.Combine(root, "xz-text.xz");
var xzBytes = Convert.FromBase64String("/Td6WFoAAATm1rRGAgAhARYAAAB0L+WjAQAMWHpUZXh0TmVlZGxlCgAAAAC4bmwd1nAC8wABJQ1xGcS2H7bzfQEAAAAABFla");
File.WriteAllBytes(standaloneXz, xzBytes);
Check(new Extractor(settings).Extract(standaloneXz).Documents is [{ Format: "txt", State: "已索引", Segments: [{ Text: "XzTextNeedle\n" }] }], "独立 XZ 无扩展名文本可索引");
Check(new Extractor(settings with { Extensions = ["xz"] }).Extract(standaloneXz).Documents.All(d => d.Segments.Count == 0), "独立 XZ 文本遵守 txt 开关");
var tarXz = Path.Combine(root, "xz-tar.xz");
File.WriteAllBytes(tarXz, Convert.FromBase64String("/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4Cf/AHBdADSbis02A4Fl7HSOMMbLwG2Hy5+0csg4isUGGx0nu2v3PfHSmbRsegz4oAK4u5n8SYzBF8b2kT51Bj0veDioh+6iMLQH1WiRXSEbaYWJ0HaI9oQo2kQRcBKy4NIQRb88oR6MnfRI2PkFOpWkVHx+/AAAzsIrh1iza20AAYwBgFAAAEWxohaxxGf7AgAAAAAEWVo="));
Check(new Extractor(settings).Extract(tarXz).Documents is [{ Member: "xz-tar.tar ! inside.txt", State: "已索引", Segments: [{ Text: "NestedXzTarNeedle\n" }] }], "独立 XZ 识别包裹的 TAR 并读取成员");
var binaryXz = Path.Combine(root, "xz-binary.xz");
File.WriteAllBytes(binaryXz, Convert.FromBase64String("/Td6WFoAAATm1rRGAgAhARYAAAB0L+WjAQADAAH//gBo95zdVmZvxQABHARvLJzBH7bzfQEAAAAABFla"));
Check(new Extractor(settings).Extract(binaryXz).Documents.All(d => d.Format != "txt" && d.Segments.Count == 0), "无后缀的 XZ 二进制内容不会误作文本");
var defectiveXz = Path.Combine(root, "xz-defective.xz");
File.WriteAllBytes(defectiveXz, xzBytes[..^4]);
Check(new Extractor(settings).Extract(defectiveXz).Documents is [{ State: "失败", Segments: [] }], "独立 XZ 拒绝被截断的尾部");
xzBytes[51] ^= 1;
File.WriteAllBytes(defectiveXz, xzBytes);
Check(new Extractor(settings).Extract(defectiveXz).Documents is [{ State: "失败", Segments: [] }], "独立 XZ 拒绝完整性校验值损坏的数据块");
var prefixPath = Path.Combine(root, "prefix-boundary.txt");
File.WriteAllText(prefixPath, "abc🐱tail", new UTF8Encoding(false));
Check(new Extractor(settings with { MaxTextChars = 4 }).Extract(prefixPath).Documents is [{ State: "部分索引", Segments: [{ Text: "abc" }] }], "超限前段保留完整 Unicode 字符");
var nested = Path.Combine(root, "nested.zip");
using (var zip = ZipFile.Open(nested, ZipArchiveMode.Create))
{
    zip.CreateEntryFromFile(zipPath, "inner.zip");
}
Check(new Extractor(settings).Extract(nested).Documents.Any(d => d.Member.Contains("inner.zip ! 子目录/inside.txt") && d.Segments.Any(s => s.Text.Contains("独特"))), "嵌套归档成员链");
var fixtureRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../.tools/fixtures"));
foreach (var fixture in new[] { "Rar.rar", "Rar.solid.rar", "Rar5.rar", "7Zip.solid.7z", "7Zip.nonsolid.7z", "Rar.multi.part01.rar" })
{
    var fixturePath = Path.Combine(fixtureRoot, fixture);
    if (File.Exists(fixturePath))
    {
        var result = new Extractor(settings).Extract(fixturePath);
        Check(result.Documents.Any(d => d.Segments.Any(s => s.Text.Length > 100)) && result.Documents.All(d => d.State != "失败"), "上游归档实样：" + fixture);
    }
}
var encryptedFixture = Path.Combine(fixtureRoot, "7Zip.LZMA.Aes.7z");
if (File.Exists(encryptedFixture))
{
    Check(new Extractor(settings, "testpassword").Extract(encryptedFixture).Documents.Any(d => d.Segments.Any(s => s.Text.Length > 100)), "加密 7z 使用密码提取");
}
Check(Extractor.SecondaryVolume("sample.part02.rar") && !Extractor.SecondaryVolume("sample.part01.rar") && Extractor.SecondaryVolume("sample.7z.002"), "分卷主次识别避免重复索引");
var docx = Path.Combine(root, "document.docx");
using (var zip = ZipFile.Open(docx, ZipArchiveMode.Create))
{
    using var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open(), new UTF8Encoding(false));
    writer.Write("<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>文档正文</w:t></w:r><w:r><w:t>中文测试</w:t></w:r></w:p></w:body></w:document>");
}
Check(new Extractor(settings).Extract(docx).Documents.Single().Segments.Single().Text == "文档正文中文测试", "Word 文字运行合并");
Check(new Extractor(settings with { MaxStructuredXmlChars = 20 }).Extract(docx).Documents.Single().State == "失败", "Office 包中的结构化 XML 受所设文字上限限制");
var excel = Path.Combine(root, "book.xlsx");
using (var zip = ZipFile.Open(excel, ZipArchiveMode.Create))
{
    var parts = new Dictionary<string, string>
    {
        ["[Content_Types].xml"] = "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>",
        ["_rels/.rels"] = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>",
        ["xl/workbook.xml"] = "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='业务数据' sheetId='1' r:id='rId1'/></sheets></workbook>",
        ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet' Target='worksheets/sheet1.xml'/></Relationships>",
        ["xl/worksheets/sheet1.xml"] = "<worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetData><row r='1'><c r='A1' t='inlineStr'><is><t>工作表内容</t></is></c></row></sheetData></worksheet>"
    };
    foreach (var part in parts)
    {
        using var writer = new StreamWriter(zip.CreateEntry(part.Key).Open(), new UTF8Encoding(false));
        writer.Write(part.Value);
    }
}
var sheet = new Extractor(settings).Extract(excel).Documents.Single().Segments.Single();
Check(sheet.Location.Contains("业务数据") && sheet.Text.Contains("工作表内容"), "Excel 工作表与内容定位");
var pdfPath = Path.Combine(root, "sample.pdf");
var builder = new PdfDocumentBuilder();
var font = builder.AddStandard14Font(Standard14Font.Helvetica);
builder.AddPage(PageSize.A4).AddText("UniquePdfContent", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
File.WriteAllBytes(pdfPath, builder.Build());
Check(new Extractor(settings).Extract(pdfPath).Documents.Single().Segments.Single().Text.Contains("UniquePdfContent"), "PDF 按页文字提取");
var imagePath = Path.Combine(root, "ocr.png");
File.WriteAllBytes(imagePath, PdfRenderer.Render(File.ReadAllBytes(pdfPath), 0).GetAwaiter().GetResult());
var smallPdfImage = PdfRenderer.Render(File.ReadAllBytes(pdfPath), 0, 160).GetAwaiter().GetResult();
using (var decoded = OpenCvSharp.Cv2.ImDecode(smallPdfImage, OpenCvSharp.ImreadModes.Color))
    Check(decoded.Width == 160, "PDF 页面渲染使用配置的最大宽度");
var pixelLimited = new Extractor(settings with { Ocr = true, MaxOcrImagePixels = 1 }).Extract(imagePath).Documents.Single();
Check(pixelLimited.Error.Contains("1 像素上限") && pixelLimited.Segments.Count == 0, "识别像素限制生效并报告有效上限");
var ocrResult = new Extractor(settings with { Ocr = true, OcrLanguages = "eng" }).Extract(imagePath);
Check(ocrResult.Documents.Single().Segments.Any(s => s.Text.Contains("Unique", StringComparison.OrdinalIgnoreCase)), "离线识别与 PDF 原页渲染");
var chineseImage = Path.Combine(root, "chinese-ocr.png");
Exception? drawingError = null;
var drawingThread = new Thread(() =>
{
    try
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(System.Windows.Media.Brushes.White, null, new System.Windows.Rect(0, 0, 900, 130));
            var formatted = new System.Windows.Media.FormattedText("中文检索冻结故障", System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), System.Windows.FlowDirection.LeftToRight, new System.Windows.Media.Typeface("Microsoft YaHei"), 54, System.Windows.Media.Brushes.Black, 1);
            context.DrawText(formatted, new System.Windows.Point(30, 30));
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(900, 130, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var output = File.Create(chineseImage);
        encoder.Save(output);
    }
    catch (Exception ex)
    {
        drawingError = ex;
    }
});
drawingThread.SetApartmentState(ApartmentState.STA);
drawingThread.Start();
drawingThread.Join();
if (drawingError != null)
{
    throw drawingError;
}
var noteImagePath = Path.Combine(root, "图片作业.ziw");
using (var note = ZipFile.Open(noteImagePath, ZipArchiveMode.Create))
{
    using (var html = new StreamWriter(note.CreateEntry("index.html").Open(), Encoding.UTF8))
    {
        html.Write("<html><head><title>无标题</title></head><body><img src='./img/ocr.png'><img src='img/ocr.png'></body></html>");
    }
    note.CreateEntryFromFile(chineseImage, "img/ocr.png");
}
var imageNote = new Extractor(settings with { Ocr = true }).Extract(noteImagePath).Documents.Single();
Check(imageNote.State == "已索引" && imageNote.Segments is [{ Text: "图片作业" }, var recognizedNote] && recognizedNote.Text.Replace(" ", "").Contains("中文检索冻结故障"), "图片笔记回退到文件名，同一图片只识别一次，正文可检索");
Check(new Extractor(settings with { Ocr = false }).Extract(noteImagePath).Documents is [{ State: "部分索引", Segments: [{ Text: "图片作业" }] }], "关闭识别时保留文件名并说明图片正文未收录");
noteProfile.Save(settings with { Sources = [new("wiz", root)] });
noteIndex.Replace("wiz", noteImagePath, 1, 1, "old", new([new("", "ziw", [new("标题", "无标题")])]));
noteIndex.Replace("wiz", lockedNote, 1, 1, "old", new([new("", "ziw", [], "需密码", "加密")]));
using (var migrationIndexer = new Indexer(noteProfile, ""))
{
    var selected = noteQueue.Claim();
    Check(selected?.Path == noteImagePath && selected.Force && noteQueue.Pending() == 1, "旧笔记升级仅排队缺正文项，跳过已有正文和需证书项");
    noteQueue.Complete(selected!);
}
using (var restartedMigration = new Indexer(noteProfile, ""))
{
    Check(noteQueue.Pending() == 0, "相同版本重启不重复补录笔记");
}
var chineseOcr = new Extractor(settings with { Ocr = true }).Extract(chineseImage);
Check(chineseOcr.Documents.Single().Segments.Any(s => s.Text.Replace(" ", "").Contains("中文检索冻结故障")), "简体中文与英文模型联合离线识别");
Check(chineseOcr.Documents.Single().Segments.Single().Recognition is { Engine: "PaddleOCR", Model: "PP-OCRv5-ChineseEnglish", MeanConfidence: > 0 }, "识别引擎、模型与置信度可追溯");
var rotatedPath = Path.Combine(root, "rotated.png");
using (var sourceImage = OpenCvSharp.Cv2.ImRead(chineseImage))
using (var rotatedImage = new OpenCvSharp.Mat())
{
    OpenCvSharp.Cv2.Rotate(sourceImage, rotatedImage, OpenCvSharp.RotateFlags.Rotate90Clockwise);
    rotatedImage.SaveImage(rotatedPath);
}
Check(new Extractor(settings with { Ocr = true }).Extract(rotatedPath).Documents.Single().Segments.Any(s => s.Text.Replace(" ", "").Contains("中文检索冻结故障")), "旋转九十度的中文图片识别");
var scanned = Path.Combine(root, "scanned.pdf");
var scannedBuilder = new PdfDocumentBuilder();
scannedBuilder.AddPage(PageSize.A4).AddPng(File.ReadAllBytes(chineseImage), new UglyToad.PdfPig.Core.PdfRectangle(40, 600, 550, 674));
File.WriteAllBytes(scanned, scannedBuilder.Build());
var scannedText = new Extractor(settings with { Ocr = true }).Extract(scanned);
Check(scannedText.Documents.Single().Segments.Any(s => s.Location == "第 1 页" && s.Text.Replace(" ", "").Contains("中文检索冻结故障") && s.Recognition?.Engine == "PaddleOCR"), "扫描 PDF 原页识别与页码追溯");
Check(new Extractor(settings).Extract(scanned).Documents.Single().State == "跳过", "关闭识别后扫描页显式报告跳过");
var mixed = Path.Combine(root, "mixed-scanned.pdf");
scannedBuilder.AddPage(PageSize.A4).AddText("NativeAfterScanNeedle", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), scannedBuilder.AddStandard14Font(Standard14Font.Helvetica));
File.WriteAllBytes(mixed, scannedBuilder.Build());
var partialPdf = new Extractor(settings with { Ocr = true, MaxOcrImagePixels = 1 }).Extract(mixed).Documents.Single();
Check(partialPdf.State == "部分索引" && partialPdf.Error.Contains("未完成文字识别的页码：1。") && partialPdf.Segments[1].Text.Contains("NativeAfterScanNeedle"), "扫描页受限时保留后面的原生文字页及原始页码");
var migrationProfile = new Profile(Path.Combine(root, "migration"));
var migration = new IndexStore(migrationProfile);
migration.UpgradeRecognition("legacy");
migration.Replace("ocr", chineseImage, 1, 2, "old", new([new("", "png", [new("图片文字", "中文检索头结故障")])]));
migration.Replace("ocr", path, 1, 2, "old", new([new("", "txt", [new("全文", "普通文本保持可用")])]));
Check(migration.UpgradeRecognition(PaddleTextRecognizer.Revision) && !migration.Unchanged("ocr", chineseImage, 1, 2, "new") && migration.Unchanged("ocr", path, 1, 2, "new"), "识别升级仅重提取相关文档");
Check(migration.Search(new("头结"), default).Hits.Single().State == "过期", "识别升级后的旧文字标记过期");
Check(!migration.UpgradeRecognition(PaddleTextRecognizer.Revision), "同一模型版本不重复触发重建");
migration.Replace("ocr", chineseImage, 1, 2, "new", chineseOcr);
var corrected = migration.Search(new("冻结"), default).Hits.Single();
Check(migration.GetPreview(corrected.Id)!.Segments.Single().Recognition?.Engine == "PaddleOCR" && migration.Search(new("头结"), default).Hits.Count == 0, "重新识别后关键词命中与预览元数据一致");
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var gbPath = Path.Combine(root, "gb.txt");
File.WriteAllBytes(gbPath, Encoding.GetEncoding("GB18030").GetBytes("国标中文编码"));
Check(new Extractor(settings).Extract(gbPath).Documents.Single().Segments.Single().Text == "国标中文编码", "GB18030 只读解码");
var exclusion = new Source("rules", root, Excludes: "node_modules;*.log;秘密目录");
Check(Indexer.Excluded(Path.Combine(root, "node_modules", "a.txt"), exclusion, profile.Root), "目录排除");
Check(!Indexer.Excluded(Path.Combine(root, "my_node_modules", "a.txt"), exclusion, profile.Root), "目录排除保持边界");
Check(Indexer.Excluded(Path.Combine(root, "a.log"), exclusion, profile.Root), "通配符排除");
Check(Indexer.Excluded(profile.Database, exclusion, profile.Root), "索引目录自动排除");
store.Replace(source, path, 2, 3, "second", new([new("", "txt", [new("全文", "替换后的内容")])]));
Check(store.Search(new("冻结"), default).Hits.Count == 0 && store.Search(new("替换"), default).Hits.Count == 1, "原子替换后旧索引移除");
store.Failure(source, path, 2, 3, "second", "模拟文件忙碌");
Check(store.Search(new("替换"), default).Hits.Single().State == "过期", "失败保留旧文字并标识过期");
store.Reconcile(source, "third");
Check(store.Search(new("替换"), default).Hits.Count == 0, "完整扫描后同步删除");
var limited = new Extractor(settings with { MaxFileBytes = 2 }).Extract(path);
Check(limited.Documents.Single().State == "受限", "大小限制显式报告");
profile.SavePassword(new(path, "SampleSecret-中文"));
Check(profile.PasswordFor(path) == "SampleSecret-中文" && !File.ReadAllText(Path.Combine(profile.Root, "passwords.json")).Contains("SampleSecret"), "密码按当前用户加密存储");
var canceled = new CancellationToken(true);
var canceledCorrectly = false;
try
{
    store.Search(new("x"), canceled);
}
catch (OperationCanceledException)
{
    canceledCorrectly = true;
}
catch (Microsoft.Data.Sqlite.SqliteException)
{
    canceledCorrectly = true;
}
Check(canceledCorrectly, "取消查询传播");
var integrationRoot = Path.Combine(root, "integration");
var samples = Path.Combine(integrationRoot, "samples");
Directory.CreateDirectory(samples);
var live = Path.Combine(samples, "live.txt");
File.WriteAllText(live, "持久化验证 OldNeedle", new UTF8Encoding(false));
var liveProfile = new Profile(Path.Combine(integrationRoot, "profile"));
var liveImage = Path.Combine(samples, "中文图片.png");
File.Copy(chineseImage, liveImage);
liveProfile.Save(settings with { Ocr = true, Sources = [new("live", samples)] });
var legacyIndex = new IndexStore(liveProfile);
legacyIndex.UpgradeRecognition("legacy");
legacyIndex.Replace("live", liveImage, File.GetLastWriteTimeUtc(liveImage).Ticks, new FileInfo(liveImage).Length, "legacy", new([new("", "png", [new("图片文字", "中文检索头结故障")])]));
var hostPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/AnytxtPlus.Host/bin/Debug/net10.0-windows10.0.19041.0/AnytxtPlus.Host.exe"));
var repairFiles = Directory.CreateDirectory(Path.Combine(root, "member-samples")).FullName;
var repairProfile = new Profile(Path.Combine(root, "member-profile"));
repairProfile.Save(settings with { Sources = [new("repair", repairFiles)] });
var repairPath = Path.Combine(repairFiles, "parts.zip");
using (var repairArchive = ZipFile.Open(repairPath, ZipArchiveMode.Create))
{
    using (var good = repairArchive.CreateEntry("good.txt").Open())
    {
        good.Write("StableSearchNeedle"u8);
    }
    using var damagedEntry = repairArchive.CreateEntry("damaged.txt").Open();
    damagedEntry.Write(Encoding.ASCII.GetBytes(new string('x', 80) + "BeforeGap"));
    damagedEntry.WriteByte(0xff);
    damagedEntry.Write("AfterGap search"u8);
}
var originalVersion = Extractor.Version(repairPath);
var repairStore = new IndexStore(repairProfile);
repairStore.Replace("repair", repairPath, originalVersion.Modified, originalVersion.Signature, "live", new([new("good.txt","txt",[new("全文","StableSearchNeedle")]),new("damaged.txt","txt",[],"失败","DecoderFallbackException：测试")]));
var goodId = repairStore.Search(new("StableSearchNeedle"), default).Hits.Single().Id;
long damagedId;
using (var connection = new SqliteConnection($"Data Source={repairProfile.Database}"))
{
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM documents WHERE member='damaged.txt'";
    damagedId = (long)command.ExecuteScalar()!;
}
using (var repairIndexer = new Indexer(repairProfile, hostPath))
{
    var retry = new TextRepairRequest("repair",repairPath,originalVersion.Modified,originalVersion.Signature,[new(damagedId,"damaged.txt"),new(goodId,"good.txt")],true);
    Check(await repairIndexer.RepairFailedText(retry, default) == 1, "归档定向提交只接受现存的失败成员");
    Check(await repairIndexer.RepairFailedText(retry, default) == 0 && repairStore.Search(new("StableSearchNeedle"), default).Hits.Single().Id == goodId, "重复请求不会更新已经成功的成员或替换原有成员 ID");
    Check(repairStore.Search(new("AfterGap"), default).Hits.Single().State == "部分索引" && repairStore.Search(new("BeforeGap.*AfterGap",Regex:true,Multiline:true), default).Hits.Count == 0, "片段可独立搜索，跨越损坏字节的正则不命中");
}
Process StartHost(Profile? selectedProfile = null)
{
    var info = new ProcessStartInfo(hostPath) { UseShellExecute = false, CreateNoWindow = true };
    info.ArgumentList.Add("--profile");
    info.ArgumentList.Add((selectedProfile ?? liveProfile).Root);
    return Process.Start(info) ?? throw new IOException("测试后台未能启动。");
}
var client = new PipeClient(liveProfile);
async Task WaitFor(Func<Task<bool>> condition, string name)
{
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed < TimeSpan.FromSeconds(40))
    {
        try
        {
            if (await condition())
            {
                Check(true, name);
                return;
            }
        }
        catch (TimeoutException)
        {
        }
        await Task.Delay(300);
    }
    throw new TimeoutException("验证超时：" + name);
}
var host = StartHost();
try
{
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("OldNeedle"))).Hits.Count == 1, "后台进程、命名管道与持久索引连通");
    await client.Call<bool>("pause", true);
    Check((await client.Call<IndexStatus>("status")).Paused, "后台暂停控制");
    File.WriteAllText(live, "持久化验证 NewNeedle", new UTF8Encoding(false));
    await client.Call<bool>("pause", false);
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"))).Hits.Count == 1, "文件变化后增量更新");
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("冻结"))).Hits.Count == 1, "后台升级后自动重新识别旧图片索引");
    var recognizedHit = (await client.Call<SearchResponse>("search", new SearchRequest("冻结"))).Hits.Single();
    var recognizedPreview = await client.Call<Preview>("preview", recognizedHit.Id);
    Check(recognizedPreview.Segments.Single().Recognition?.Engine == "PaddleOCR" && (await client.Call<SearchResponse>("search", new SearchRequest("头结"))).Hits.Count == 0, "工作进程识别结果、索引与预览保持一致");
    Check((await client.Call<SearchResponse>("search", new SearchRequest("OldNeedle"))).Hits.Count == 0, "增量更新不残留旧命中");
    var renamed = Path.Combine(samples, "renamed.txt");
    Check(Path.GetFullPath(renamed).StartsWith(Path.GetFullPath(integrationRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "重命名目标限制在测试目录");
    File.Move(live, renamed);
    await WaitFor(async () =>
    {
        var response = await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"));
        return response.Hits.Count == 1 && response.Hits[0].Path == renamed;
    }, "文件重命名同步且不重复");
    await WaitFor(async () => { var value = await client.Call<IndexStatus>("status"); return !value.Discovering && value.Pending == 0; }, "初始清单与提取任务完整结束");
    var baselineBeforeChanges = (await client.Call<IndexStatus>("status")).Baselines;
    for (var i = 0; i < 16; i++) File.WriteAllText(Path.Combine(samples, $"parallel-{i}.txt"), "ParallelNeedle " + i, new UTF8Encoding(false));
    await WaitFor(async () => (await client.Call<IndexStatus>("status")).Workers?.Count >= 2, "多线程提取确实同时处理不同文件");
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("ParallelNeedle"))).Hits.Count == 16, "变化队列完整处理并发新增文件");
    Check((await client.Call<IndexStatus>("status")).Baselines == baselineBeforeChanges, "并发文件变更不触发全目录或主文件表重新核对");
    var stampFile = Path.Combine(samples, "stamp.txt");
    File.WriteAllText(stampFile, "StampOld1", new UTF8Encoding(false));
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("StampOld1"))).Hits.Count == 1, "时间戳测试样本收录");
    var originalStamp = File.GetLastWriteTimeUtc(stampFile);
    File.WriteAllText(stampFile, "StampNew1", new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(stampFile, originalStamp);
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("StampNew1"))).Hits.Count == 1, "相同大小和时间戳的变化仍通过日志强制更新");
    var oldFolder = Path.Combine(samples, "folder-before");
    Directory.CreateDirectory(oldFolder);
    File.WriteAllText(Path.Combine(oldFolder, "nested.txt"), "FolderRenameNeedle", new UTF8Encoding(false));
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("FolderRenameNeedle"))).Hits.Count == 1, "新增子目录内容进入索引");
    var newFolder = Path.Combine(samples, "folder-after");
    Check(newFolder.StartsWith(integrationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "目录改名目标限制在测试目录");
    Directory.Move(oldFolder, newFolder);
    await WaitFor(async () => { var result = await client.Call<SearchResponse>("search", new SearchRequest("FolderRenameNeedle")); return result.Hits.Count == 1 && result.Hits[0].Path.StartsWith(newFolder + Path.DirectorySeparatorChar); }, "目录改名后子文件索引路径完整更新");
    var removedFile = Path.Combine(samples, "parallel-0.txt");
    var outsideFile = Path.Combine(integrationRoot, "moved-out.txt");
    Check(outsideFile.StartsWith(integrationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "移出索引范围的目标限制在测试目录");
    File.Move(removedFile, outsideFile);
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("ParallelNeedle"))).Hits.Count == 15, "移出索引范围同步移除记录而保留源文件");
    await client.Call<bool>("stop");
    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    host.Dispose();
    File.WriteAllText(renamed, "持久化验证 NewNeedle OfflineChangeNeedle", new UTF8Encoding(false));
    host = StartHost();
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"))).Hits.Count == 1, "后台重启后恢复持久索引");
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("OfflineChangeNeedle"))).Hits.Count == 1, "后台停止期间的变更由日志游标补漏");
    Check((await client.Call<IndexStatus>("status")).Baselines == 0, "重启增量补漏无需重新枚举主文件表");
    var loaded = await client.Call<Settings>("settings");
    await client.Call<bool>("save", loaded with { Sources = [loaded.Sources[0] with { Excludes = "renamed.txt" }] });
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"))).Hits.Count == 0, "排除规则变更同步移除索引");
    await client.Call<bool>("save", loaded);
    await WaitFor(async () => (await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"))).Hits.Count == 1, "撤销排除后重新收录");
    var offline = Path.Combine(integrationRoot, "offline");
    Check(Path.GetFullPath(offline).StartsWith(Path.GetFullPath(integrationRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "离线模拟目标限制在测试目录");
    Directory.Move(samples, offline);
    await client.Call<bool>("scan");
    await WaitFor(async () => (await client.Call<IndexStatus>("status")).Message.Contains("离线"), "根目录离线显式报告");
    Check((await client.Call<SearchResponse>("search", new SearchRequest("NewNeedle"))).Hits.Count == 1, "根目录离线保留已有索引");
    Directory.Move(offline, samples);
}
finally
{
    try
    {
        await client.Call<bool>("stop");
        await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
    finally
    {
        if (!host.HasExited)
        {
            host.Kill(true);
        }
        host.Dispose();
    }
}
var limitedProfile = new Profile(Path.Combine(integrationRoot, "limited-profile"));
limitedProfile.Save(settings with { Ocr = true, WorkerMemoryBytes = 64L * 1024 * 1024, Sources = [new("limited", samples)] });
var limitedClient = new PipeClient(limitedProfile);
using (var limitedHost = StartHost(limitedProfile))
{
    try
    {
        await WaitFor(async () => (await limitedClient.Call<IndexPage>("issues", new IndexPageRequest())).Items.Any(i => i.Error.Contains("内存限制")), "识别工作进程超出内存上限时受控终止并记录失败");
        Check((await limitedClient.Call<IndexStatus>("status")).Failed > 0, "识别受限时后台主机仍可响应");
    }
    finally
    {
        await limitedClient.Call<bool>("stop");
        await limitedHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
var cancelProfile = new Profile(Path.Combine(integrationRoot, "cancel-profile"));
var cancelSamples = Path.Combine(integrationRoot, "cancel-samples");
Directory.CreateDirectory(cancelSamples);
for (var i = 0; i < 400; i++) File.WriteAllText(Path.Combine(cancelSamples, $"scope-{i}.txt"), "ScopeCancellationNeedle " + i, new UTF8Encoding(false));
var cancelSettings = settings with { Sources = [new("cancel", cancelSamples)], ExtractConcurrency = 1 };
cancelProfile.Save(cancelSettings);
var cancelClient = new PipeClient(cancelProfile);
using (var cancelHost = StartHost(cancelProfile))
{
    try
    {
        await WaitFor(async () => (await cancelClient.Call<IndexStatus>("status")).Discovering, "首次清单发现任务已启动");
        await cancelClient.Call<bool>("save", cancelSettings with { Sources = [] });
        await WaitFor(async () => { var status = await cancelClient.Call<IndexStatus>("status"); return !status.Discovering && status.Pending == 0 && status.Workers?.Count == 0 && status.Indexed == 0 && status.Failed == 0; }, "发现期间移除来源立即取消且不保留索引和问题记录");
        await cancelClient.Call<bool>("save", cancelSettings);
        await WaitFor(async () => { var status = await cancelClient.Call<IndexStatus>("status"); return status.Indexed > 0; }, "重新添加相同来源后重新启动索引");
        await cancelClient.Call<bool>("save", cancelSettings with { Sources = [] });
        await Task.Delay(1500);
        var removedStatus = await cancelClient.Call<IndexStatus>("status");
        Check(removedStatus.Pending == 0 && removedStatus.Indexed == 0 && removedStatus.Failed == 0 && removedStatus.Workers?.Count == 0, "提取期间移除来源后旧任务不会回写或重新排队");
    }
    finally
    {
        await cancelClient.Call<bool>("stop");
        await cancelHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
var gapProfile = new Profile(Path.Combine(integrationRoot, "gap-profile"));
gapProfile.Save(settings with { Sources = [new("gap", samples)] });
_ = new IndexStore(gapProfile);
var gapChanges = new ChangeStore(gapProfile);
gapChanges.Save(new("gap", samples, "invalid-journal", 0, "监控中", "测试断档"));
gapChanges.SavePolicy("gap", IndexFormats.Fingerprint(gapProfile.Load(), gapProfile.Load().Sources[0]));
var gapClient = new PipeClient(gapProfile);
using (var gapHost = StartHost(gapProfile))
{
    try
    {
        await WaitFor(async () => (await gapClient.Call<IndexStatus>("status")).Monitors?.Any(m => m.State == "需要核对") == true, "日志断档明确显示需要核对");
        Check((await gapClient.Call<IndexStatus>("status")).Baselines == 0, "日志断档不静默触发全盘元数据枚举");
    }
    finally
    {
        await gapClient.Call<bool>("stop");
        await gapHost.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
Check(Extractor.PrimaryVolume("sample.part02.rar") == "sample.part01.rar" && Extractor.PrimaryVolume("sample.7z.002") == "sample.7z.001", "从分卷变化正确回溯主卷");
Console.WriteLine($"全部通过：{passed} 项；样本与结果保留于 {root}");
