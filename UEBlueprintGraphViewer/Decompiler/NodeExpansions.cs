using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UEBlueprintGraphViewer.Nodes;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.Decompiler;

/// <summary>
/// Puts back editor nodes that the Blueprint compiler replaces with several others (UK2Node::ExpandNode) or whose macro
/// contains the user's own variable, so a fixed macro pattern can't match them. Runs after the macro patterns and before
/// single-use temporaries are cleared. Each step only acts on the complete shape the compiler makes; anything else stays.
/// </summary>
internal sealed partial class NodeExpansions
{
    private readonly BPGraph _graph;
    private readonly HashSet<BPNode> _removed = [];

    private NodeExpansions(BPGraph graph) => _graph = graph;

    public static void Collapse(BPGraph graph, Action<string> onError)
    {
        var pass = new NodeExpansions(graph);
        pass.Run(onError, pass.ReplicatedSets, pass.EnumLoops, pass.AsyncTasks, pass.LoadAssets, pass.SharedSelects, pass.IncrementInts, pass.CompareInts, pass.DoOnceResets, pass.DoNs, pass.FormatTexts, pass.DataTableRows, pass.Messages, pass.ConvertAssets);
        graph.Nodes.RemoveAll(pass._removed.Contains);
    }

    private void Run(Action<string> onError, params Action[] steps)
    {
        foreach (var step in steps)
        {
            try
            {
                step();
            }
            catch (Exception e)
            {
                onError($"Restoring editor nodes ({step.Method.Name}) failed: {e.Message}\n{e.StackTrace}");
            }
        }
    }

