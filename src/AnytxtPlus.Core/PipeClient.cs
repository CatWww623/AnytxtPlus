using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AnytxtPlus.Core;

public sealed class PipeClient(Profile profile)
{
    public async Task<T> Call<T>(string method, object? payload = null, CancellationToken token = default)
    {
        using var pipe = new NamedPipeClientStream(".", profile.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3000, token);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new RpcRequest(method, payload == null ? "" : JsonSerializer.Serialize(payload))).AsMemory(), token);
        var line = await reader.ReadLineAsync(token) ?? throw new IOException("后台主机已断开。");
        var response = JsonSerializer.Deserialize<RpcResponse>(line) ?? throw new IOException("后台主机响应无效。");
        if (!response.Ok)
        {
            throw new InvalidOperationException(response.Error);
        }
        return JsonSerializer.Deserialize<T>(response.Payload) ?? throw new IOException("后台主机没有返回数据。");
    }
}
