using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace PcRemote.Unlock;

/// <summary>The PC Remote app's side of the unlock service's app pipe. Every call opens a short connection.</summary>
public static class UnlockClient
{
    /// <summary>Sends one request; returns the reply, or null if the service isn't running.</summary>
    public static async Task<JsonObject?> CallAsync(JsonObject request, int timeoutMs = 3000)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var reply = await TryCallAsync(request, timeoutMs);
            if (reply != null) return reply;
            await Task.Delay(150);
        }
        return null;
    }

    private static async Task<JsonObject?> TryCallAsync(JsonObject request, int timeoutMs)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", UnlockServiceCore.AppPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var cts = new CancellationTokenSource(timeoutMs);
            await pipe.ConnectAsync(cts.Token);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
            await writer.WriteLineAsync(request.ToJsonString());
            var line = await reader.ReadLineAsync(cts.Token);
            return line == null ? null : JsonNode.Parse(line)?.AsObject();
        }
        catch
        {
            return null;
        }
    }

    public static Task<JsonObject?> Command(string cmd, params (string Key, object? Value)[] args) => CallAsync(Build(cmd, args));

    /// <summary>One attempt only, with a longer wait: for requests that must not be repeated (e.g. "approve",
    /// which uses up its challenge and may wait a few seconds for the lock screen to wake).</summary>
    public static Task<JsonObject?> CommandOnce(string cmd, int timeoutMs, params (string Key, object? Value)[] args) =>
        TryCallAsync(Build(cmd, args), timeoutMs);

    private static JsonObject Build(string cmd, (string Key, object? Value)[] args)
    {
        var o = new JsonObject { ["cmd"] = cmd };
        foreach (var (k, v) in args) o[k] = v == null ? null : JsonValue.Create(v);
        return o;
    }

    public static string Reason(JsonObject? reply) =>
        reply == null ? "The unlock service isn't running. Click Set up again." : (string?)reply["reason"] ?? "Something went wrong.";
}