    /// <summary>
    /// Removes the compiler's temporaries that carry one value to one place: set at most once and read once. Repeats, because
    /// a value can pass through several of them, and joins the execution around the removed assignments.
    /// Local variable and Assign nodes placed in the graph (they can be pasted there from a macro) stay.
    /// </summary>
    public static void ClearSingleUseTemps(BPGraph graph, Action<string> onError)
    {
        var pass = new NodeExpansions(graph);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var temp in pass.All<K2Node_TemporaryVariable>())
            {
                var writers = temp.VarPin.LinkedTo.Where(IsWrite).ToList();
                var readers = temp.VarPin.LinkedTo.Where(p => !IsWrite(p)).ToList();
                if (writers.Count > 1 || readers.Count != 1 || !IsCompilers(readers[0], writers)) continue;
                pass.Remove(temp);
                if (writers.Count == 1)
                {
                    var assign = (K2Node_AssignmentStatement) writers[0].ParentNode;
                    CopyValue(assign.ValuePin, readers[0]);
                    pass.RemoveFromExec(assign);
                }
                changed = true;
            }
        }
        // Now, as a Select's temporaries can be in the loop, and what's left of them says which values belong to an added component.
        pass.Run(onError, pass.ArrayTargets, pass.AddComponents);
        graph.Nodes.RemoveAll(pass._removed.Contains);
    }

    /// <summary>
    /// A pure node is evaluated again for every node that uses it, each time into the same variable. Variables are named once per pin of a placed
    /// node (FNetNameMapping::MakeValidName), so copies with the same one were one node. Getters have no variable: whether they were one isn't known.
    /// </summary>
    public static void MergeCopies(BPGraph graph, Action<string> onError)
    {
        var pass = new NodeExpansions(graph);
        pass.Run(onError, pass.Copies);
        graph.Nodes.RemoveAll(pass._removed.Contains);
    }

    private void Copies()
    {
        foreach (var copies in All<BPNode>().Where(IsPure).Select(n => (Node: n, n.Output.Find(p => p.Variable != null)?.Variable)).Where(n => n.Variable != null).GroupBy(n => n.Variable, n => n.Node))
        {
            var kept = new List<BPNode>();
            foreach (var copy in copies)
            {
                if (_removed.Contains(copy)) continue;
                if (kept.Find(n => IsCopy(copy, n)) is not { } first)
                {
                    kept.Add(copy);
                    continue;
                }
                foreach (var (from, to) in copy.Output.Zip(first.Output)) MoveLinks(from, to);
                Prune(copy);
            }
        }

        static bool IsCopy(BPNode a, BPNode b) => a.NodeType == b.NodeType && a.Name == b.Name && a.Input.Count == b.Input.Count && a.Output.Count == b.Output.Count &&
                                                  a.Output.Zip(b.Output).All(p => p.First.PinName == p.Second.PinName && p.First.Variable == p.Second.Variable) &&
                                                  a.Input.Zip(b.Input).All(p => SameValue(p.First, p.Second));
    }

    /// <summary>
    /// The compiler makes such temporaries for a Select's inputs and for values passed by reference (set right before the
    /// call, or not at all for an empty default). In The Isle's 304 there is no other kind.
    /// </summary>
    private static bool IsCompilers(GraphPin reader, List<GraphPin> writers)
    {
        if (reader.ParentNode is K2Node_Select) return true;
        // An empty struct given to a variable of the new object.
        if (writers.Count == 0 && reader.ParentNode is (K2Node_SpawnActorFromClass or K2Node_GenericCreateObject or K2Node_CreateWidget or K2Node_CreateDragDropOperation)) return true;
        // A call without flags is one whose function isn't known, so neither is what it takes by reference.
        if (!reader.PinType.IsReference && reader.ParentNode is not K2Node_CallFunction { FunctionFlags: null }) return false;
        if (writers.Count == 0) return true;
        var assigns = writers.Select(w => (K2Node_AssignmentStatement) w.ParentNode).ToHashSet();
        return ExecUsers(reader.ParentNode).Any(n => AssignedJustBefore(n, assigns) != null);
    }

    private static bool IsWrite(GraphPin pin) => pin.ParentNode is K2Node_AssignmentStatement assign && assign.VariablePin == pin;

    // "OnCompleted_6165AA2948D337A37ADE2FA88C479708": an event the compiler made for a node's delegate.
    [GeneratedRegex("^(.+)_([0-9A-F]{32})$")]
    private static partial Regex GeneratedEvent();

    private Dictionary<string, K2Node_Event> GeneratedEvents() => All<K2Node_Event>()
        .Where(e => GeneratedEvent().IsMatch(e.Name)).GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.First());

    /// <summary>
    /// UK2Node_BaseAsyncTask (Play Montage, …): factory call → Is Valid(proxy) → Bind Event per delegate → [Activate / ReadyForActivation] → then,
    /// and per delegate an event that copies its parameters into temporaries shared by all of them.
    /// </summary>
    private void AsyncTasks()
    {
        var events = GeneratedEvents();
        if (events.Count == 0) return;
        foreach (var factory in All<K2Node_CallFunction>())
        {
            var proxy = factory.Output.Find(p => p.PinName == "ReturnValue" && p.PinType.PinCategory == PinType.Object);
            if (proxy == null || factory.ExecPin == null || Single(factory.ExecOutPin)?.ParentNode is not K2Node_MacroInstance { Name: "Is Valid" } valid) continue;
            if (Single(valid.Input.Find(p => p.PinType.PinCategory != PinType.exec)) != proxy) continue;
            var isValid = valid.Output.Find(p => p.PinName == "Is Valid");
            var isNotValid = valid.Output.Find(p => p.PinName == "Is Not Valid");
            if (isValid == null || isNotValid == null) continue;

            var bindings = new List<(string Delegate, K2Node_Event Event)>();
            List<BPNode> nodes = [factory, valid];
            var last = isValid;
            string? id = null;
            while (Single(last)?.ParentNode is K2Node_AddDelegate add && TargetsProxy(add))
            {
                var eventName = add.Input.Find(p => p.PinName == "Event")?.Value ?? "";
                var match = GeneratedEvent().Match(eventName);
                if (!match.Success || (id ??= match.Groups[2].Value) != match.Groups[2].Value || !events.TryGetValue(eventName, out var evt)) break;
                bindings.Add((add.GetDelegateName(), evt));
                nodes.Add(add);
                last = add.ExecOutPin!;
            }
            if (bindings.Count == 0) continue;
            var activate = Single(last)?.ParentNode as K2Node_CallFunction;
            if (activate is { FunctionName: "Activate" or "ReadyForActivation" } && TargetsProxy(activate))
            {
                nodes.Add(activate);
                last = activate.ExecOutPin!;
            }
            else activate = null;

            // Each event: copies its parameters, then runs what's wired to the delegate's pin.
            var temps = new Dictionary<GraphPin, string>(); // temporary → parameter name
            var delegatePins = new List<GraphPin>();
            var complete = true;
            foreach (var (name, evt) in bindings)
            {
                var from = evt.ExecOutPin!;
                nodes.Add(evt);
                while (Single(from)?.ParentNode is K2Node_AssignmentStatement assign && Single(assign.ValuePin) is { } value && value.ParentNode == evt &&
                       Single(assign.ExecPin) == from && Single(assign.VariablePin) is { ParentNode: K2Node_TemporaryVariable } variable)
                {
                    complete &= temps.TryAdd(variable, value.PinName) || temps[variable] == value.PinName;
                    nodes.Add(assign);
                    from = assign.ExecOutPin!;
                }
                var pin = Out(name, MakePinType(PinType.exec));
                delegatePins.Add(pin);
                foreach (var next in from.LinkedTo) Connect(pin, next);
            }
            // The temporaries must be this node's alone.
            if (!complete || temps.Keys.Any(t => t.LinkedTo.Any(p => IsWrite(p) && !nodes.Contains(p.ParentNode))))
            {
                delegatePins.ForEach(Unlink);
                continue;
            }

            var parms = factory.Input.Where(p => p != factory.ExecPin).ToList();
            parms.AddRange(factory.Output.Where(p => p != factory.ExecOutPin && p != proxy));
            var proxyUsers = proxy.LinkedTo.Where(p => !nodes.Contains(p.ParentNode)).ToList();
            if (proxyUsers.Count > 0)
            {
                var exposed = Out("AsyncTaskProxy", proxy.PinType);
                proxyUsers.ForEach(p => Connect(exposed, p));
                parms.Add(exposed);
            }
            parms.AddRange(delegatePins);
            foreach (var parameter in bindings[0].Event.Output.Where(p => p.PinType.PinCategory != PinType.exec))
            {
                var pin = Out(parameter.PinName, parameter.PinType);
                foreach (var temp in temps.Where(t => t.Value == parameter.PinName).Select(t => t.Key))
                {
                    foreach (var reader in temp.LinkedTo.Where(p => !nodes.Contains(p.ParentNode))) Connect(pin, reader);
                    nodes.Add(temp.ParentNode);
                }
                parms.Add(pin);
            }

            var title = factory.FunctionName switch
            {
                "CreateProxyObjectForPlayMontage" => "Play Montage",
                "CreateMoveToProxyObject" => "AI MoveTo",
                "CreatePlayAnimationProxyObject" or "NewPlayAnimationProxyObject" => "Play Animation with Finished event",
                "CreatePlayAnimationTimeRangeProxyObject" or "NewPlayAnimationTimeRangeProxyObject" => "Play Animation Time Range with Finished event",
                var name => Title(name),
            };
            var node = new K2Node_AsyncTask(title, factory.FunctionName, factory.OuterName, parms, factory.NodeInstr)
            {
                FunctionFlags = factory.FunctionFlags,
                DeclaringClass = factory.DeclaringClass,
                ProxyClass = proxy.PinType.PinSubCategoryObject,
                ActivateFunction = activate?.FunctionName,
            };
            MoveLinks(factory.ExecPin, node.ExecPin!);
            foreach (var next in last.LinkedTo.Concat(isNotValid.LinkedTo).Distinct().ToList())
                if (!nodes.Contains(next.ParentNode)) Connect(node.ExecOutPin!, next);
            Replace(nodes, node, factory);

            bool TargetsProxy(BPNode n) => n.Input.Any(p => p.PinName == "Target" && Single(p) == proxy);
        }
    }

    /// <summary>
    /// UK2Node_LoadAsset: Sequence → LoadAsset call / then, and an event "OnLoaded_&lt;guid&gt;" that copies the object into a
    /// temporary and runs Completed. A Sequence with nothing wired to "then" is left out by the compiler.
    /// </summary>
    private void LoadAssets()
    {
        var events = GeneratedEvents();
        if (events.Count == 0) return;
        foreach (var call in All<K2Node_CallFunction>())
        {
            if (call.FunctionName is not ("LoadAsset" or "LoadAssetClass") || call.ExecPin == null || call.ExecOutPin?.LinkedTo.Count > 0) continue;
            var isClass = call.FunctionName == "LoadAssetClass";
            var asset = call.Input.Find(p => p.PinName.Equals(isClass ? "AssetClass" : "Asset", StringComparison.OrdinalIgnoreCase));
            if (asset == null || !events.TryGetValue(call.Input.Find(p => p.PinName == "OnLoaded")?.Value ?? "", out var evt)) continue;
            var loaded = evt.Output.Find(p => p.PinType.PinCategory != PinType.exec);
            if (loaded == null) continue;

            List<BPNode> nodes = [call, evt];
            var result = Out(isClass ? "Class" : "Object", loaded.PinType);
            var completed = evt.ExecOutPin!;
            if (Single(evt.ExecOutPin)?.ParentNode is K2Node_AssignmentStatement assign && Single(assign.ValuePin) == loaded &&
                Single(assign.VariablePin) is { ParentNode: K2Node_TemporaryVariable } temp &&
                temp.LinkedTo.Count(IsWrite) == 1)
            {
                foreach (var reader in temp.LinkedTo.Where(p => p != assign.VariablePin)) Connect(result, reader);
                nodes.Add(assign);
                nodes.Add(temp.ParentNode);
                completed = assign.ExecOutPin!;
            }
            foreach (var reader in loaded.LinkedTo.Where(p => !nodes.Contains(p.ParentNode))) Connect(result, reader);
            var completedPin = Out("Completed", MakePinType(PinType.exec));
            foreach (var next in completed.LinkedTo) Connect(completedPin, next);

            var node = new K2Node_LoadAsset(isClass, [completedPin, asset, result], call.NodeInstr) { FunctionFlags = call.FunctionFlags, DeclaringClass = call.DeclaringClass };
            if (Single(call.ExecPin) is { ParentNode: K2Node_ExecutionSequence { Output.Count: 2 } sequence } from && from == sequence.Output[0])
            {
                nodes.Add(sequence);
                MoveLinks(sequence.ExecPin!, node.ExecPin!);
                MoveLinks(sequence.Output[1], node.ExecOutPin!);
            }
            else MoveLinks(call.ExecPin, node.ExecPin!);
            Replace(nodes, node, call);
        }
    }

    /// <summary>
    /// A Select's index and constant options go through temporaries, set right before every node that uses the result, and
    /// the Select itself is repeated per use. A Select feeding another one goes through a chain of them. Puts the values back on the Select and merges the copies.
    /// The same happens to a constant given by reference to a pure function (the Key of a map's Find) that several nodes use.
    /// </summary>
    private void SharedSelects()
    {
        // Copies of one editor node read the same temporary through the same pin.
        var copies = All<K2Node_Select>()
            .SelectMany(s => s.Input.Select((p, i) => (Select: s, Key: Single(p) is { ParentNode: K2Node_TemporaryVariable } t ? (t, i) : default)))
            .Where(x => x.Key.t != null).GroupBy(x => x.Key, x => x.Select)
            .Select(g => g.Distinct().ToList()).Where(g => g.Count > 1).ToList();

        foreach (var temp in All<K2Node_TemporaryVariable>())
        {
            var writers = temp.VarPin.LinkedTo.Where(IsWrite).Select(p => (K2Node_AssignmentStatement) p.ParentNode).ToHashSet();
            var readers = temp.VarPin.LinkedTo.Where(p => !IsWrite(p)).ToList();
            // A lone use is handled by the general clean-up of single-use temporaries.
            if (writers.Count == 0 || readers.Count == 0 || writers.Count + readers.Count == 2 ||
                !readers.All(r => r.ParentNode is K2Node_Select or K2Node_AssignmentStatement || IsConstantByRef(r))) continue;

            var values = new Dictionary<GraphPin, GraphPin>();
            foreach (var reader in readers)
            {
                var value = ExecUsers(reader.ParentNode).Select(user => AssignedJustBefore(user, writers)).ToList();
                if (value.Count == 0 || value.Contains(null)) break;
                if (IsConstantByRef(reader) && value.Any(v => v!.ValuePin.LinkedTo.Count > 0 || v.ValuePin.Value != value[0]!.ValuePin.Value)) break;
                values[reader] = value[0]!.ValuePin;
            }
            if (values.Count != readers.Count) continue;

            foreach (var (reader, value) in values)
            {
                CopyValue(value, reader);
            }
            foreach (var writer in writers) RemoveFromExec(writer);
            Remove(temp);
        }

        foreach (var group in copies)
        {
            var alive = group.Where(s => !_removed.Contains(s)).ToList();
            if (alive.Count < 2 || alive.Any(s => s.Input.Any(p => Single(p)?.ParentNode is K2Node_TemporaryVariable))) continue;
            foreach (var copy in alive.Skip(1))
            {
                if (!copy.Input.Zip(alive[0].Input).All(p => SameValue(p.First, p.Second))) continue;
                MoveLinks(copy.GetFirstOutputParam()!, alive[0].GetFirstOutputParam()!);
                Prune(copy);
            }
        }
    }

    /// <summary>
    /// The assignment among <paramref name="writers"/> in the run of assignments directly before a node, or null. An anim
    /// graph node's inputs are evaluated together and then written one by one into data only the engine reads, so those
    /// writes are part of the run.
    /// </summary>
    private static K2Node_AssignmentStatement? AssignedJustBefore(BPNode user, HashSet<K2Node_AssignmentStatement> writers)
    {
        var node = user;
        for (var guard = 0; guard < 256; guard++)
        {
            var previous = Single(ExecInput(node))?.ParentNode;
            if (previous is K2Node_AssignmentStatement assign)
            {
                if (writers.Contains(assign)) return assign;
            }
            else if (previous == null || !WritesAnimData(previous)) return null;
            node = previous;
        }
        return null;
    }

    /// <summary>Where the execution comes in. A macro's first one, which is the one its values are read for.</summary>
    private static GraphPin? ExecInput(BPNode node) => node.ExecPin ?? node.Input.Find(p => p.PinType.PinCategory == PinType.exec);

    private static bool IsConstantByRef(GraphPin pin) => pin.PinType.IsReference && pin.ParentNode is K2Node_CallFunction { Pure: true };

    private static bool WritesAnimData(BPNode node) =>
        node.Name.StartsWith("Set members in", StringComparison.Ordinal) && node.Name.EndsWith(":AnimBlueprintGeneratedMutableData", StringComparison.Ordinal);

    /// <summary>The executed nodes that evaluate a pure node, directly or through other pure nodes; an executed node itself.</summary>
    private static List<BPNode> ExecUsers(BPNode pure)
    {
        if (ExecInput(pure) != null) return [pure];
        var users = new List<BPNode>();
        var seen = new HashSet<BPNode> { pure };
        var queue = new Queue<BPNode>([pure]);
        while (queue.TryDequeue(out var node))
            foreach (var next in node.Output.SelectMany(p => p.LinkedTo).Select(p => p.ParentNode))
            {
                if (next == null || !seen.Add(next)) continue;
                if (next.Input.Any(p => p.PinType.PinCategory == PinType.exec)) users.Add(next);
                else queue.Enqueue(next);
            }
        return users;
    }

    /// <summary>IncrementInt / DecrementInt macros: tmp = X ± 1; X = tmp; Result = tmp, with X the variable wired to Value.</summary>
    private void IncrementInts()
    {
        foreach (var assign in All<K2Node_AssignmentStatement>())
        {
            if (Single(assign.VariablePin) is not { ParentNode: K2Node_TemporaryVariable temp } variable || variable.PinType.PinCategory != PinType.Int) continue;
            if (Single(assign.ValuePin)?.ParentNode is not K2Node_PromotableOperator { FunctionName: "Add_IntInt" or "Subtract_IntInt" } op) continue;
            var (a, b) = (op.Input.Find(p => p.PinName == "A"), op.Input.Find(p => p.PinName == "B"));
            if (b == null || b.LinkedTo.Count > 0 || b.Value != "1" || Single(a) is not { ParentNode: K2Node_VariableGet get } source) continue;
            if (Single(assign.ExecOutPin)?.ParentNode is not K2Node_VariableSet set || Single(set.ExecPin) != assign.ExecOutPin || Single(set.ValuePin) != variable) continue;
            var setTarget = set.Input.Find(p => p != set.ExecPin && p != set.ValuePin);
            if (get.Property?.Name != set.Property?.Name || get.Property?.Owner != set.Property?.Owner ||
                (get.TargetPin == null) != (setTarget == null) || get.TargetPin != null && !SameValue(get.TargetPin, setTarget!)) continue;
            if (variable.LinkedTo.Count(IsWrite) != 1 ||
                assign.ValuePin.LinkedTo[0].LinkedTo.Count != 1) continue;

            var exec = MakePinType(PinType.exec);
            var node = new K2Node_MacroInstance(
                [In(" ", exec), In("Value", variable.PinType)],
                [Out("  ", exec), Out("Result", variable.PinType)], op.FunctionName == "Add_IntInt" ? "++" : "--", assign.NodeInstr);
            foreach (var pin in new[] { node.Input[0], node.Output[0] }) pin.IsNameHidden = true;
            MoveLinks(assign.ExecPin!, node.Input[0]);
            MoveLinks(set.ExecOutPin!, node.Output[0]);
            Connect(source, node.Input[1]);
            foreach (var reader in variable.LinkedTo.Where(p => p != set.ValuePin && p != assign.VariablePin).ToList()) Connect(node.Output[1], reader);
            Replace([assign, set, op, temp], node, assign);
        }
    }

    /// <summary>CompareInt macro: Branch(Input &lt; CompareWith), else Branch(Input &gt; CompareWith).</summary>
    private void CompareInts()
    {
        foreach (var less in All<K2Node_IfThenElse>())
        {
            if (_removed.Contains(less) || Compare(less, "Less_IntInt") is not { } lessOp) continue;
            var elsePin = less.Output.Find(p => p.PinName == "else");
            if (Single(elsePin)?.ParentNode is not K2Node_IfThenElse greater || Single(greater.ExecPin) != elsePin || Compare(greater, "Greater_IntInt") is not { } greaterOp) continue;
            var (a, b) = (lessOp.Input.Find(p => p.PinName == "A"), lessOp.Input.Find(p => p.PinName == "B"));
            var (a2, b2) = (greaterOp.Input.Find(p => p.PinName == "A"), greaterOp.Input.Find(p => p.PinName == "B"));
            if (a == null || b == null || a2 == null || b2 == null || !SameValue(a, a2) || !SameValue(b, b2)) continue;

            var exec = MakePinType(PinType.exec);
            var node = new K2Node_MacroInstance(
                [In("Exec", exec), In("Input", a.PinType), In("CompareWith", b.PinType)],
                [Out(">", exec), Out("==", exec), Out("<", exec)], "Compare Int", less.NodeInstr);
            MoveLinks(less.ExecPin!, node.Input[0]);
            MoveValue(a, node.Input[1]);
            MoveValue(b, node.Input[2]);
            MoveLinks(greater.Output.Find(p => p.PinName == "then")!, node.Output[0]);
            MoveLinks(greater.Output.Find(p => p.PinName == "else")!, node.Output[1]);
            MoveLinks(less.Output.Find(p => p.PinName == "then")!, node.Output[2]);
            Remove(greater);
            Prune(greaterOp);
            Replace([less, lessOp], node, less);
        }

        static K2Node_PromotableOperator? Compare(K2Node_IfThenElse branch, string function) =>
            Single(branch.Input.Find(p => p.PinName == "Condition")) is { ParentNode: K2Node_PromotableOperator op, LinkedTo.Count: 1 } && op.FunctionName == function ? op : null;
    }

    /// <summary>A Do Once with only Reset wired: its two flags are set and nothing reads them.</summary>
    private void DoOnceResets()
    {
        foreach (var closed in All<K2Node_AssignmentStatement>())
        {
            if (!Sets(closed, "Temp_bool_IsClosed_Variable", "false") || closed.ExecPin!.LinkedTo.Count == 0) continue;
            if (Single(closed.ExecOutPin)?.ParentNode is not K2Node_AssignmentStatement init || !Sets(init, "Temp_bool_Has_Been_Initd_Variable", "true")) continue;
            if (Single(init.ExecPin) != closed.ExecOutPin || init.ExecOutPin!.LinkedTo.Count > 0) continue;

            var exec = MakePinType(PinType.exec);
            var startClosed = In("Start Closed", MakePinType(PinType.Bool));
            startClosed.Value = "false";
            var node = new K2Node_MacroInstance([In("execute", exec), In("Reset", exec), startClosed], [Out("Completed", exec)], "Do Once", closed.NodeInstr);
            MoveLinks(closed.ExecPin, node.Input[1]);
            Replace([closed, init, closed.VariablePin.LinkedTo[0].ParentNode, init.VariablePin.LinkedTo[0].ParentNode], node, closed);
        }

        static bool Sets(K2Node_AssignmentStatement assign, string variable, string value) =>
            assign.ValuePin.LinkedTo.Count == 0 && assign.ValuePin.Value.Equals(value, StringComparison.OrdinalIgnoreCase) &&
            Single(assign.VariablePin) is { ParentNode: K2Node_TemporaryVariable temp, LinkedTo.Count: 1 } && temp.VarName.StartsWith(variable, StringComparison.Ordinal);
    }

    /// <summary>
    /// Do N macro: Sequence → Do Once → Counter = 0 / Branch(Counter &lt; N) → Counter = Counter + 1 → Exit. The macro pattern for the Do Once in it, which
    /// differs by engine version, was already found.
    /// </summary>
    private void DoNs()
    {
        foreach (var sequence in All<K2Node_ExecutionSequence>())
        {
            if (sequence.Output.Count != 2 || Single(sequence.Output[0]) is not { ParentNode: K2Node_MacroInstance { Name: "Do Once" } once } first || Single(first) != sequence.Output[0]) continue;
            if (once.Input.Any(p => p != first && (p.LinkedTo.Count > 0 || p.PinName == "Start Closed" && p.Value != "false"))) continue;
            if (Single(once.Output[0])?.ParentNode is not K2Node_AssignmentStatement { ValuePin: { LinkedTo.Count: 0, Value: "0" } } reset || reset.ExecOutPin!.LinkedTo.Count > 0) continue;
            if (Single(reset.VariablePin) is not { ParentNode: K2Node_TemporaryVariable } counter) continue;
            if (Single(sequence.Output[1])?.ParentNode is not K2Node_IfThenElse branch || Single(branch.ExecPin) != sequence.Output[1] ||
                Condition(branch, "Less_IntInt", counter) is not { } less || branch.Output.Find(p => p.PinName == "else")!.LinkedTo.Count > 0) continue;
            if (Single(branch.Output.Find(p => p.PinName == "then"))?.ParentNode is not K2Node_AssignmentStatement next || Step(next, counter) is not { } add) continue;
            if (counter.LinkedTo.Count(IsWrite) != 2) continue;

            var exec = MakePinType(PinType.exec);
            var node = new K2Node_MacroInstance([In("Enter", exec), In("N", counter.PinType), In("Reset", exec)], [Out("Exit", exec), Out("Counter", counter.PinType)], "Do N", sequence.NodeInstr);
            Unlink(once.Output[0]);
            MoveLinks(sequence.ExecPin!, node.Input[0]);
            MoveValue(less.Input.Find(p => p.PinName == "B")!, node.Input[1]);
            MoveLinks(reset.ExecPin!, node.Input[2]);
            MoveLinks(next.ExecOutPin!, node.Output[0]);
            Replace([sequence, once, reset, branch, less, next, add], node, sequence);
            MoveLinks(counter, node.Output[1]);
            Remove(counter.ParentNode);
        }
    }

    /// <summary>
    /// Setting a replicated variable: the compiler puts FlushNetDormancy before it, and after it the call of its RepNotify function and, with the push model on,
    /// MarkPropertyDirtyFromRepIndex (FKCHandler_VariableSet::Transform). The last one also follows calls that take such a variable by reference, and nothing else can call it.
    /// </summary>
    private void ReplicatedSets()
    {
        foreach (var dirty in All<K2Node_CallFunction>().Where(c => c is { FunctionName: "MarkPropertyDirtyFromRepIndex", ExecPin: not null, ExecOutPin: not null })) RemoveFromExec(dirty);

        foreach (var set in All<K2Node_VariableSet>())
        {
            if (set.Property?.Flags.HasFlag(CUE4Parse.UE4.Objects.UObject.EPropertyFlags.Net) != true) continue;
            if (Single(set.ExecPin) is { ParentNode: K2Node_CallFunction { FunctionName: "FlushNetDormancy" } flush } before && Single(before) == set.ExecPin && SameTarget(flush, set))
                RemoveFromExec(flush);
            if (set.Property.RepNotifyFunction is { } notify && Single(set.ExecOutPin) is { ParentNode: K2Node_CallFunction call } after && call.FunctionName == notify &&
                after == call.ExecPin && Single(after) == set.ExecOutPin && SameTarget(call, set))
            {
                RemoveFromExec(call);
                set.Name = "SET w/ Notify";
            }
        }

        static bool SameTarget(BPNode call, K2Node_VariableSet set)
        {
            var (a, b) = (call.Input.Find(p => p.PinName == "Target"), set.Input.Find(p => p.PinName == "Target" && p != set.ValuePin));
            return a is not { LinkedTo.Count: > 0 } && b is not { LinkedTo.Count: > 0 } || a != null && b != null && SameValue(a, b);
        }
    }

    /// <summary>UK2Node_ConvertAsset: the library's conversion and, from soft to hard, a pure cast to the reference's own class.</summary>
    private void ConvertAssets()
    {
        foreach (var call in All<K2Node_CallFunction>())
        {
            if (call is K2Node_ConvertAsset || call.OuterName != "/Script/Engine.KismetSystemLibrary") continue;
            if (call.FunctionName is not ("Conv_SoftObjectReferenceToObject" or "Conv_SoftClassReferenceToClass" or "Conv_ObjectToSoftObjectReference" or "Conv_ClassToSoftClassReference")) continue;
            if (call.Input.Find(p => p.LinkedTo.Count == 1) is not { } source || call.GetFirstOutputParam() is not { } result) continue;

            var from = Single(source)!.PinType;
            var type = result.PinType;
            if (from.PinSubCategoryObject is { Length: > 0 } path && path != None) type.PinSubCategoryObject = path;
            var (input, output) = (In("Input", source.PinType with { PinSubCategoryObject = type.PinSubCategoryObject }), Out("Output", type));
            var cast = Single(result)?.ParentNode as K2Node_DynamicCast;
            if (cast is not { ExecPin: null } || cast.AsObjectPin.PinType.PinSubCategoryObject != type.PinSubCategoryObject || cast.Output.Any(p => p != cast.AsObjectPin && p.LinkedTo.Count > 0)) cast = null;

            MoveLinks(source, input);
            MoveLinks(cast?.AsObjectPin ?? result, output);
            Replace(cast == null ? [call] : [call, cast], new K2Node_ConvertAsset(call, input, output), call);
        }
    }

    /// <summary>
    /// A call whose Target is an array (UK2Node_CallFunction::CallForEachElementInArrayExpansion): i = 0 → Branch(i &lt; Length) → the call on Get(i) → i = i + 1 → Branch.
    /// Whoever builds that loop by hand uses a macro or a variable; only the compiler does it with a temporary.
    /// </summary>
    private void ArrayTargets()
    {
        foreach (var branch in All<K2Node_IfThenElse>())
        {
            if (branch.ExecPin!.LinkedTo.Count != 2) continue;
            var assigns = branch.ExecPin.LinkedTo.Select(p => p.ParentNode).OfType<K2Node_AssignmentStatement>().Where(a => a.ExecOutPin!.LinkedTo.Count == 1).ToList();
            if (assigns.Find(a => a.ValuePin is { LinkedTo.Count: 0, Value: "0" }) is not { } start || Single(start.VariablePin) is not { ParentNode: K2Node_TemporaryVariable } index) continue;
            if (assigns.Find(a => a != start) is not { } next || Step(next, index) is not { } add || Condition(branch, "Less_IntInt", index) is not { } less) continue;
            if (index.LinkedTo.Count != 5 || Single(less.Input.Find(p => p.PinName == "B"))?.ParentNode is not K2Node_CallFunction { FunctionName: "Array_Length" } length) continue;
            if (index.LinkedTo.Select(p => p.ParentNode).OfType<K2Node_CallFunction>().FirstOrDefault(n => n.FunctionName == "Array_Get") is not { } get) continue;

            var array = get.Input.Find(p => p.PinName == "TargetArray");
            if (array == null || length.Input.Find(p => p.PinName == "TargetArray") is not { } measured || !SameValue(array, measured)) continue;
            if (Single(get.Output.Find(p => p.PinType.PinCategory != PinType.exec)) is not { PinName: "Target" } target) continue;
            var call = target.ParentNode;
            var body = branch.Output.Find(p => p.PinName == "then")!;
            if (Single(body) != call.ExecPin || Single(call.ExecPin) != body || Single(call.ExecOutPin) != next.ExecPin || Single(next.ExecPin) != call.ExecOutPin) continue;

            CopyValue(array, target);
            Unlink(call.ExecPin!);
            Unlink(call.ExecOutPin!);
            MoveLinks(start.ExecPin!, call.ExecPin!);
            MoveLinks(branch.Output.Find(p => p.PinName == "else")!, call.ExecOutPin!);
            var sources = measured.LinkedTo.Select(p => p.ParentNode).ToList();
            foreach (var node in new[] { start, next, branch, less, add, get, length, index.ParentNode }) Remove(node);
            foreach (var source in sources) Prune(source);
        }
    }

    /// <summary>
    /// UK2Node_AddComponent, UK2Node_AddComponentByClass. If the component has variables with Expose on Spawn: Add (deferred) → Set…PropertyByName for each → Finish Add Component
    /// (FKismetCompilerUtilities::GenerateAssignmentNodes). Values passed by reference are assigned to a temporary right before.
    /// </summary>
    private void AddComponents()
    {
        foreach (var add in All<K2Node_CallFunction>())
        {
            if (add is K2Node_AddComponent || add.FunctionName is not (K2Node_AddComponent.Template or K2Node_AddComponent.ByClass) || add.OuterName != "/Script/Engine.Actor") continue;
            if (add.ExecPin == null || add.ExecOutPin == null) continue;
            var deferred = add.Input.Find(p => p.PinName == "bDeferredFinish"); // from 4.26 on; before, no variables were exposed
            var transform = add.Input.Find(p => p.PinName == "RelativeTransform");
            var component = add.Output.Find(p => p != add.ExecOutPin);
            if (transform == null || component == null) continue;

            var exposed = new List<GraphPin>();
            if (string.Equals(deferred?.Value, "true", StringComparison.OrdinalIgnoreCase) && !TakeIn(add, transform, component, exposed)) continue;

            // The editor hides what's for the compiler. What finds the template is still needed for copying.
            List<GraphPin> parms = add.FunctionName == K2Node_AddComponent.ByClass
                ? add.Input.Where(p => p != add.ExecPin && p != deferred).ToList()
                : add.Input.Where(p => p != add.ExecPin).ToList();
            deferred?.Value = "false";
            foreach (var pin in parms.Where(p => p.PinName == "bDeferredFinish" || p.PinName is "TemplateName" or "ComponentTemplateContext").Where(p => p.LinkedTo.Count == 0)) pin.HidePin();
            parms.AddRange(exposed);
            parms.Add(component);

            var node = new K2Node_AddComponent(add, parms, exposed);
            MoveLinks(add.ExecPin, node.ExecPin!);
            MoveLinks(add.ExecOutPin, node.ExecOutPin!);
            Replace([add], node, add);
        }
    }

    /// <summary>Takes in what the compiler put behind a deferred Add: the variables' values become pins. False, and nothing changed, if it isn't exactly that.</summary>
    private bool TakeIn(K2Node_CallFunction add, GraphPin transform, GraphPin component, List<GraphPin> exposed)
    {
        var values = new Dictionary<BPNode, GraphPin>(); // what a temporary has at this point
        var assigns = new List<BPNode>();
        var nodes = new List<BPNode>();
        var setters = new List<(string Name, GraphPin Value, GraphPin Source, bool IsObject)>();
        K2Node_AssignmentStatement? before = null;
        if (Single(transform)?.ParentNode is K2Node_TemporaryVariable temp)
        {
            before = AssignedJustBefore(add, temp.VarPin.LinkedTo.Where(IsWrite).Select(w => (K2Node_AssignmentStatement) w.ParentNode).ToHashSet());
            if (before == null) return false;
            assigns.Add(before);
            values[temp] = before.ValuePin;
        }
        var placed = ValueOf(transform);

        K2Node_CallFunction? finish = null;
        for (var last = add.ExecOutPin!; finish == null;)
        {
            if (Single(last) is not { } next || Single(next) != last) return false;
            switch (next.ParentNode)
            {
                case K2Node_AssignmentStatement assign when Single(assign.VariablePin)?.ParentNode is K2Node_TemporaryVariable variable:
                    assigns.Add(assign);
                    values[variable] = assign.ValuePin;
                    break;
                case K2Node_CallFunction { FunctionName: "FinishAddComponent" } call when Single(call.Input.Find(p => p.PinName == "Component")) == component:
                    nodes.Add(finish = call);
                    break;
                case K2Node_CallFunction set when ControlFlow.Statements.SpawnStatement.IsByNameSetter(set.FunctionName) &&
                                                  set.Input.Where(p => p != set.ExecPin && p.PinName != "Target").ToList() is [var target, { LinkedTo.Count: 0 } name, var value] && Single(target) == component:
                    nodes.Add(set);
                    setters.Add((name.Value, value, ValueOf(value), set.FunctionName == "SetObjectPropertyByName"));
                    break;
                default:
                    return false;
            }
            last = next.ParentNode.ExecOutPin!;
        }
        // The temporaries are this node's alone.
        var ours = nodes.Concat(assigns).Append(add).ToHashSet();
        if (values.Keys.Any(t => t.Output.Any(p => p.LinkedTo.Any(l => !ours.Contains(l.ParentNode))))) return false;

        foreach (var (name, value, source, isObject) in setters)
        {
            // By-name functions take any struct, enum or object: what's wired to them knows better.
            var type = Single(source) is { } wired && wired.PinType.PinCategory != PinType.Wildcard ? wired.PinType : source.PinType.PinCategory != PinType.Wildcard ? source.PinType : value.PinType;
            type.IsReference = false;
            if (isObject && type.PinCategory == PinType.Class) type.PinCategory = PinType.Object; // an asset given as a constant doesn't say which it is
            var pin = In(name, type);
            pin.StoredValue = source.StoredValue;
            CopyValue(source, pin);
            exposed.Add(pin);
        }
        if (placed != transform) CopyValue(placed, transform);
        Unlink(add.ExecOutPin!);
        MoveLinks(finish.ExecOutPin!, add.ExecOutPin!);
        var sources = nodes.Concat(assigns).SelectMany(n => n.Input).SelectMany(p => p.LinkedTo).Select(p => p.ParentNode).Distinct().ToList();
        if (before != null) RemoveFromExec(before);
        foreach (var node in nodes.Concat(assigns).Concat(values.Keys)) Remove(node);
        foreach (var source in sources.Where(s => s != add)) Prune(source);
        return true;

        GraphPin ValueOf(GraphPin pin) => Single(pin)?.ParentNode is K2Node_TemporaryVariable variable && values.TryGetValue(variable, out var assigned) ? assigned : pin;
    }

    /// <summary>The comparison of a counter that a Branch, and nothing else, goes by.</summary>
    private static K2Node_PromotableOperator? Condition(K2Node_IfThenElse branch, string function, GraphPin counter) =>
        Single(branch.Input.Find(p => p.PinName == "Condition")) is { ParentNode: K2Node_PromotableOperator op, LinkedTo.Count: 1 } && op.FunctionName == function &&
        Single(op.Input.Find(p => p.PinName == "A")) == counter ? op : null;

    /// <summary>"counter = counter + 1": the addition.</summary>
    private static K2Node_PromotableOperator? Step(K2Node_AssignmentStatement assign, GraphPin counter) =>
        Single(assign.VariablePin) == counter && Single(assign.ValuePin) is { ParentNode: K2Node_PromotableOperator { FunctionName: "Add_IntInt" } op, LinkedTo.Count: 1 } &&
        Single(op.Input.Find(p => p.PinName == "A")) == counter && op.Input.Find(p => p.PinName == "B") is { LinkedTo.Count: 0, Value: "1" } ? op : null;

    /// <summary>"ForEach EMyEnum" (found as a macro pattern), and "Byte to Enum": both name their enum on a pin the editor's node doesn't have.</summary>
    private void EnumLoops()
    {
        foreach (var loop in All<K2Node_MacroInstance>().Where(n => n.Name == "Foreach Enum"))
        {
            if (loop.Input.Find(p => p.PinName == "Enum")?.ObjectPath is not { Length: > 0 } path) continue;
            var value = Out("EnumValue", MakePinType(PinType.Byte));
            value.PinFriendlyName = "Enum Value";
            value.PinType.PinSubCategoryObject = path;
            // Only enums with hidden entries compile differently with this on.
            var skipHidden = In("SkipHidden", MakePinType(PinType.Bool));
            skipHidden.Value = "false";
            skipHidden.HidePin();
            var body = Out("LoopBody", MakePinType(PinType.exec));
            body.PinFriendlyName = "Loop Body";
            var completed = Out("then", MakePinType(PinType.exec));
            completed.PinFriendlyName = "Completed";
            var node = new K2Node_ForEachElementInEnum(path, [skipHidden, body, value, completed], loop.NodeInstr);
            MoveLinks(loop.Input[0], node.ExecPin!);
            MoveLinks(loop.Output.Find(p => p.PinName == "execute")!, body);
            MoveLinks(loop.Output.Find(p => p.PinName == "Enum value")!, value);
            MoveLinks(loop.Output.Find(p => p.PinName == "Completed")!, completed);
            Replace([loop], node, loop);
        }

        foreach (var cast in All<K2Node_CallFunction>().Where(n => n.FunctionName == "GetValidValue"))
        {
            cast.Name = "Byte to Enum"; // the editor's node; not earlier, as macro patterns go by the name
            if (cast.Input.Find(p => p.PinName == "Enum")?.ObjectPath is { Length: > 0 } path && cast.Output.Find(p => p.PinType.PinCategory == PinType.Byte) is { } result)
                result.PinType.PinSubCategoryObject = path;
        }
    }

    private static readonly HashSet<string> ArgumentConversions =
        ["Conv_IntToInt64", "Conv_ByteToInt64", "Conv_ByteToInt", "Conv_BoolToText", "Conv_NameToText", "Conv_StringToText", "Conv_ObjectToText"];

    /// <summary>UK2Node_FormatText: Format(pattern, Make Array of Make FormatArgumentData per argument).</summary>
    private void FormatTexts()
    {
        foreach (var format in All<K2Node_CallFunction>())
        {
            if (format.FunctionName != "Format" || !format.OuterName.EndsWith(".KismetTextLibrary", StringComparison.Ordinal)) continue;
            var pattern = format.Input.Find(p => p.PinName == "InPattern");
            var result = format.Output.Find(p => p.PinType.PinCategory == PinType.Text);
            if (pattern == null || result == null || Single(format.Input.Find(p => p.PinName == "InArgs")) is not { ParentNode: K2Node_MakeArray array, LinkedTo.Count: 1 }) continue;

            List<BPNode> nodes = [format, array];
            var arguments = new List<(string Name, GraphPin? Value)>();
            var known = true;
            foreach (var element in array.Input)
            {
                if (element.LinkedTo.Count == 0)
                {
                    // No arguments: the array keeps one default element.
                    known &= array.Input.Count == 1 && element.Value.Contains("ArgumentName=;");
                    continue;
                }
                if (Single(element) is not { ParentNode: K2Node_MakeStruct argument, LinkedTo.Count: 1 } ||
                    argument.Input.Find(p => p.PinName == "ArgumentName") is not { LinkedTo.Count: 0, Value.Length: > 0 } name)
                {
                    known = false;
                    break;
                }
                nodes.Add(argument);
                var value = argument.Input.Find(p => p.PinName.StartsWith("ArgumentValue", StringComparison.Ordinal) && p.PinName != "ArgumentValueType" && p.LinkedTo.Count == 1);
                // The compiler widens int and byte arguments and turns bool, name, string and object ones into text. It only does
                // that for wired arguments: a conversion with a typed-in value is the user's own node.
                if (Single(value) is { ParentNode: K2Node_CallFunction conversion, LinkedTo.Count: 1 } && ArgumentConversions.Contains(conversion.FunctionName) &&
                    conversion.GetFirstInputParam() is { LinkedTo.Count: 1 } converted)
                {
                    nodes.Add(conversion);
                    value = converted;
                }
                arguments.Add((name.Value, value));
            }
            if (!known) continue;

            var parms = new List<GraphPin> { pattern };
            pattern.SetName("Format");
            foreach (var (name, value) in arguments)
            {
                var source = Single(value);
                var pin = In(name, source?.PinType ?? MakePinType(PinType.Wildcard));
                if (source != null) Connect(source, pin);
                parms.Add(pin);
            }
            result.SetName("Result");
            parms.Add(result);
            Replace(nodes, new K2Node_FormatText(arguments.Select(a => a.Name).ToList(), parms, format.NodeInstr) { FunctionFlags = format.FunctionFlags, DeclaringClass = format.DeclaringClass }, format);
        }
    }

    /// <summary>UK2Node_GetDataTableRow: GetDataTableRowFromName (not callable by users) → Branch on whether it found the row.</summary>
    private void DataTableRows()
    {
        foreach (var call in All<K2Node_CallFunction>())
        {
            if (call.FunctionName != "GetDataTableRowFromName" || call.ExecPin == null) continue;
            var table = call.Input.Find(p => p.PinName == "Table");
            var rowName = call.Input.Find(p => p.PinName == "RowName");
            var row = call.Output.Find(p => p.PinName == "OutRow");
            var found = call.Output.Find(p => p.PinName == "ReturnValue");
            if (table == null || rowName == null || row == null) continue;
            if (Single(call.ExecOutPin)?.ParentNode is not K2Node_IfThenElse branch || Single(branch.ExecPin) != call.ExecOutPin ||
                Single(found) is not { } condition || condition.ParentNode != branch) continue;

            table.SetName("DataTable");
            row.SetName("ReturnValue");
            row.PinFriendlyName = "Out Row";
            var notFound = new GraphPin("RowNotFound", EEdGraphPinDirection.EGPD_Output, MakePinType(PinType.exec), "Row Not Found");
            var node = new K2Node_GetDataTableRow([notFound, table, rowName, row], call.NodeInstr) { FunctionFlags = call.FunctionFlags, DeclaringClass = call.DeclaringClass };
            MoveLinks(call.ExecPin, node.ExecPin!);
            MoveLinks(branch.Output.Find(p => p.PinName == "then")!, node.ExecOutPin!);
            MoveLinks(branch.Output.Find(p => p.PinName == "else")!, notFound);
            Replace([call, branch], node, call);
        }
    }

    /// <summary>
    /// UK2Node_Message: Cast to the interface → call; if the cast fails, each output is set to its default, and both ways go on at the same place.
    /// </summary>
    private void Messages()
    {
        foreach (var call in All<K2Node_CallFunction>())
        {
            if (call is K2Node_Message || call.ExecPin == null || call.ExecOutPin == null) continue;
            if (call.Input.Find(p => p.PinName == "Target") is not { } target || Single(target) is not { } source) continue;
            if (source.ParentNode is not K2Node_DynamicCast { ExecPin: not null, ExecFailedPin: not null } cast || source != cast.AsObjectPin) continue;
            if (cast.AsObjectPin.PinType.PinCategory != PinType.Interface || cast.AsObjectPin.LinkedTo.Count != 1) continue;
            if (Single(cast.ExecOutPin) != call.ExecPin || Single(call.ExecPin) != cast.ExecOutPin) continue;

            // The outputs' defaults after a failed cast: all of them, and nothing else.
            var outputs = call.Output.Where(p => p != call.ExecOutPin).ToList();
            var resets = new List<BPNode>();
            var failed = cast.ExecFailedPin;
            while (outputs.Count > 0 && Single(failed) is { } next && Single(next) == failed && outputs.Find(o => Resets(next.ParentNode, call, o)) is { } output)
            {
                outputs.Remove(output);
                resets.Add(next.ParentNode);
                failed = next.ParentNode.ExecOutPin!;
            }
            if (outputs.Count > 0 || !failed.LinkedTo.ToHashSet().SetEquals(call.ExecOutPin.LinkedTo)) continue;

            var parms = call.Input.Concat(call.Output).Where(p => p != call.ExecPin && p != call.ExecOutPin && p != target).ToList();
            var any = In("Target", MakePinType(PinType.Object));
            parms.Insert(0, any);
            var message = new K2Node_Message(call.FunctionName, call.OuterName, parms, call.NodeInstr) { FunctionFlags = call.FunctionFlags, DeclaringClass = call.DeclaringClass };
            MoveValue(cast.ObjectPin, any);
            MoveLinks(cast.ExecPin, message.ExecPin!);
            MoveLinks(call.ExecOutPin, message.ExecOutPin!);
            var cleared = resets.SelectMany(n => n.Input).SelectMany(p => p.LinkedTo).Select(p => p.ParentNode).OfType<K2Node_VariableGet>().ToList();
            Replace([cast, call, .. resets], message, cast);
            foreach (var get in cleared) Prune(get);
        }

        // "Set CallFunc_Get_Priority_Priority_1", or Clear for containers.
        static bool Resets(BPNode node, K2Node_CallFunction call, GraphPin output) => node switch
        {
            K2Node_VariableSet set => set.ValuePin.LinkedTo.Count == 0 && IsVariableOf(set.Property?.Name, call, output),
            K2Node_CallFunction { FunctionName: "Array_Clear" or "Set_Clear" or "Map_Clear" } clear => clear.Input.Where(p => p != clear.ExecPin && p.PinName.StartsWith("Target") && p.LinkedTo.Count > 0).ToList() is [var container] &&
                (Single(container) == output || Single(container)?.ParentNode is K2Node_VariableGet get && IsVariableOf(get.Property?.Name, call, output)),
            _ => false,
        };

        static bool IsVariableOf(string? variable, K2Node_CallFunction call, GraphPin output) =>
            variable != null && VariableNumber().Replace(variable, "") == VariableNumber().Replace(NotInNames().Replace($"CallFunc_{call.FunctionName}_{output.PinName}", "_"), "");
    }

    /// <summary>What the compiler adds if there are several of a name.</summary>
    [GeneratedRegex(@"_\d+$")]
    private static partial Regex VariableNumber();

    // "Clear Speed (No Wind)" → "Clear_Speed__No_Wind_".
    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex NotInNames();

    // ---- helpers ----

    /// <summary>Whether two inputs get the same value: the same constant, the same output, or equal pure expressions.</summary>
    private static bool SameValue(GraphPin a, GraphPin b, int depth = 0)
    {
        if (depth > 32 || a.LinkedTo.Count != b.LinkedTo.Count || a.LinkedTo.Count > 1) return false;
        if (a.LinkedTo.Count == 0) return a.Value == b.Value && a.ObjectPath == b.ObjectPath;
        var (x, y) = (a.LinkedTo[0], b.LinkedTo[0]);
        if (x == y) return true;
        var (n, m) = (x.ParentNode, y.ParentNode);
        if (n == m || !IsPure(n) || !IsPure(m) || n.NodeType != m.NodeType || n.Name != m.Name || n.Input.Count != m.Input.Count) return false;
        if (n.Output.IndexOf(x) != m.Output.IndexOf(y)) return false;
        if (n is K2Node_VariableGet g && m is K2Node_VariableGet h && (g.Property?.Name != h.Property?.Name || g.Property?.Owner != h.Property?.Owner)) return false;
        return n.Input.Zip(m.Input).All(p => SameValue(p.First, p.Second, depth + 1));
    }

    private static bool IsPure(BPNode node) => node is not (K2Node_TemporaryVariable or K2Node_FunctionEntry) &&
                                               !node.Input.Concat(node.Output).Any(p => p.PinType.PinCategory == PinType.exec);

    private List<T> All<T>() where T : BPNode => _graph.Nodes.OfType<T>().Where(n => !_removed.Contains(n)).ToList();

    private static GraphPin? Single(GraphPin? pin) => pin?.LinkedTo.Count == 1 ? pin.LinkedTo[0] : null;

    private static GraphPin In(string name, GraphPinType type) => new(name, EEdGraphPinDirection.EGPD_Input, type);
    private static GraphPin Out(string name, GraphPinType type) => new(name, EEdGraphPinDirection.EGPD_Output, type);

    private static void Unlink(GraphPin pin)
    {
        foreach (var other in pin.LinkedTo.ToList())
        {
            other.Disconnect(pin);
            pin.Disconnect(other);
        }
    }

    private static void MoveLinks(GraphPin from, GraphPin to)
    {
        if (to.IsOutput) to.Variable ??= from.Variable;
        var links = from.LinkedTo.ToList();
        Unlink(from);
        foreach (var other in links) Connect(to, other);
    }

    private static void CopyValue(GraphPin from, GraphPin to)
    {
        Unlink(to);
        to.Value = from.Value;
        to.ObjectPath = from.ObjectPath;
        foreach (var source in from.LinkedTo.ToList()) Connect(source, to);
    }

    private static void MoveValue(GraphPin from, GraphPin to)
    {
        to.Value = from.Value;
        to.ObjectPath = from.ObjectPath;
        MoveLinks(from, to);
    }

    private void Remove(BPNode node)
    {
        if (!_removed.Add(node)) return;
        foreach (var pin in node.Input.Concat(node.Output).Where(p => p.ParentNode == node)) Unlink(pin);
    }

    /// <summary>Removes nodes and adds what they stood for. Pins that moved to the new node keep their links.</summary>
    private void Replace(IEnumerable<BPNode> nodes, BPNode replacement, BPNode at)
    {
        foreach (var node in nodes) Remove(node);
        (replacement.X, replacement.Y) = (at.X, at.Y);
        _graph.AddNode(replacement);
    }

    /// <summary>Removes a pure node nothing uses any more, and what only it used.</summary>
    private void Prune(BPNode? node)
    {
        if (node == null || !IsPure(node) || node.Output.Any(p => p.LinkedTo.Count > 0)) return;
        var sources = node.Input.SelectMany(p => p.LinkedTo).Select(p => p.ParentNode).Distinct().ToList();
        Remove(node);
        foreach (var source in sources) Prune(source);
    }

    /// <summary>Takes a node out of the execution chain, joining what's before and after it.</summary>
    private void RemoveFromExec(BPNode node)
    {
        var (before, after) = (node.ExecPin!.LinkedTo.ToList(), node.ExecOutPin!.LinkedTo.ToList());
        var sources = node.Input.Where(p => p != node.ExecPin).SelectMany(p => p.LinkedTo).Select(p => p.ParentNode).Distinct().ToList();
        Remove(node);
        foreach (var from in before)
        foreach (var to in after)
            if (from.ParentNode != node && to.ParentNode != node && !from.LinkedTo.Contains(to)) Connect(from, to);
        foreach (var source in sources) Prune(source);
    }

    /// <summary>"AIMoveTo" → "AI Move To".</summary>
    private static string Title(string function) => Regex.Replace(function, "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
}
