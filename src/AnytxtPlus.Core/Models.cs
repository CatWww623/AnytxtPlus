using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AnytxtPlus.Core;

public sealed record Source(string Id, string Path, bool Enabled = true, string Excludes = IndexFormats.DefaultExcludes, List<string>? Extensions = null);
public sealed record Settings
{
    public const int DefaultTextChars = 16 * 1024 * 1024;
    public const int DefaultImagePixels = 64 * 1024 * 1024;
    public const int DefaultPdfRenderWidth = 2400;
    public const int DefaultOcrThreads = 2;
    public const int DefaultRegexTimeoutMilliseconds = 250;
    public const int SearchResultHardLimit = 5000;
    public List<Source> Sources { get; init; } = [];
    public List<string> Extensions { get; init; } = IndexFormats.Defaults;
    public int WizFormatVersion { get; init; }
    public int ExclusionsVersion { get; init; }
    public Dictionary<string, CustomPalette> CustomPalettes { get; init; } = [];
    public bool Dark { get; init; } = true;
    public string Theme { get; init; } = "";
    public string CustomColor { get; init; } = "#45B8AC";
    public double BackgroundOpacity { get; init; } = 1;
    public int ExtractConcurrency { get; init; } = 2;
    public bool Ocr { get; init; } = true;
    public string OcrLanguages { get; init; } = "chi_sim+eng";
    public int ScanMinutes { get; init; } = 15;
    public long MaxFileBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxExpandedBytes { get; init; } = 1024L * 1024 * 1024;
    public int MaxArchiveDepth { get; init; } = 3;
    public int MaxTextChars { get; init; } = DefaultTextChars;
    public int ExtractTimeoutSeconds { get; init; } = 120;
    public long WorkerMemoryBytes { get; init; } = 1536L * 1024 * 1024;
    public int MaxArchiveDocuments { get; init; } = 10000;
    public long MaxStructuredXmlChars { get; init; } = 64L * 1024 * 1024;
    public int MaxOcrImagePixels { get; init; } = DefaultImagePixels;
    public int PdfRenderWidth { get; init; } = DefaultPdfRenderWidth;
    public int HtmlCleanupTimeoutSeconds { get; init; } = 2;
    public int OcrConcurrency { get; init; } = 1;
    public int OcrThreads { get; init; } = DefaultOcrThreads;
    public int RegexTimeoutMilliseconds { get; init; } = DefaultRegexTimeoutMilliseconds;
    public int SearchBudgetSeconds { get; init; } = 30;
    public int SearchResultLimit { get; init; } = 100;
    public int SearchPagingVersion { get; init; }
    public int SearchResultCeiling { get; init; } = SearchResultHardLimit;
    public int PreviewTextChars { get; init; } = 200000;
}
public sealed class CustomPalette
{
    public int ColorCount { get; set; } = 2;
    public List<string> Colors { get; set; } = ["#9DDCC8", "#B9B5EB", "#F2C3DB"];
    public CustomPalette Copy() => new() { ColorCount = ColorCount, Colors = [.. Colors] };
}
public sealed record Segment(string Location, string Text, RecognitionDetails? Recognition = null, int? ByteStart = null);
public sealed record Extracted(string Member, string Format, List<Segment> Segments, string State = "已索引", string Error = "", bool Transient = false);
public sealed record Extraction(List<Extracted> Documents);
public sealed record SearchRequest(string Query, bool Regex = false, bool CaseSensitive = false, bool Multiline = false, string SourceId = "", string Extension = "", string PathFilter = "", int Limit = 300, string Operator = "包含", string Sort = "相关度", bool Paged = false, SearchCursor? Cursor = null);
public sealed record SearchCursor(string QueryKey, long Revision, long MaxId, long Id, long Modified, string Path, string Member, long Examined, int Matched, int RegexTimeouts, long ElapsedMs);
public sealed record Hit(long Id, string Name, string Path, string Member, string Format, string Location, string Snippet, int MatchStart, int MatchLength, long Modified, string State);
public sealed record SearchResponse(List<Hit> Hits, long Examined, long Matched, bool Limited, string Warning, long ElapsedMs, SearchCursor? Next = null, long? Total = null, long PageElapsedMs = 0);
public sealed record Preview(long Id, string Path, string Member, string State, string Error, long Modified, List<Segment> Segments);
public sealed record Issue(string Path, string State, string Error);
public sealed record WorkerProgress(int Worker, string Path, string Stage, string Error = "");
public sealed record IndexRecord(long Id, string Path, string State, string Error, long At, string Source = "", bool Viewed = false, long RetryAt = 0, bool Queued = false);
public sealed record IndexPageRequest(long Before = 0, bool IncludeViewed = false, string Keyword = "");
public sealed record IndexPage(List<IndexRecord> Items, long Total, bool More);
public sealed record FailedMember(long Id, string Member);
public sealed record TextRepairRequest(string Source, string Path, long Modified, long Size, List<FailedMember> Documents, bool AllowPartial = false, bool LegacyDocument = false, bool CompressedMember = false);
public sealed record TextSelection(string Source, string[] Members, bool AllowPartial, bool CompressedMember = false);
public sealed record IssueKey(string Source, string Path, long Id);
public sealed record RetryAllIssuesRequest(bool IncludeViewed = false, string Keyword = "");
public sealed record RetryAllIssuesResult(long Queued, long Skipped);
public sealed record RuntimeIdentity(string Version, string Path)
{
    public static RuntimeIdentity For(System.Reflection.Assembly assembly)
    {
        var attribute = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
        return new(attribute?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "未知", Environment.ProcessPath ?? assembly.Location);
    }
}
public sealed record IndexStatus(bool Running, bool Paused, string Current, long Discovered, long Processed, long Indexed, long Failed, string Message, List<Issue> Issues, long Pending = 0, long Succeeded = 0, long Unchanged = 0, long Retried = 0, bool Discovering = false, List<WorkerProgress>? Workers = null, List<WorkerProgress>? Recent = null, List<MonitorCheckpoint>? Monitors = null, long Baselines = 0, bool Recovering = false, RuntimeIdentity? Host = null);
public sealed record RpcRequest(string Method, string Payload = "");
public sealed record RpcResponse(bool Ok, string Payload, string Error = "");
public sealed record ArchivePassword(string Path, string Password);

