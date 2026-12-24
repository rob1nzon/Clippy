using Clippy.Agents;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

internal static class AgentChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        var bash = "Bash\r\n" + """{"description":"Собрать проект","command":"dotnet build","extra":1}""";
        check(AgentPreview.Parse(bash) == new AgentPreview("Собрать проект", "Bash\ndotnet build", bash),
            "tool description keeps command visible and preserves original details");
        var open = AgentPreview.Parse("""{"permission":"bash","metadata":{"description":"Проверить","command":"git status"}}""");
        check(open.Description == "Проверить" && open.Action == "bash\ngit status", "OpenCode metadata preview");
        check(AgentPreview.Parse("""{"tool_input":{"description":"Открыть","file_path":"README.md"}}""").Action == "README.md",
            "nested tool input shows target file");
        check(AgentPreview.Parse("""{"permission":"read","patterns":["a","b"]}""").Action == "read\na\nb",
            "permission patterns remain visible without a description");
        foreach (var sample in new[] { "Вопрос", "Bash\n{bad", """{"description":null,"other":2}""" })
            check(AgentPreview.Parse(sample) == new AgentPreview(sample, "", ""), "unknown or malformed input stays readable");
        var queue = new AgentQueue();
        var a = new AgentItem("Codex", new("A", "approval", "first"), DateTime.Now, new());
        var b = new AgentItem("API", new("B", "question", "second"), DateTime.Now, new());
        check(queue.Update([a], false, "") && queue.Current == a, "first request opens inline");
        queue.Minimized = true;
        check(!queue.Update([b,a], false, "draft") && queue.Minimized && queue.Count == 2,
            "incoming requests do not steal the active draft or expand a minimized bubble");
        check(queue.Update([b,a], true, "draft") && queue.Current == b && queue.Draft == "",
            "next request gets a separate draft");
        check(queue.Update([b,a], true, "ответ") && queue.Current == a && queue.Draft == "draft",
            "returning to a request restores its draft");
        a.Pending!.SetResult(new("deny"));
        check(queue.Update([b,a], false, "") && queue.Current == b && queue.Draft == "ответ" && !queue.Minimized,
            "closed request advances to next bubble");
        check(queue.Update([], false, "") && queue.Current == null && queue.Draft == "",
            "expired requests clear bubble and draft");

        var key = new string('a',64);
        var secret = new string('b',64);
        await using var hub = new AgentHub(new() { [key + secret] = "Codex", [secret] = "API" }, 0);
        using var client = new HttpClient { BaseAddress = new Uri(await hub.StartAsync()), Timeout = TimeSpan.FromSeconds(6) };
        check((await client.GetAsync("/v1/health")).StatusCode == HttpStatusCode.Unauthorized, "agents require authorization");
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        client.DefaultRequestHeaders.Add("X-Clippy-Nonce", "test");
        client.DefaultRequestHeaders.Add("Origin","https://example.com");
        check((await client.GetAsync("/v1/health")).StatusCode == HttpStatusCode.Forbidden, "agent API rejects browser origins");
        client.DefaultRequestHeaders.Remove("Origin");
        Task<HttpResponseMessage> Post(string state, string session = "one") =>
            client.PostAsJsonAsync("/v1/events", new AgentEvent(session, state, "тест"));
        check((await Post("allow")).StatusCode == HttpStatusCode.BadRequest, "agents cannot grant approvals via API");
        await Post("running");
        await Post("done");
        check(hub.Snapshot() is [{ Data.State: "done" }], "agent status coalesces per session");
        var first = Post("approval");
        client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        var second = Post("question");
        async Task WaitFor(int count)
        {
            for (int i = 0; i < 200 && hub.Snapshot().Count(x => x.Pending != null) != count; i++) await Task.Delay(10);
        }
        await WaitFor(2);
        var pending = hub.Snapshot().Where(x => x.Pending != null).ToDictionary(x => x.Source);
        pending["API"].Pending!.SetResult(new("answer","ответ"));
        pending["Codex"].Pending!.SetResult(new("deny","причина"));
        var response = await first;
        var raw = await response.Content.ReadAsStringAsync();
        var mac = HMACSHA256.HashData(Encoding.ASCII.GetBytes(secret), Encoding.UTF8.GetBytes("test" + raw));
        check(response.Headers.GetValues("X-Clippy-Signature").Single() == Convert.ToHexStringLower(mac), "signed hook response");
        check((await response.Content.ReadFromJsonAsync<AgentReply>()) == new AgentReply("deny","причина") &&
            (await (await second).Content.ReadFromJsonAsync<AgentReply>()) == new AgentReply("answer","ответ"),
            "simultaneous replies stay isolated by source");
        using var cancel = new CancellationTokenSource();
        var abandoned = client.PostAsJsonAsync("/v1/events", new AgentEvent("two","approval","test"),cancel.Token);
        await WaitFor(1);
        cancel.Cancel();
        try { await abandoned; } catch (OperationCanceledException) { }
        await WaitFor(0);
        check(hub.Snapshot().All(x => x.Pending == null), "disconnected prompts removed");
        try { new AgentConfig(false,false,false,false,"-oProxyCommand=foo").Profiles(); throw new Exception(); }
        catch (ArgumentException) { check(true,"SSH profiles reject option injection"); }
    }
}
