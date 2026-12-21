#nullable enable
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Clippy.Agents;

internal record AgentEvent(string Session, string State, string Text, string? Directory = null);
internal record AgentReply(string Decision, string Comment = "");
internal record AgentItem(string Source, AgentEvent Data, DateTime Time,
    TaskCompletionSource<AgentReply>? Pending = null);

internal sealed class AgentHub : IAsyncDisposable
{
    internal const int Port = 19876;
    private readonly object gate = new();
    private readonly List<AgentItem> items = new();
    private readonly CancellationTokenSource stop = new();
    private readonly WebApplication app;
    private readonly Dictionary<string,(string Name, string Secret)> sources;
    internal event Action? Changed;
    internal AgentItem[] Snapshot() { lock (gate) return items.ToArray(); }

    internal AgentHub(Dictionary<string,string> sources, int port = Port)
    {
        this.sources = sources.ToDictionary(x => x.Key[..64], x => (x.Value, x.Key[64..]));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(), ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, port);
            k.Limits.MaxRequestBodySize = 65536;
            k.Limits.MaxConcurrentConnections = 64;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        });
        app = builder.Build();
        app.Run(Handle);
    }

    internal async Task<string> StartAsync()
    {
        await app.StartAsync();
        return app.Urls.Single();
    }

    private async Task Handle(HttpContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        if (req.Headers.ContainsKey("Origin") || req.Host.Host != "127.0.0.1")
        { res.StatusCode = 403; return; }
        var auth = req.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) ||
            !sources.TryGetValue(auth[7..], out var identity))
        { res.StatusCode = 401; return; }
        var source = identity.Name;
        if (req.Method == "GET" && req.Path == "/v1/health")
        { await res.WriteAsJsonAsync(new { ok = true }); return; }
        if (req.Method != "POST" || req.Path != "/v1/events")
        { res.StatusCode = 404; return; }
        if (!req.HasJsonContentType()) { res.StatusCode = 415; return; }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, ctx.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        AgentEvent? data;
        try { data = await req.ReadFromJsonAsync<AgentEvent>(timeout.Token); }
        catch (JsonException) { res.StatusCode = 400; return; }
        catch (OperationCanceledException) { res.StatusCode = 408; return; }
        if (data == null || string.IsNullOrWhiteSpace(data.Session) || data.Session.Length > 256 ||
            data.Directory?.Length > 2048 || data.Text == null ||
            data.State is not ("running" or "idle" or "done" or "error" or "approval" or "question") ||
            (data.State is "approval" or "question" && string.IsNullOrWhiteSpace(data.Text)))
        { res.StatusCode = 400; return; }

        var pending = data.State is "approval" or "question"
            ? new TaskCompletionSource<AgentReply>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var item = new AgentItem(source, data, DateTime.Now, pending);
        lock (gate)
        {
            if (pending != null && items.Count(x => x.Pending != null) >= 16)
            { res.StatusCode = 429; return; }
            if (pending == null)
                items.RemoveAll(x => x.Source == source && x.Data.Session == data.Session && x.Pending == null);
            items.Insert(0, item);
            if (items.Count > 64) items.RemoveAt(items.FindLastIndex(x => x.Pending == null));
        }
        Changed?.Invoke();
        if (pending == null) { res.StatusCode = 202; return; }

        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            using var registration = timeout.Token.Register(() => pending.TrySetResult(new("defer")));
            var reply = await pending.Task;
            var body = JsonSerializer.SerializeToUtf8Bytes(reply, JsonSerializerOptions.Web);
            if (identity.Secret.Length > 0)
            {
                // A different local process could bind the port while Clippy is off.
                var nonce = req.Headers["X-Clippy-Nonce"].ToString();
                using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(identity.Secret));
                mac.AppendData(Encoding.UTF8.GetBytes(nonce));
                mac.AppendData(body);
                res.Headers["X-Clippy-Signature"] = Convert.ToHexStringLower(mac.GetHashAndReset());
            }
            res.ContentType = "application/json";
            await res.Body.WriteAsync(body, ctx.RequestAborted);
        }
        finally
        {
            lock (gate) items.Remove(item);
            Changed?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await app.DisposeAsync();
        stop.Dispose();
    }
}
