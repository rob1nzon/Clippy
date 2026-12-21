#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clippy.Agents;

internal sealed record AgentConfig(bool Codex, bool OpenCode, bool JCode, bool Api, string Hosts)
{
    internal string[] Profiles()
    {
        var hosts = Hosts.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        if (hosts.Length > 10 || hosts.Any(h => !Regex.IsMatch(h, @"^[a-zA-Z0-9_][a-zA-Z0-9_.@-]{0,126}$")))
            throw new ArgumentException("Укажите до 10 SSH-профилей или user@host, по одному на строку.");
        return hosts;
    }

    internal IEnumerable<string> Enabled()
    {
        if (Codex) yield return "Codex";
        if (OpenCode) yield return "OpenCode";
        if (JCode) yield return "JCode";
        if (Api) yield return "API";
        foreach (var host in Profiles()) yield return "SSH · " + host;
    }
}

internal sealed class AgentManager : IAsyncDisposable
{
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clippy");
    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "Agents");
    private static readonly string FileName = Path.Combine(Root, "agents.json");
    private Dictionary<string,string> keys = new();
    private AgentHub? hub;
    private CancellationTokenSource lifetime = new();
    private Task tunnels = Task.CompletedTask;
    private readonly ConcurrentDictionary<string,string> status = new();
    internal AgentConfig Config { get; private set; } = new(false,false,false,false,"");
    internal string ApiKey => Config.Api && keys.TryGetValue("API", out var key) ? key : "";
    internal string Status => string.Join("\n", status.Select(x => x.Key + " · " + x.Value));
    internal AgentItem[] Items => hub?.Snapshot() ?? [];
    internal event Action? Changed;
    private void Report(string name, string message) { status[name] = message; Changed?.Invoke(); }

    internal async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(FileName)) return;
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FileName))!;
            keys = saved.Keys;
            await ApplyAsync(saved.Config, false);
        }
        catch (Exception e) { Report("Agents", e.Message); }
    }

    private record Saved(AgentConfig Config, Dictionary<string,string> Keys);
    internal async Task ApplyAsync(AgentConfig config, bool save = true)
    {
        var enabled = config.Enabled().ToArray();
        var next = enabled.ToDictionary(name => name, name => keys.TryGetValue(name, out var key)
            ? key : Convert.ToHexString(RandomNumberGenerator.GetBytes(name == "API" ? 32 : 64)));
        if (save)
        {
            Directory.CreateDirectory(Root);
            await File.WriteAllTextAsync(FileName + ".tmp", JsonSerializer.Serialize(new Saved(config,next)));
            File.Move(FileName + ".tmp", FileName, true);
        }
        await StopAsync();
        lifetime.Dispose();
        lifetime = new();
        Config = config;
        keys = next;
        status.Clear();
        if (enabled.Length == 0) { Report("Agents","Выключено"); return; }
        hub = new AgentHub(keys.ToDictionary(x => x.Value, x => x.Key));
        hub.Changed += Notify;
        try { Report("Agents", await hub.StartAsync()); }
        catch (Exception e) { Report("Agents", e.Message); await StopAsync(); return; }
        tunnels = Task.WhenAll(config.Profiles().Select(host => TunnelAsync(host, lifetime.Token)));
    }

    private void Notify() => Changed?.Invoke();
    private static Process Start(string program, params string[] args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false) };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException(program);
    }

    private static string Ssh => Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh.exe");
    private static readonly string[] Options = ["-oBatchMode=yes","-oStrictHostKeyChecking=yes","-oConnectTimeout=10",
        "-oServerAliveInterval=15","-oServerAliveCountMax=2","-oControlMaster=no","-oControlPath=none","-oForwardAgent=no"];

    private async Task TunnelAsync(string host, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var process = Start(Ssh, [.. Options, "-T", "-oExitOnForwardFailure=yes",
                    "-R", $"127.0.0.1:{AgentHub.Port}:127.0.0.1:{AgentHub.Port}", host, "cat >/dev/null"]);
                using var registration = token.Register(() => { try { process.Kill(true); } catch { } });
                var error = process.StandardError.ReadToEndAsync();
                Report(host, "ssh запущен");
                await process.WaitForExitAsync();
                Report(host, (await error).Trim() + " · повтор через 10 с");
            }
            catch (Exception e) { Report(host, e.Message); }
            try { await Task.Delay(10000, token); } catch (OperationCanceledException) { return; }
        }
    }

    internal async Task InstallAsync(string name)
    {
        if (hub == null) throw new InvalidOperationException("Сначала запустите сервер Agents.");
        var key = keys[name];
        if (name == "OpenCode")
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config","opencode","plugins");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder,"clippy-agents.js");
            var plugin = await File.ReadAllTextAsync(Path.Combine(Assets,"opencode.mjs"));
            if (File.Exists(file) && !(await File.ReadAllTextAsync(file)).StartsWith("// Clippy Agents"))
                throw new IOException("Файл плагина уже существует.");
            await File.WriteAllTextAsync(file, "// Clippy Agents\n" + plugin.Replace("__CLIPPY_KEY__",key));
            return;
        }
        var path = Path.Combine(Assets,"bridge.py");
        var remote = name.StartsWith("SSH · ",StringComparison.Ordinal);
        // Keep credentials out of argv and SSH logs.
        var script = remote ? Convert.ToBase64String(await File.ReadAllBytesAsync(path)) : "";
        using var process = remote
            ? Start(Ssh, [.. Options, "-T", name[6..],
                "python3 -I -c 'import base64; s=base64.b64decode(input()).decode(); exec(compile(s,\"bridge\",\"exec\"),d:={\"__name__\":\"installer\"}); d[\"install\"](\"codex\",input().strip(),s)'"])
            : Start("python.exe","-I",path,"install",name.ToLowerInvariant());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var registration = timeout.Token.Register(() => { try { process.Kill(true); } catch { } });
        var errors = process.StandardError.ReadToEndAsync();
        if (remote) await process.StandardInput.WriteLineAsync(script);
        await process.StandardInput.WriteLineAsync(key);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Установка не удалась. " + (await errors).Trim());
    }

    private async Task StopAsync()
    {
        lifetime.Cancel();
        await tunnels;
        if (hub != null) { hub.Changed -= Notify; await hub.DisposeAsync(); hub = null; }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
