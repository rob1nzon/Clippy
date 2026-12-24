#nullable enable
using System;
using System.Linq;
using System.Text.Json;

namespace Clippy.Agents;

internal sealed record AgentPreview(string Description, string Action, string Details)
{
    internal static AgentPreview Parse(string text)
    {
        var fallback = new AgentPreview(text, "", "");
        var json = text.TrimStart();
        var tool = "";
        // Codex and JCode prefix the argument object with the tool name.
        if (!json.StartsWith('{'))
        {
            var newline = json.IndexOf('\n');
            if (newline < 1) return fallback;
            tool = json[..newline].Trim();
            json = json[(newline + 1)..].TrimStart();
            if (!json.StartsWith('{')) return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var input = Child(root, "tool_input");
            var metadata = Child(root, "metadata");
            var fields = new[] { root, input, metadata, Child(metadata, "input"), Child(root, "input") };
            string Read(string name) => fields.Select(x => Child(x, name))
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";

            var description = Read("description");
            if (tool.Length == 0) tool = Read("tool_name");
            if (tool.Length == 0) tool = Read("permission");
            var command = Read("command");
            var patterns = Child(root, "patterns");
            if (command.Length == 0 && patterns.ValueKind == JsonValueKind.Array)
                command = string.Join("\n", patterns.EnumerateArray().Select(x => x.ToString()));
            if (command.Length == 0) command = Read("file_path");
            if (command.Length == 0) command = Read("path");
            if (description.Length == 0 && command.Length == 0) return fallback;

            var action = string.Join("\n", new[] { tool, command }.Where(x => x.Length > 0));
            return new(description, action, text);
        }
        catch (JsonException) { return fallback; }
    }

    private static JsonElement Child(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
}
