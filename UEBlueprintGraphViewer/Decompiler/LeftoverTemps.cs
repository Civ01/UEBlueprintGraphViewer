using System.Collections.Generic;
using System.Linq;
using UEBlueprintGraphViewer.Nodes;

namespace UEBlueprintGraphViewer.Decompiler;

/// <summary>
/// Describes local variables that weren't folded back into a macro or special node: placed in the graph, the content of a
/// macro of the game, or an unknown node's. Their names, the nodes using them and the event they belong to help to tell.
/// </summary>
internal static class LeftoverTemps
{
    private const int MaxUsers = 6;

    /// <summary>The nodes that are no use as they are: variables nothing uses, and assignments to nothing.</summary>
    public static List<BPNode> Loose(IEnumerable<BPNode> nodes) => nodes.Where(n =>
        n is K2Node_TemporaryVariable { VarPin.LinkedTo.Count: 0 } or K2Node_AssignmentStatement { VariablePin.LinkedTo.Count: 0 }).ToList();

    /// <summary>One line per variable: <c>Temp_bool_IsClosed_Variable (Bool) in ReceiveBeginPlay: set by Assign @120 (= true); read by Branch @95</c>.</summary>
    public static IEnumerable<string> Describe(IReadOnlyList<BPNode> tempNodes)
    {
        var described = new HashSet<BPNode>();
        var unused = new List<string>();
        foreach (var temp in tempNodes.OfType<K2Node_TemporaryVariable>())
        {
            var users = temp.VarPin.LinkedTo.Select(p => p.ParentNode).Where(n => n != null).Distinct().ToList();
            if (users.Count == 0)
            {
                unused.Add(temp.VarName);
                continue;
            }
            var writers = users.Where(n => n is K2Node_AssignmentStatement a && a.VariablePin.LinkedTo.Contains(temp.VarPin)).ToList();
            var readers = users.Except(writers).ToList();
            described.UnionWith(writers);

            var entries = users.Select(EntryName).Where(n => n != null).Distinct().ToList();
            yield return $"{temp.VarName} ({temp.VarPin.PinType.PinCategory})" +
                         (entries.Count > 0 ? $" in {List(entries)}" : "") +
                         $": set by {(writers.Count > 0 ? List(writers.Select(w => $"{Name(w)} (= {Value(((K2Node_AssignmentStatement) w).ValuePin)})")) : "nothing")}" +
                         $"; read by {(readers.Count > 0 ? List(readers.Select(Name)) : "nothing")}";
        }

        if (unused.Count > 0)
            yield return $"Not connected to anything, usually because decompiling stopped early at another problem: {string.Join(", ", unused)}";

        // Assignments to something other than a leftover temporary (e.g. a variable set through a reference).
        foreach (var assign in tempNodes.OfType<K2Node_AssignmentStatement>().Where(a => !described.Contains(a)))
        {
            var target = assign.VariablePin.LinkedTo.FirstOrDefault()?.ParentNode;
            var entry = EntryName(assign);
            yield return $"{Name(assign)}{(entry != null ? $" in {entry}" : "")}: target {(target != null ? Name(target) : assign.VariablePin.Value is { Length: > 0 } v ? v : "unknown")}";
        }
    }

    private static string Value(GraphPin pin) =>
        pin.LinkedTo.FirstOrDefault()?.ParentNode is { } source ? Name(source) : string.IsNullOrEmpty(pin.Value) ? "default" : pin.Value.ReplaceLineEndings(" ");

    private static string Name(BPNode node)
    {
        var name = string.IsNullOrWhiteSpace(node.Name) ? node.GetType().Name : node.Name;
        return node.StatementIndex >= 0 ? $"{name} @{node.StatementIndex}" : name;
    }

    private static string List(IEnumerable<string> items)
    {
        var all = items.ToList();
        return string.Join(", ", all.Take(MaxUsers)) + (all.Count > MaxUsers ? $" +{all.Count - MaxUsers} more" : "");
    }

    /// <summary>The event or function entry whose execution reaches this node: back along exec wires, or for a pure node via its consumers.</summary>
    private static string? EntryName(BPNode start)
    {
        var seen = new HashSet<BPNode> { start };
        var queue = new Queue<BPNode>([start]);
        while (queue.TryDequeue(out var node))
        {
            if (node is K2Node_FunctionEntry) return node.Name;
            var execInputs = node.Input.Where(p => p.PinType.PinCategory == Engine.EngineBPData.PinType.exec).ToList();
            var next = execInputs.Count > 0 ? execInputs : node.Output;
            // Other kinds of entry nodes (input events, timelines): run by nothing, but start execution.
            if (execInputs.All(p => p.LinkedTo.Count == 0) && node.Output.Any(p => p.PinType.PinCategory == Engine.EngineBPData.PinType.exec)) return Name(node);
            foreach (var linked in next.SelectMany(p => p.LinkedTo).Select(p => p.ParentNode))
                if (linked != null && seen.Add(linked)) queue.Enqueue(linked);
        }
        return null;
    }
}