public sealed class Profile
{
    public string Root { get; }
    public string Database => System.IO.Path.Combine(Root, "index.db");
    public string Config => System.IO.Path.Combine(Root, "settings.json");
    public string Pipe => "AnytxtPlus-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root.ToUpperInvariant())))[..24];
    public Profile(string? root = null)
    {
        Root = System.IO.Path.GetFullPath(root ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnytxtPlus"));
        Directory.CreateDirectory(Root);
    }
    public Settings Load()
    {
        var loaded = File.Exists(Config) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(Config, Encoding.UTF8)) ?? new() : new();
        if (loaded.SearchPagingVersion < 1)
        {
            loaded = loaded with { SearchPagingVersion = 1, SearchResultLimit = loaded.SearchResultLimit == 500 ? Math.Min(100, loaded.SearchResultCeiling) : loaded.SearchResultLimit };
        }
        if (loaded.ExclusionsVersion < 1)
        {
            loaded = loaded with { ExclusionsVersion = 1, Sources = loaded.Sources.Select(source => source with { Excludes = string.Join(';', (source.Excludes + ";" + IndexFormats.DefaultExcludes).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)) }).ToList() };
        }
        if (loaded.WizFormatVersion < 1)
        {
            static List<string> EnableNotes(List<string> extensions) => extensions.Append("ziw").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            loaded = loaded with { WizFormatVersion = 1, Extensions = EnableNotes(loaded.Extensions), Sources = loaded.Sources.Select(s => s.Extensions == null ? s : s with { Extensions = EnableNotes(s.Extensions) }).ToList() };
        }
        return loaded;
    }
    public void Save(Settings settings)
    {
        if (settings.OcrLanguages is not ("chi_sim+eng" or "chi_sim" or "eng"))
        {
            throw new ArgumentException("识别语言配置无效，请使用内置中英文模式。");
        }
        if (settings.MaxFileBytes < 1 || settings.MaxExpandedBytes < 1 || settings.MaxTextChars < 1024 || settings.MaxArchiveDepth < 0 || settings.MaxArchiveDepth > 10 || settings.ScanMinutes < 1 || settings.ExtractTimeoutSeconds < 1 || settings.WorkerMemoryBytes < 64L * 1024 * 1024 || settings.ExtractConcurrency is < 1 or > 8 || !double.IsFinite(settings.BackgroundOpacity) || settings.BackgroundOpacity is < .65 or > 1)
        {
            throw new ArgumentException("资源限制超出允许范围。");
        }
        if (settings.MaxArchiveDocuments < 1 || settings.MaxStructuredXmlChars < 1 || settings.MaxOcrImagePixels < 1 || settings.PdfRenderWidth < 1 || settings.HtmlCleanupTimeoutSeconds is < 1 or > int.MaxValue / 1000)
            throw new ArgumentException("高级解析限额须为正整数，网页清理超时不得超过 2147483 秒。");
        if (settings.OcrConcurrency is < 1 or > 8 || settings.OcrThreads is < 1 or > 8)
            throw new ArgumentException("识别任务并行数和每个任务的计算线程数须在 1～8 之间。");
        if (settings.RegexTimeoutMilliseconds is < 1 or int.MaxValue || settings.SearchBudgetSeconds < 1 || settings.SearchResultCeiling is < 1 or > Settings.SearchResultHardLimit || settings.SearchResultLimit < 1 || settings.SearchResultLimit > settings.SearchResultCeiling || settings.PreviewTextChars < 1)
            throw new ArgumentException("搜索和预览限额须为正整数，结果数须满足界面默认值 ≤ 后台上限 ≤ 5000。");
        var pending = Config + ".pending";
        File.WriteAllText(pending, JsonSerializer.Serialize(settings with { SearchPagingVersion = 1, WizFormatVersion = 1 }, new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(false));
        File.Move(pending, Config, true);
    }
    public string? PasswordFor(string path)
    {
        var vaultPath = System.IO.Path.Combine(Root, "passwords.json");
        if (!File.Exists(vaultPath))
        {
            return null;
        }
        var vault = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(vaultPath, Encoding.UTF8)) ?? [];
        var key = System.IO.Path.GetFullPath(path).ToUpperInvariant();
        return vault.TryGetValue(key, out var encrypted) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser)) : null;
    }
    public void SavePassword(ArchivePassword item)
    {
        var vaultPath = System.IO.Path.Combine(Root, "passwords.json");
        var vault = File.Exists(vaultPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(vaultPath, Encoding.UTF8)) ?? [] : new Dictionary<string, string>();
        var key = System.IO.Path.GetFullPath(item.Path).ToUpperInvariant();
        vault[key] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(item.Password), null, DataProtectionScope.CurrentUser));
        var pending = vaultPath + ".pending";
        File.WriteAllText(pending, JsonSerializer.Serialize(vault).ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(false));
        File.Move(pending, vaultPath, true);
    }
}
