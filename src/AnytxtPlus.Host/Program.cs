using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AnytxtPlus.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AnytxtPlus.Host;

internal static class Program
{
    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
    private static Settings WorkerSettings(Profile profile, string path, string? sourceId, out string excludes)
    {
        var settings = profile.Load();
        var source = sourceId == null ? settings.Sources.FirstOrDefault(s => path.StartsWith(s.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) : settings.Sources.Single(s => s.Id == sourceId && s.Enabled);
        excludes = source?.Excludes ?? "";
        return settings with { Extensions = source?.Extensions ?? settings.Extensions };
    }
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var probe = Argument(args, "--probe-journal");
        if (probe != null)
        {
            using var journal = new NtfsJournal(probe);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var count = journal.Enumerate(CancellationToken.None).LongCount();
            Console.Write(JsonSerializer.Serialize(new { Position = journal.Query(), Entries = count, ElapsedMs = timer.ElapsedMilliseconds, Resolved = journal.Resolve(NtfsJournal.IdOf(probe)) }));
            return 0;
        }
        var profile = new Profile(Argument(args, "--profile"));
        var input = Argument(args, "--extract");
        if (input != null)
        {
            try
            {
                var selection = args.Contains("--repair-input") ? JsonSerializer.Deserialize<TextSelection>(Console.ReadLine() ?? "") : null;
                var settings = WorkerSettings(profile, input, selection?.Source, out var excludes);
                var extractor = new Extractor(settings, profile.PasswordFor(input), excludes) { Selection = selection, PdfProgressOutput = args.Contains("--pdf-progress") ? Console.Out : null };
                Console.Write(JsonSerializer.Serialize(extractor.Extract(input)));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.Write(ex.Message);
                return 1;
            }
        }
        FileStream single;
        try
        {
            single = new FileStream(Path.Combine(profile.Root, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return 0;
        }
        using var owned = single;
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options => options.ServiceName = "AnytxtPlus");
        builder.Services.AddSingleton(profile);
        builder.Services.AddHostedService<Server>();
        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}

internal sealed class Server(Profile profile, IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly RuntimeIdentity HostIdentity = RuntimeIdentity.For(typeof(Server).Assembly);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var indexer = new Indexer(profile, Environment.ProcessPath!);
        var scan = Task.Run(() => indexer.Run(stoppingToken), stoppingToken);
        var connections = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(profile.Pipe, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.WaitForConnectionAsync(stoppingToken);
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                connections.RemoveAll(t => t.IsCompleted);
                connections.Add(Handle(pipe, indexer, stoppingToken));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await Task.WhenAll(connections.Append(scan));
        }
    }
    private async Task Handle(NamedPipeServerStream pipe, Indexer indexer, CancellationToken token)
    {
        await using var owned = pipe;
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var line = await reader.ReadLineAsync(token) ?? throw new IOException("空请求。");
            if (line.Length > 1024 * 1024)
            {
                throw new InvalidDataException("请求过大。");
            }
            var request = JsonSerializer.Deserialize<RpcRequest>(line) ?? throw new IOException("请求格式无效。");
            var operation = Task.Run(() => Dispatch(request, indexer, linked.Token), linked.Token);
            var disconnected = pipe.ReadAsync(new byte[1], linked.Token).AsTask();
            if (await Task.WhenAny(operation, disconnected) == disconnected)
            {
                linked.Cancel();
                try
                {
                    await operation;
                }
                catch (OperationCanceledException)
                {
                }
                return;
            }
            var payload = await operation;
            await writer.WriteLineAsync(JsonSerializer.Serialize(new RpcResponse(true, payload)).AsMemory(), token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(new RpcResponse(false, "", ex.Message)).AsMemory(), token);
            }
            catch (IOException)
            {
            }
        }
        finally
        {
            linked.Cancel();
        }
    }
    private async Task<string> Dispatch(RpcRequest request, Indexer indexer, CancellationToken token)
    {
        if (request.Method is "retryAllIssues" or "retryMatchingIssues")
        {
            var filter = JsonSerializer.Deserialize<RetryAllIssuesRequest>(request.Payload) ?? new();
            if (request.Method == "retryMatchingIssues" && string.IsNullOrWhiteSpace(filter.Keyword))
            {
                throw new ArgumentException("重试匹配记录需要搜索关键词。");
            }
            return JsonSerializer.Serialize(await indexer.RetryAllIssues(filter, token));
        }
        object result = request.Method switch
        {
            "status" => indexer.Status() with { Host = HostIdentity },
            "history" => indexer.History(JsonSerializer.Deserialize<IndexPageRequest>(request.Payload) ?? new()),
            "issues" or "matchingIssues" => indexer.Issues(JsonSerializer.Deserialize<IndexPageRequest>(request.Payload) ?? new()),
            "clearHistory" => await indexer.ClearHistory(token),
            "clearIssues" => await indexer.ClearIssues(token),
            "repairFailedText" => await indexer.RepairFailedText(JsonSerializer.Deserialize<TextRepairRequest>(request.Payload) ?? throw new ArgumentException("缺少目标文档。"), token),
            "retryIssues" => await indexer.RetryIssues(JsonSerializer.Deserialize<List<IssueKey>>(request.Payload) ?? [], token),
            "settings" => profile.Load(),
            "save" => Save(JsonSerializer.Deserialize<Settings>(request.Payload) ?? new(), indexer),
            "password" => await SavePassword(JsonSerializer.Deserialize<ArchivePassword>(request.Payload) ?? throw new ArgumentException("密码输入无效。"), indexer, token),
            "scan" => Wake(indexer),
            "pause" => Pause(indexer, JsonSerializer.Deserialize<bool>(request.Payload)),
            "stop" => Stop(),
            "search" => indexer.Search(JsonSerializer.Deserialize<SearchRequest>(request.Payload) ?? throw new ArgumentException("查询不能为空。"), token),
            "preview" => indexer.GetPreview(JsonSerializer.Deserialize<long>(request.Payload)) ?? throw new IOException("该文档索引已变化，请重新搜索。"),
            _ => throw new ArgumentException("未知命令。")
        };
        return JsonSerializer.Serialize(result);
    }
    private bool Save(Settings settings, Indexer indexer)
    {
        foreach (var source in settings.Sources)
        {
            if (!Path.IsPathFullyQualified(source.Path) || string.IsNullOrWhiteSpace(source.Id))
            {
                throw new ArgumentException("索引源需要绝对目录与唯一标识。");
            }
        }
        if (settings.Sources.Select(s => s.Id).Distinct().Count() != settings.Sources.Count)
        {
            throw new ArgumentException("索引源标识重复。");
        }
        var old = profile.Load();
        profile.Save(settings);
        var invalidate = old.Ocr != settings.Ocr || old.OcrLanguages != settings.OcrLanguages || old.MaxFileBytes != settings.MaxFileBytes || old.MaxTextChars > settings.MaxTextChars || old.MaxExpandedBytes != settings.MaxExpandedBytes || old.MaxArchiveDepth != settings.MaxArchiveDepth;
        if (invalidate)
        {
            indexer.Invalidate();
        }
        indexer.ApplySettings(settings, !invalidate && old.MaxTextChars < settings.MaxTextChars);
        indexer.Wake();
        return true;
    }
    private Task<bool> SavePassword(ArchivePassword item, Indexer indexer, CancellationToken token) => indexer.SavePassword(item, token);
    private bool Stop()
    {
        _ = Task.Run(async () => { await Task.Delay(300); lifetime.StopApplication(); });
        return true;
    }
    private static bool Wake(Indexer indexer)
    {
        indexer.RequestScan();
        return true;
    }
    private static bool Pause(Indexer indexer, bool paused)
    {
        indexer.Pause(paused);
        return true;
    }
}
