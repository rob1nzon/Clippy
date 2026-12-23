#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Clippy.Agents;

// The hub lists newest events first. Keep the current request stable as new ones arrive.
internal sealed class AgentQueue
{
    private readonly Dictionary<AgentItem, string> drafts = new();
    internal AgentItem? Current { get; private set; }
    internal int Count { get; private set; }
    internal int Position { get; private set; }
    internal bool Minimized { get; set; }
    internal string Draft => Current == null ? "" : drafts.GetValueOrDefault(Current, "");

    internal bool Update(AgentItem[] items, bool advance, string draft)
    {
        var queue = items.Reverse().Where(x => x.Pending != null && !x.Pending.Task.IsCompleted).ToArray();
        foreach (var old in drafts.Keys.Except(queue).ToArray()) drafts.Remove(old);
        Count = queue.Length;
        var index = Array.IndexOf(queue, Current);
        if (index < 0) Minimized = false;
        else if (advance)
        {
            drafts[Current!] = draft;
            index = (index + 1) % Count;
        }
        Position = Count == 0 ? 0 : Math.Max(0, index) + 1;
        var next = Count == 0 ? null : queue[Position - 1];
        if (next == Current) return false;
        Current = next;
        return true;
    }
}
