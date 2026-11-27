using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AnytxtPlus.Core;

public sealed record FormatGroup(string Name, string Extensions, bool DefaultEnabled);
public static class IndexFormats
{
    public const string DefaultExcludes = ".git/;.svn/;tags/;Win7Debug/;Win7Release/;Debug/;Release/;.vs/;node_modules/;bin/;obj/;.tools/;*.sdf;*.log;*.tlog;*.obj;*.opensdf;baiduyun.downloading;*.baiduyun.downloading;*.baiduyun.downloading.cfg;*.baiduyun.p.downloading;*.baiduyun.pt2ptdownloading;*.baiduyun.pt2ptdownloading.cfg;*.baiduyun.uploading.cfg;*.baohetmp;*.bdre;*.bdtp;*.part;*.swp;*.td;*.td.cfg;*.tmp;*.crdownload;baoheShareFile.cfg;desktop.ini;.cache/;.vscode/;.history/;*.ipch";
    public static readonly FormatGroup[] Groups =
    [
        new("普通文本、日志、结构化文本", "txt md markdown log csv tsv json jsonl xml ini conf config yaml yml toml properties tex bib srt vtt", true),
        new("源代码、脚本、工程配置", "cs csproj sln slnx props targets c cpp h hpp cc cxx py pyw java kt kts go rs rb php js jsx ts tsx vue svelte css scss sql sh ps1 bat cmd r f90 asm gitignore editorconfig gradle cmake makefile dockerfile dockerignore env resx rc svg ipynb", true),
        new("网页", "html htm xhtml", true),
        new("PDF", "pdf", true),
        new("Word、PowerPoint、Excel", "docx docm doc pptx pptm ppt xlsx xls xlsm xlsb rtf", true),
        new("压缩包、压缩流", "zip zipx rar 7z tar gz tgz bz2 tbz2 xz txz", true),
        new("图片", "png jpg jpeg bmp tif tiff webp", false),
        new("开放文档、电子书、思维导图", "odt ods odp epub xmind ofd mm fb2", false),
        new("邮件与专有格式", "eml mht mhtml wps et dps one chm mobi azw azw3 djvu msg", false),
        new("为知笔记", "ziw", true)
    ];
    public static List<string> Defaults => Groups.Where(g => g.DefaultEnabled).SelectMany(g => g.Extensions.Split(' ')).Where(e => e != "log").ToList();
    public static List<string> All => Groups.SelectMany(g => g.Extensions.Split(' ')).ToList();
    public static bool Allows(string path, Settings settings, Source? source = null)
    {
        return (source?.Extensions ?? settings.Extensions).Contains(Extractor.Extension(path), StringComparer.OrdinalIgnoreCase);
    }
    public static string Fingerprint(Settings settings, Source source)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            source.Path,
            source.Enabled,
            source.Excludes,
            Extensions = (source.Extensions ?? settings.Extensions).Order(StringComparer.OrdinalIgnoreCase)
        }))));
    }
    public static bool OnlyAddedWizNotes(Settings settings, Source source, string oldFingerprint)
    {
        var extensions = source.Extensions ?? settings.Extensions;
        return extensions.Contains("ziw", StringComparer.OrdinalIgnoreCase) && Fingerprint(settings, source with { Extensions = extensions.Where(e => !e.Equals("ziw", StringComparison.OrdinalIgnoreCase)).ToList() }) == oldFingerprint;
    }
    public static bool ExcludedRelative(string relative, string rules)
    {
        var normalized = relative.Replace('\\', '/').Trim('/');
        var components = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in rules.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var rule = raw.Replace('\\', '/').TrimEnd('/');
            if (rule.Length == 0)
                continue;
            if (!rule.Contains('/'))
            {
                if (components.Any(c => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(rule, c, true)))
                    return true;
            }
            else if (normalized.Equals(rule, StringComparison.OrdinalIgnoreCase) || normalized.StartsWith(rule + "/", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
