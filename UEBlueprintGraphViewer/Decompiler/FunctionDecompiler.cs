using CUE4Parse.UE4.Kismet;
using CUE4Parse.Utils;
using CUE4Parse.UE4.Objects.UObject;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CUE4Parse.UE4.Assets.Exports;
using UEBlueprintGraphViewer.Assets;
using UEBlueprintGraphViewer.ControlFlow;
using UEBlueprintGraphViewer.ControlFlow.Statements;
using UEBlueprintGraphViewer.Engine;
using UEBlueprintGraphViewer.Nodes;
using static UEBlueprintGraphViewer.BPGraph;
using static UEBlueprintGraphViewer.ControlFlow.ControlFlowUtils;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;
using static UEBlueprintGraphViewer.Engine.PropertiesUtils;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.Decompiler
{
    public partial class FunctionDecompiler
    {
        readonly public GlobalDecompilerContext GlobalContext;

        readonly public BPGraph Graph = new();

        public LocalVariablesStorage LocalVars;

        UpdateProgressDelegate? _updateProgress;

        DecompilationResult _result;

        private readonly HashSet<BPNode> _unresolvedCalls = [];
        private readonly HashSet<(string? Class, string Function)> _unresolvedFunctions = [];

        // Not empty: that would mean self.
        private const string UnknownClass = "?";

        public FunctionDecompiler(GlobalDecompilerContext globalContext)
        {
            GlobalContext = globalContext;
        }
        
        /// <summary>
        /// Fills the component's class, the class declaring the delegate and its signature, so the editor node can be
        /// rebuilt. Missing data (component from an unmapped parent, delegate not in the mappings) leaves fields null.
        /// </summary>
        private void ResolveComponentBinding(K2Node_ComponentBoundEvent node, ComponentDelegateData data)
        {
            node.ComponentName = data.ComponentName;
            node.DelegateName = data.DelegateName;
            try
            {
                var component = FindMember(GlobalContext.CurrentAsset.GeneratedClass, data.ComponentName);
                var componentClass = component?.PinType.PinSubCategoryObject;
                if (string.IsNullOrEmpty(componentClass) || componentClass == "None") return;
                node.ComponentClass = componentClass;

                // A component's class can be a Blueprint, with dispatchers of its own or of its parents.
                var del = componentClass.Starts("/Script/")
                    ? FindNativeMember(componentClass, data.DelegateName)
                    : FindMember(component!.PropertyClassPackageIndex?.Load<UStruct>(), data.DelegateName);
                if (del == null) return;
                node.DeclaringClass = node.DelegateOwnerClass = del.Owner;
                node.SignatureFunction = string.IsNullOrEmpty(del.DelegateSignatureFunction) ? null : del.DelegateSignatureFunction;
                node.SignatureOuter = string.IsNullOrEmpty(del.DelegateSignatureObjectPath) ? null : del.DelegateSignatureObjectPath;
            }
            catch (Exception)
            {
                // Optional data: the graph is still complete without it.
            }
        }

        /// <summary>A property of a class or its parents: from the archives as far as they go, then from the mappings.</summary>
        private PropertyData? FindMember(UStruct? type, string name)
        {
            for (var depth = 0; type != null && depth < 64; depth++)
            {
                if (type.ChildProperties?.OfType<FProperty>().FirstOrDefault(p => string.Equals(p.Name.Text, name, StringComparison.OrdinalIgnoreCase)) is { } property)
                    return new PropertyData(property, type);
                var parent = type.SuperStruct?.ResolvedObject?.GetPathName();
                if (parent == null) return null;
                if (parent.Starts("/Script/")) return FindNativeMember(parent, name);
                type = type.SuperStruct!.Load<UStruct>();
            }
            return null;
        }

        private PropertyData? FindNativeMember(string classPath, string name)
        {
            for (var type = GlobalContext.Game.Jmap?.GetObjectData(classPath); type != null; type = type.SuperStruct)
                if (type.Properties.GetValueOrDefault(name) is { } property) return property;
            return null;
        }

        public FunctionDecompiler(Asset asset, GameSettings game, UFunction func)
        {
            GlobalContext = new(asset, game, func);
        }

        public Task<DecompilationResult> DecompileAsync(UpdateProgressDelegate? updateProgress)
        {
            return Task.Run(() => Decompile(updateProgress));
        }

        // Main decompile function
        public DecompilationResult Decompile(UpdateProgressDelegate? updateProgress)
        {
            _updateProgress = updateProgress;

            _result = new();

            try
            {
                if (GlobalContext.IsUbergraph)
                {
                    DecompileUbergraph();
                }
                else
                {
                    LocalVariablesStorage localVars = ParseFunctionArguments(GlobalContext.FunctionToDecompile);
                    BPNode entryNode = new K2Node_FunctionEntry(GlobalContext.FunctionToDecompile.Name, localVars.GetLocalPins(), null) { FunctionFlags = GlobalContext.FunctionToDecompile.FunctionFlags };
                    Graph.AddNode(entryNode);
                    InitTempVariables(localVars);
                    ControlFlowContext flowContext = new();
                    flowContext.Flow.DecompileFlow(GlobalContext.CurrentFunction.ScriptBytecode);
                    StartDecompilation(localVars, entryNode.ExecOutPin!, flowContext);
                }
            }
            catch (DecompilerException e)
            {
                _result.AddProblem(e.Message, e.Context, true);
            }
            catch (Exception e)
            {
                _result.AddProblem($"{e.Message}\n{e.StackTrace}", null, true);
            }

            ConnectJoins();

            // remove connections to phantom pins
            foreach (BPNode node in Graph.Nodes)
            {
                node.RemoveFakeConnections();
            }

            CheckUnreachedPoints();
            ReportUnresolvedVariables();
            if (GlobalContext.IsUbergraph && GlobalContext.CurrentAsset.UnknownBindings is { Count: > 0 } unknown)
                _result.AddProblem("Events bound to a kind of input that isn't known, shown as ordinary events:\n" + string.Join("\n", unknown), null, false);
            
            if (GlobalContext.IsParsingMacros)
            {
                Graph.ProcessMacros();
                NodeExpansions.Collapse(Graph, message => _result.AddProblem(message, null, false));
            }
            
            if (GlobalContext.IsClearingTempVars)
                NodeExpansions.ClearSingleUseTemps(Graph, message => _result.AddProblem(message, null, false));

            // A Select's temporaries can lie between a loop's nodes, which then only look like the macro once those are gone.
            if (GlobalContext.IsParsingMacros && Graph.Nodes.Any(n => n is K2Node_TemporaryVariable))
                Graph.ProcessMacros();

            if (GlobalContext.IsClearingTempVars)
                NodeExpansions.MergeCopies(Graph, message => _result.AddProblem(message, null, false));

            GlobalContext.Enums.Apply(Graph.Nodes); // after merging: what a node is wired to tells its enums

            // Connected ones are ordinary nodes: someone placed them, or they're the content of a macro of the game.
            var loose = LeftoverTemps.Loose(Graph.Nodes);
            if (loose.Count > 0)
                _result.AddProblem("Found local variables that aren't connected. Something about them wasn't understood.\n" +
                                   string.Join("\n", LeftoverTemps.Describe(loose)), null, false);

            return _result;
        }

        private void ReportUnresolvedVariables()
        {
            if (GlobalContext.UnresolvedVariables.Count == 0) return;

            foreach (var branch in Graph.Nodes.OfType<K2Node_IfThenElse>())
                if (branch.Input.Find(o => o.PinName == "Condition") is { } condition)
                    GiveType(condition, MakePinType(PinType.Bool));

            _result.AddProblem("Variables of classes that aren't in the archives or the mappings: " +
                               "their types are taken from what they're connected to, or unknown (gray)\n" +
                               string.Join("\n", GlobalContext.UnresolvedVariables.GroupBy(o => o.Owner).Select(o =>
                                   $"{(o.Key == "" ? "unknown class" : o.Key)}: {string.Join(", ", o.Select(v => v.Name))}")), null, false);
        }

        /// <summary>Gives the pin and the unresolved variables it's connected to a type, if they have none yet.</summary>
        internal static void GiveType(GraphPin pin, GraphPinType type)
        {
            if (pin.PinType.PinCategory != PinType.Wildcard || type.PinCategory is PinType.Wildcard or PinType.Unknown) return;
            var sources = pin.LinkedTo.Where(o => o.PinType.PinCategory == PinType.Wildcard && o.ParentNode is K2Node_VariableGet { Property.IsUnresolved: true }).ToList();
            if (sources.Count == 0) return;

            type.IsReference = false;
            pin.PinType = type;
            foreach (var source in sources)
            {
                source.PinType = type;
                foreach (var other in source.LinkedTo.Where(o => o.PinType.PinCategory == PinType.Wildcard))
                    other.PinType = type;
            }
        }

        private void DecompileUbergraph()
        {
            ProcessUbergraphBeginning();

            List<UFunction> eventsList = [.. GlobalContext.CurrentAsset.SortedEvents];
            if (Settings.Instance.SelectedEventFirst)
            {
                eventsList.Remove(GlobalContext.FunctionToDecompile);
                eventsList.Insert(0, GlobalContext.FunctionToDecompile);
            }
            foreach (var e in GlobalContext.CurrentAsset.ComponentDelegates)
                eventsList.RemoveAll(o => o.Name == e.FunctionName);
            foreach (var e in GlobalContext.CurrentAsset.InputEvents)
                eventsList.RemoveAll(o => o.Name == e.FunctionName);
            foreach (var e in GlobalContext.CurrentAsset.WidgetAnimationEvents)
                eventsList.RemoveAll(o => o.Name == e.FunctionName);
            foreach (var e in GlobalContext.CurrentAsset.Timelines)
                eventsList.RemoveAll(o => o.Name == e.UpdateFunctionName || o.Name == e.FinishedFunctionName);

            // preloading all ubergraph properties
            GlobalContext.FunctionLocals.AddRange(GetStructProperties(GlobalContext.CurrentAsset.UbergraphFunction!));
            
            LocalVariablesStorage tempVars = new();
            InitTempVariables(tempVars);
            
            Dictionary<UFunction, uint> entryPoints = [];
            foreach (UFunction func in GlobalContext.CurrentAsset.SortedEvents)
                entryPoints.Add(func, GetUbergraphEntryPoint(func.ScriptBytecode));
            
            ControlFlowContext flowContext = new();
            flowContext.Flow.EntryPoints = entryPoints.Values.ToList();
            flowContext.Flow.DecompileFlow(GlobalContext.CurrentFunction.ScriptBytecode);
            
            var inputEvents = PrepareInputEvents();

            // Decompiling every timeline before events so it will be possible to connect to it
            foreach (TimelineData timeline in GlobalContext.CurrentAsset.Timelines)
            {
                K2Node_Timeline entryNode = new K2Node_Timeline(timeline.VariableName, timeline.FloatTracks, null);
                Graph.AddNode(entryNode);
                LocalVariablesStorage localVars = new();
                foreach (var tempVar in tempVars.GetLocalVars())
                    localVars.Create(tempVar.VarName, tempVar.ParamPin);
                
                localVars.Create(timeline.DirectionPropertyName, entryNode.Direction);

                foreach (var track in timeline.FloatTracks)
                {
                    localVars.Create(track.PropertyName, entryNode.Tracks[track.TrackName]);
                }
                
                if (GlobalContext.CurrentAsset.SortedEvents.Find(o => o.Name.ToString() == timeline.UpdateFunctionName) is { } updateFunc)
                    StartDecompilation(localVars.Clone(), entryNode.Update, flowContext, entryPoints[updateFunc]);
                if (GlobalContext.CurrentAsset.SortedEvents.Find(o => o.Name.ToString() == timeline.FinishedFunctionName) is { } finishedFunc)
                    StartDecompilation(localVars, entryNode.Finished, flowContext, entryPoints[finishedFunc]);
            }
            
            // Decompiling every graph events
            foreach (UFunction func in eventsList)
            {
                LocalVariablesStorage localVars = GetEventParamPins(func);
                BPNode entryNode = new K2Node_Event(func.Name, localVars.GetLocalPins(), null) { FunctionFlags = func.FunctionFlags };
                Graph.AddNode(entryNode);
                foreach (var tempVar in tempVars.GetLocalVars())
                    localVars.Create(tempVar.VarName, tempVar.ParamPin);
                StartDecompilation(localVars, entryNode.ExecOutPin!, flowContext, entryPoints[func]);
            }

            foreach (var data in GlobalContext.CurrentAsset.ComponentDelegates.Where(o => o.FunctionName != "None"))
            {
                // Bindings can outlive their event.
                if (GlobalContext.CurrentAsset.SortedEvents.Find(o => o.Name.ToString() == data.FunctionName) is not { } func) continue;
                LocalVariablesStorage localVars = GetEventParamPins(func);
                var boundEvent = new K2Node_ComponentBoundEvent(func.Name, $"{data.DelegateName} ({data.ComponentName})", localVars.GetLocalPins(), null) { FunctionFlags = func.FunctionFlags };
                ResolveComponentBinding(boundEvent, data);
                BPNode entryNode = boundEvent;
                Graph.AddNode(entryNode);
                foreach (var tempVar in tempVars.GetLocalVars())
                    localVars.Create(tempVar.VarName, tempVar.ParamPin);
                StartDecompilation(localVars, entryNode.ExecOutPin!, flowContext, entryPoints[func]);
            }
            
            foreach (var data in GlobalContext.CurrentAsset.WidgetAnimationEvents.Where(o => o.FunctionName != "None"))
            {
                UFunction func = GlobalContext.CurrentAsset.SortedEvents.Find(o => o.Name.ToString() == data.FunctionName)!;
                BPNode entryNode = new K2Node_WidgetAnimationEvent(data.FunctionName, data.Type, data.AnimationName, data.UserTag, null);
                Graph.AddNode(entryNode);
                StartDecompilation(new(), entryNode.ExecOutPin!, flowContext, entryPoints[func]);
            }
            
            foreach (var (localVars, node, exec, entryPoint) in inputEvents)
            {
                if (!Graph.Nodes.Contains(node)) Graph.AddNode(node);
                foreach (var tempVar in tempVars.GetLocalVars())
                    localVars.Create(tempVar.VarName, tempVar.ParamPin);
                StartDecompilation(localVars, exec, flowContext, entryPoint);
            }

            // The nodes of input events with the temporaries their values are read from. Several events can run into the same code, whichever comes first.
            List<(LocalVariablesStorage Locals, BPNode Node, GraphPin Exec, uint EntryPoint)> PrepareInputEvents()
            {
                var prepared = new List<(LocalVariablesStorage, BPNode, GraphPin, uint)>();
                Dictionary<string, BPNode> inputEventEntries = [];
                foreach (var data in GlobalContext.CurrentAsset.InputEvents.Where(o => o.FunctionName != "None"))
                {
                    UFunction func = GlobalContext.CurrentAsset.SortedEvents.Find(o => o.Name.ToString() == data.FunctionName)!;
                    LocalVariablesStorage localVars = GetEventParamPins(func);
                    if (!inputEventEntries.TryGetValue(data.Name, out var entryNode))
                    {
                        K2Node_Event inputEvent = data.Type switch
                        {
                            InputEventType.EnhancedInputAction => new K2Node_EnhancedInputAction(func.Name, data.Name, localVars.GetLocalPins(), null) { InputActionPath = data.InputActionPath },
                            InputEventType.InputAction => new K2Node_InputAction(func.Name, data.Name, localVars.GetLocalPins(), null),
                            InputEventType.InputAxisAction => new K2Node_InputAxisEvent(func.Name, data.Name, localVars.GetLocalPins(), null),
                            InputEventType.Key => new K2Node_InputKey(func.Name, data.Name, localVars.GetLocalPins(), null),
                            InputEventType.InputAxisKey => new K2Node_InputAxisKey(func.Name, data.Name, localVars.GetLocalPins(), null),
                            InputEventType.DebugKey => new K2Node_InputDebugKey(func.Name, data.Name, localVars.GetLocalPins(), null),
                            _ => throw new ArgumentOutOfRangeException()
                        };
                        inputEvent.InputProperties = data.NodeProperties;
                        inputEventEntries.Add(data.Name, entryNode = inputEvent);
                    }

                    int pinIndex = data.PinType switch
                    {
                        InputEventPinType.Pressed => 0,
                        InputEventPinType.Released => 1,
                        InputEventPinType.Triggered => 0,
                        InputEventPinType.Started => 1,
                        InputEventPinType.Ongoing => 2,
                        InputEventPinType.Canceled => 3,
                        InputEventPinType.Completed => 4,
                        InputEventPinType.AxisExec => 0,
                        _ => throw new ArgumentOutOfRangeException()
                    };

                    var jump = flowContext.Flow.GetEntryPointJump(entryPoints[func]);
                    int startOffset = 0;
                    GraphPin[] inputPins = [.. entryNode.Output.Where(o => o.PinType.PinCategory != PinType.exec)];

                    // remove temp variables at the start
                    // looks bad but i can't find a way other than hardcode it
                    if (data.Type is InputEventType.Key or InputEventType.InputAction or InputEventType.DebugKey)
                    {
                        // "Temp = K2Node_InputKeyEvent_Key_1". Debug keys in UE5 have an ActionValue as well.
                        while (startOffset < inputPins.Length && startOffset < jump.Destination.Instructions.Count &&
                               jump.Destination.Instructions[startOffset] is EX_Let let && ToName(let.Property).StartsWith("Temp_struct_Variable"))
                        {
                            var value = let.Assignment is EX_VariableBase from ? VariableNumber().Replace(VarInstrToName(from), "") : "";
                            int index = Array.FindIndex(inputPins, o => value.EndsWith($"Event_{o.PinName}"));
                            if (index < 0 && startOffset > 0) break;
                            BindTempInputVars(ToName(let.Property), tempVars, inputPins, Math.Max(index, 0));
                            GlobalContext.MarkAsParsed(let.StatementIndex);
                            startOffset++;
                        }
                    }
                    else if (data.Type == InputEventType.EnhancedInputAction)
                    {
                        startOffset = BindInputActionValues(jump.Destination.Instructions, tempVars, inputPins);
                    }

                    jump.StartIndex = startOffset;
                    prepared.Add((localVars, entryNode, entryNode.Output[pinIndex], entryPoints[func]));
                }
                return prepared;
            }

            // K2Node_EnhancedInputAction: each event first copies its values to temporaries all events of the action share, and the graph reads those.
            // "Conv = Conv_InputActionValueToAxis2D(Event_ActionValue); Temp = Conv; Temp_1 = (double) Event_ElapsedTime; …". Returns how many instructions that takes.
            int BindInputActionValues(IReadOnlyList<KismetExpression> instructions, LocalVariablesStorage temps, GraphPin[] pins)
            {
                const string parameter = "K2Node_EnhancedInputActionEvent_";
                var converted = "";
                var bound = new HashSet<string>();
                var count = 0;
                foreach (var instruction in instructions)
                {
                    var (target, value) = instruction switch
                    {
                        EX_Let let => (let.Variable, let.Assignment),
                        EX_LetBase let => (let.Variable, let.Assignment),
                        _ => (null, null),
                    };
                    if (target is not EX_VariableBase) break;
                    var name = VarInstrToName(target);
                    if (value is EX_Cast cast) value = cast.Target;

                    if (value is EX_CallMath { Parameters: [EX_VariableBase from] } call && call.GetNameAndOuter().Item1.StartsWith("Conv_InputActionValueTo") && VarInstrToName(from).StartsWith(parameter))
                    {
                        converted = name;
                    }
                    else if (value is EX_VariableBase source && VarInstrToName(source) is var sourceName && (sourceName == name && bound.Contains(name) || name.StartsWith("Temp_")))
                    {
                        if (sourceName != name) // else what's left of a conversion: "Temp = Temp"
                        {
                            var pin = sourceName == converted ? pins.FirstOrDefault() : sourceName.StartsWith(parameter) ? pins.FirstOrDefault(o => o.PinName == VariableNumber().Replace(sourceName[parameter.Length..], "")) : null;
                            if (pin == null) break;
                            var type = temps.GetLocalVars().FirstOrDefault(o => o.VarName == name)?.ParamPin.PinType;
                            if (pin == pins[0] && type != null && sourceName == converted) pin.PinType = type.Value; // "Vector 2D" instead of the action's general value
                            BindTempInputVars(name, temps, pins, Array.IndexOf(pins, pin));
                            bound.Add(name);
                        }
                    }
                    else break;

                    GlobalContext.MarkAsParsed(instruction.StatementIndex);
                    count++;
                }
                return count;
            }

            void BindTempInputVars(string tempVarName, LocalVariablesStorage localVariablesStorage, GraphPin[] localVars,
                int index)
            {
                var tempVar = localVariablesStorage.GetLocalVars().FirstOrDefault(o => o.VarName == tempVarName);
                // remove K2Node_TemporaryVariable node
                if (tempVar.ParamPin.ParentNode is K2Node_TemporaryVariable node)
                    Graph.RemoveNode(node);
                tempVar.ParamPin = localVars[index];
            }
        }

        private void InitTempVariables(LocalVariablesStorage localVars)
        {
            foreach (var tempVarProp in GlobalContext.FunctionLocals.Where(o => o.IsTempVar()))
            {
                // can have only one node per each temporary variable (disallow duplicates)
                K2Node_TemporaryVariable temp;
                if (Graph.Nodes.FirstOrDefault(o => 
                        o is K2Node_TemporaryVariable t && t.VarName == tempVarProp.Name)
                    is K2Node_TemporaryVariable tempNode)
                {
                    temp = tempNode;
                }
                else
                {
                    temp = new(tempVarProp, null);
                    Graph.AddNode(temp);
                }
                GraphPin tempVarPin = temp.GetFirstOutputParam()!;
                localVars.Create(tempVarProp.Name, tempVarPin);
            }
        }

        private void StartDecompilation(LocalVariablesStorage localVars, GraphPin entryPin, ControlFlowContext flowContext, uint? entryPoint = null)
        {
            DecompilerContext context = new(this, GlobalContext, entryPin, localVars, flowContext, entryPoint);
            ProcessInstructions(context);
        }

        // Get all instructions which was not reached during decompilation due to some errors probably
        private void CheckUnreachedPoints()
        {
            var unreachedInstrs = GlobalContext.CurrentFunction.ScriptBytecode.Where(o => o is not EX_EndOfScript && !GlobalContext.ParsedInstructions.Contains(o.StatementIndex));

            if (unreachedInstrs.Any())
                _result.AddProblem($"Found unreached instructions ({string.Join(", ", unreachedInstrs.Select(o => o.StatementIndex))})\n" +
                                   string.Join(", ", unreachedInstrs.Select(o => $"{o.StatementIndex} {o.Token}")), null, false);
        }

        // Init function params and return params pins
        private LocalVariablesStorage ParseFunctionArguments(UFunction function)
        {
            LocalVariablesStorage localVars = new();

            foreach (PropertyData property in GetStructProperties(function))
            {
                GlobalContext.FunctionLocals.Add(property);

                if (!property.IsFunctionParam()) continue;

                bool isInput = property.IsInputParam();

                GraphPin pin = new GraphPin(property.Name, !isInput, property.PinType);

                if (isInput)
                {
                    localVars.Create(property.Name, pin);
                }
                else
                {
                    localVars.CreateOut(property.Name, pin);
                }
            }
            return localVars;
        }

        // Validate ubergraph beginning
        // Structure:
        // 1 - Push return address to stack (optional)
        // 2 - Jump to EntryPoint instruction
        private void ProcessUbergraphBeginning()
        {
            GlobalContext.MarkAsParsedAndCanVisitAgain(0);
            var script = GlobalContext.CurrentFunction.ScriptBytecode;
            if (script[0] is EX_PushExecutionFlow && script[1] is EX_ComputedJump)
            {
                GlobalContext.MarkAsParsedAndCanVisitAgain(script[1].StatementIndex);
            }
            else if (script[0] is not EX_ComputedJump)
            {
                throw new DecompilerException("Jump to ubergraph entry point not found");
            }
        }

        // Init event params pins
        // Event params have their own names in ubergraph. We get them from setters before calling ubergraph
        // Params can only be inputs
        private LocalVariablesStorage GetEventParamPins(UFunction eventFunc)
        {
            LocalVariablesStorage localVars = new();
            foreach (KismetExpression e in eventFunc.ScriptBytecode)
            {
                if (e is not EX_LetValueOnPersistentFrame let) break;

                string nameInUbergraph = ToName(let.DestinationProperty);
                PropertyData propInUbergraph = GlobalContext.FunctionLocals.Find(o => o.Name.EqualsFName(nameInUbergraph)) ??
                    throw new DecompilerException($"Failed to find ubergraph property {nameInUbergraph}");

                string name = VarInstrToName(let.AssignmentExpression);
                GraphPin pin = new GraphPin(name, false, propInUbergraph.PinType);
                localVars.Create(nameInUbergraph, pin);
            }
            return localVars;
        }

        // Decompiling kismet bytecodes into nodes
        public void ProcessInstructions(DecompilerContext context)
        {
            LocalVars = context.LocalVars;

            while (true)
            {
                while (context.BlockIndex < context.Block.Instructions.Count)
                {
                    _updateProgress?.Invoke(GlobalContext.ParsedInstructions.Count, GlobalContext.CurrentFunction.ScriptBytecode.Length);

                    var instr = context.GetInstr();

                    if (instr is EX_Return)
                        break;

                    // if statement is already parsed just connect to corresponding node
                    if (!GlobalContext.CanVisitThisInstruction(instr.StatementIndex))
                    {
                        _joins.Add((context.LastPin, instr.StatementIndex));
                        return;
                    }

                    context.MarkAsParsed();

                    if (context.BlockIndex == context.Block.Instructions.Count - 1)
                        break;

                    if (instr is EX_PushExecutionFlow)
                    {
                        var seq = context.Block.GetSequence(context.BlockIndex);
                        SequenceStatement sequence = new(context, seq);
                        context.ControlFlow.Sequences.Add(seq);
                        sequence.Decompile();
                        return;
                    }

                    // complex control flow nodes
                    if (CheckForComplexControlFlowNodes(context))
                        return;

                    if (instr is EX_Context c)
                    {
                        if (c.ContextExpression is EX_FinalFunction f)
                        {
                            (string name, string outer) = f.GetNameAndOuter();
                            if (outer == "TimelineComponent")
                            {
                                var contextPin = ArgToPin(c.ObjectExpression);
                                if (Graph.Nodes.OfType<K2Node_Timeline>()
                                        .FirstOrDefault(o => o.Name == contextPin.LinkedTo.FirstOrDefault()?.PinName) is { } node)
                                {
                                    Graph.RemoveNode(contextPin.LinkedTo[0].ParentNode);
                                    GraphPin? nextPin = name switch
                                    {
                                        "Play" => node.Play,
                                        "PlayFromStart" => node.PlayFromStart,
                                        "Stop" => node.Stop,
                                        "Reverse" => node.Reverse,
                                        "ReverseFromEnd" => node.ReverseFromEnd,
                                        "SetNewTime" => node.SetNewTime,
                                        _ => null
                                    };
                                    if (nextPin != null)
                                    {
                                        if (name == "SetNewTime")
                                        {
                                            GraphPin newTimePin = ArgToPin(f.Parameters[0]);
                                            node.NewTime.Value = newTimePin.Value;
                                            if (newTimePin.IsConnected)
                                            {
                                                Connect(node.NewTime, newTimePin.LinkedTo[0]);
                                                newTimePin.LinkedTo[0].Disconnect(newTimePin);
                                            }
                                        }
                                        Connect(context.LastPin, nextPin);
                                        context.MarkAsParsed();
                                        context.BlockIndex++;
                                        continue;
                                    }
                                }
                            }
                        }
                        
                    }
                    
                    // nodes that consists of multiple instructions
                    if (CheckForMultiInstrNodes(context))
                        continue;

                    // nodes that consists of one instruction
                    BPNode? newNode = InstrToNodes(instr);
                    context.BlockIndex++;

                    if (newNode == null) continue;

                    Graph.AddNode(newNode);
                    if (!newNode.Pure && newNode.ExecOutPin != null)
                    {
                        Connect(context.LastPin, newNode.ExecPin);
                        context.LastPin = newNode.ExecOutPin;
                    }
                }


                switch (context.Block.Type)
                {
                    case BlockType.Return:
                        new ReturnStatement(context).Decompile();
                        return;
                    case BlockType.BranchEnd:
                        return;
                    case BlockType.BranchEndIfNot:
                    case BlockType.JumpIfNot:
                        new IfStatement(context).Decompile();
                        return;
                    case BlockType.JumpToEntryPoint:
                        var jump = context.ControlFlow.Flow.GetEntryPointJump(context.EntryPoint!.Value);
                        context.ResolveJump(jump);
                        continue;
                    case BlockType.Jump:
                        context.ResolveJump(context.Block.Jumps[0]);
                        continue;
                    case BlockType.LatentAction:
                        var node = Graph.Nodes.Last();
                        GraphPin? latentPin = node.Input.Find(o =>
                            o.PinType is { PinCategory: PinType.Struct, PinSubCategoryObject: "/Script/Engine.LatentActionInfo" });
                        latentPin?.HidePin();

                        if (context.Block.Jumps.Count == 1)
                        {
                            context.ResolveJump(context.Block.Jumps[0]);
                            continue;
                        }
                        return;
                    default:
                        throw new DecompilerException("Unknown block type", context);
                }
            }
        }

        /// <summary>Paths that ran into an instruction another path had parsed already: the pin they come from, and that instruction.</summary>
        private readonly List<(GraphPin Pin, int Index)> _joins = [];

        /// <summary>
        /// Wires each of them to where the first path went from there: the next node, which may be a Return node or a Timeline's input, or nowhere if
        /// nothing followed. Done when all nodes exist, as the first path can still be at it (a loop).
        /// </summary>
        private void ConnectJoins()
        {
            var joins = new Dictionary<GraphPin, int>();
            foreach (var (pin, index) in _joins) joins.TryAdd(pin, index);

            var targets = new List<(GraphPin Pin, GraphPin Target)>();
            foreach (var (pin, index) in _joins)
            {
                var (at, seen) = (index, new HashSet<int>());
                while (seen.Add(at))
                {
                    if (!GlobalContext.ExecBefore.TryGetValue(at, out var before))
                    {
                        _result.AddProblem($"A wire is missing: it leads into the middle of a node ({pin.ParentNode?.Name} to @{at})", null, true);
                        break;
                    }
                    if (before.LinkedTo.FirstOrDefault() is { } target)
                    {
                        targets.Add((pin, target));
                        break;
                    }
                    if (!joins.TryGetValue(before, out at)) break; // the path ends there
                }
            }
            foreach (var (pin, target) in targets) Connect(pin, target);
        }

        /// <param name="hasRealTypes">False for functions that take any type (array library): their declared types mean nothing.</param>
        public List<GraphPin> ParseArgs(KismetExpression[] parameters, List<PropertyData> properties, bool hasRealTypes = true)
        {
            List<GraphPin> args = [];

            int next = 0;
            foreach (PropertyData property in properties)
            {
                if (!property.IsFunctionParam()) continue;

                // The return value isn't among the arguments. It's usually the last one, but a Blueprint can have an output of that name anywhere.
                int i = property.Flags.HasFlag(EPropertyFlags.ReturnParm) ? parameters.Length : next++;

                GraphPin pin;

                if (property.IsInputParam())
                {
                    pin = ArgToPin(parameters[i], property.Name);
                    if (hasRealTypes) GiveType(pin, property.PinType);
                    
                    // Hide what the editor fills in by itself. Any other "self" is there to be seen, also as the first argument (Get Display Name of self).
                    if (i == 0 && parameters[i] is EX_Self && FilledIn.Any(n => property.Name.Contains(n, StringComparison.OrdinalIgnoreCase)))
                    {
                        pin.HidePin();
                    }
                }
                else
                {
                    pin = new GraphPin(property.Name, EEdGraphPinDirection.EGPD_Output, property.PinType);

                    if (i < parameters.Length && parameters[i] is EX_LocalVariable)
                    {
                        TakeRealType(pin, VarInstrToProperty(parameters[i], GlobalContext));
                        LocalVars.Create(VarInstrToName(parameters[i]), pin);
                    }
                }

                if (property.PinType.IsReference)
                    pin.PinType.IsReference = true;
                
                pin.Property ??= property;

                args.Add(pin);
            }

            return args;
        }

        // Get input parameter pin
        public GraphPin ArgToPin(KismetExpression ex, string newPinName = "")
        {
            if (ParseConstExpr(ex, GlobalContext.Game, out string value, out GraphPinType pinType))
            {
                var constPin = new GraphPin(newPinName, value, EEdGraphPinDirection.EGPD_Input, pinType);
                if (ex is EX_ObjectConst objectConst) constPin.ObjectPath = objectConst.Value?.ResolvedObject?.GetPathName();
                return constPin;
            }

            GraphPin valueVarPin;
            PropertyData? property = null;

            switch (ex)
            {
                case EX_Context:
                case EX_StructMemberContext:
                    {
                        ParseContext(ex, out GraphPin contextPin, out property);
                        
                        string name = ex is EX_StructMemberContext ? StructMemberNameToFriendlyName(property.Name) : property.Name;
                        K2Node_VariableGet getNode = new K2Node_VariableGet(property, name, contextPin, ex);
                        Graph.AddNode(getNode);
                        valueVarPin = getNode.GetFirstOutputParam()!;
                        break;
                    }
                case EX_InterfaceContext exp:
                    return ArgToPin(exp.InterfaceValue, newPinName);
                case EX_CallMath exp:
                    {
                        BPNode funcCall = InstrToNodes(exp)!;
                        Graph.AddNode(funcCall);
                        if (funcCall.OutputParamsCount != 1)
                            throw new DecompilerException($"EX_CallMath is used as function parameter, only 1 out parameter expected, got {funcCall.OutputParamsCount}. Node - {funcCall.Name}");

                        valueVarPin = funcCall.GetFirstOutputParam()!;
                        break;
                    }
                case EX_ArrayGetByRef exp:
                    {
                        GraphPin arrayPin = ArgToPin(exp.ArrayVariable);
                        GraphPin indexPin = ArgToPin(exp.ArrayIndex);
                        K2Node_GetArrayItem node = new K2Node_GetArrayItem(arrayPin, indexPin, exp);
                        Graph.AddNode(node);
                        property = arrayPin.Property;
                        valueVarPin = node.VarPin;
                        break;
                    }
                case EX_SwitchValue exp:
                    {
                        GraphPin indexPin = ArgToPin(exp.IndexTerm);
                        List<GraphPin> cases = [];
                        foreach (FKismetSwitchCase caseExpr in exp.Cases)
                        {
                            var casePin = ArgToPin(caseExpr.CaseIndexValueTerm);
                            string caseValue = casePin.Value;
                            var caseTermPin = ArgToPin(caseExpr.CaseTerm, caseValue);
                            cases.Add(caseTermPin);
                            property ??= caseTermPin.Property;
                        }
                        K2Node_Select selectNode = new K2Node_Select(indexPin, cases, exp);
                        Graph.AddNode(selectNode);
                        valueVarPin = selectNode.GetFirstOutputParam()!;
                        break;
                    }
                case EX_VariableBase exp:
                    PropertyData valueVar = VarInstrToProperty(ex, GlobalContext);

                    if (ex is EX_LocalVariable or EX_LocalOutVariable or EX_InstanceVariable && LocalVars.TryFind(valueVar.Name, out LocalVar? localVar))
                    {
                        if (localVar!.IsDirectValue)
                        {
                            var pin = localVar.ParamPin.Clone();
                            pin.SetName(newPinName);
                            return pin;
                        }

                        valueVarPin = localVar.ParamPin;
                    }
                    else if (valueVar.IsTempVar() && (valueVar.PinType.ContainerType == EPinContainerType.Array || valueVar.PinType.ContainerType == EPinContainerType.Map))
                    {
                        // Temp array or map variable without assignment is possible in select node and maybe somewhere else
                        return new GraphPin(newPinName, "", EEdGraphPinDirection.EGPD_Input, valueVar.PinType, valueVar);
                    }
                    else
                    {
                        // Temp variables should have assigned value before accessing it
                        if (valueVar.IsTempVar())
                            _result.AddProblem($"Temp variable value is not assigned. Var - {valueVar.Name} (instr - {ex.StatementIndex})", null, false);
                        // Instance variable
                        K2Node_VariableGet getNode = new K2Node_VariableGet(valueVar, valueVar.Name, null, exp);
                        Graph.AddNode(getNode);
                        valueVarPin = getNode.VarPin;
                    }
                    property = valueVar;
                    break;
                default:
                    _result.AddProblem($"ArgToPin: unknown instruction of type {ex.GetType()} (instr - {ex.StatementIndex})", null, false);
                    // Fallback
                    return new GraphPin(newPinName, "#ERROR#", EEdGraphPinDirection.EGPD_Input, MakePinType(EngineBPData.PinType.Unknown), property);
            }


            GraphPin Pin = new GraphPin(newPinName, "", EEdGraphPinDirection.EGPD_Input, valueVarPin.PinType, property);
            Connect(valueVarPin, Pin);
            return Pin;
        }

        internal BPNode? InstrToNodes(KismetExpression instr, UObject? targetConst = null, string targetConstPathName = "")
        {
            switch (instr)
            {
                case EX_FinalFunction finalFunc: // also EX_CallMath
                    {
                        var funcOuter = finalFunc.StackNode.ResolvedObject?.Outer;
                        var func = TryFindFunction(() => FindFunctionInAsset(funcOuter?.Load(), funcOuter?.GetPathName() ?? "", finalFunc.StackNode.Name));
                        if (func == null)
                            return UnresolvedCall(finalFunc.StackNode.Name, funcOuter?.GetPathName() ?? "?", finalFunc.Parameters, finalFunc, instr, finalFunc is EX_CallMath, targetConst == null && string.IsNullOrEmpty(targetConstPathName));

                        List<GraphPin> parms = ParseArgs(finalFunc.Parameters, func.Params,
                            func.Outer.Name is not ("/Script/Engine.KismetArrayLibrary" or "/Script/Engine.BlueprintMapLibrary" or "/Script/Engine.BlueprintSetLibrary"));

                        // By name unless it's final, or the parent's version is meant.
                        var call = finalFunc is not EX_CallMath && !func.Flags.HasFlag(EFunctionFlags.FUNC_Final) && !func.Flags.HasFlag(EFunctionFlags.FUNC_Static)
                            ? new K2Node_CallParentFunction(func.Name, func.Outer.Name, parms, instr, func.IsPure)
                            : MakeCall(func.Name, func.Outer.Name, finalFunc, parms, instr, func.IsPure);
                        call.FunctionFlags = func.Flags;
                        call.DeclaringClass = func.Outer.Name;
                        return call;
                    }
                case EX_VirtualFunction virtualFunc:
                    {
                        string funcName = virtualFunc.VirtualFunctionName.ToString();

                        // if not specified then target is self (a path without an object: a class that isn't in the archives)
                        if (targetConst == null && string.IsNullOrEmpty(targetConstPathName))
                        {
                            targetConst = GlobalContext.CurrentAsset.GeneratedClass;
                            targetConstPathName = targetConst!.GetPathName();
                        }

                        FunctionData? func = TryFindFunction(() => FindFunctionInAsset(targetConst, targetConstPathName, funcName));
                        if (func == null)
                            return UnresolvedCall(funcName, PreferFullPath(targetConstPathName, targetConst), virtualFunc.Parameters, virtualFunc, instr, false);

                        List<GraphPin> parms = ParseArgs(virtualFunc.Parameters, func.Params,
                            func.Outer.Name is not ("/Script/Engine.KismetArrayLibrary" or "/Script/Engine.BlueprintMapLibrary" or "/Script/Engine.BlueprintSetLibrary"));

                        return new K2Node_CallFunction(funcName, PreferFullPath(targetConstPathName, targetConst), parms, instr, func.IsPure) { FunctionFlags = func.Flags, DeclaringClass = func.Outer.Name };
                    }
                case EX_CallMulticastDelegate callDelegate:
                    {
                        DelegateData data = GetDelegateInfo(callDelegate.Delegate, null);
                        var func = FindFunctionInAsset(data.SignatureObject, data.SignaturePath, data.SignatureName);
                        List<GraphPin> parms = func != null ? ParseArgs(callDelegate.Parameters, func.Params) : InferArgs(callDelegate.Parameters, null);
                        return new K2Node_CallDelegate(data, parms, instr) { DeclaringClass = data.Owner };
                    }
                case EX_ClearMulticastDelegate clearDelegate:
                    {
                        DelegateData data = GetDelegateInfo(clearDelegate.DelegateToClear, null);
                        return new K2Node_ClearDelegate(data, instr) { DeclaringClass = data.Owner };
                    }
                case EX_AddMulticastDelegate addDelegate:
                    {
                        DelegateData data = GetDelegateInfo(addDelegate.Delegate, addDelegate.DelegateToAdd);
                        return new K2Node_AddDelegate(data, instr) { DeclaringClass = data.Owner };
                    }
                case EX_RemoveMulticastDelegate removeDelegate:
                    {
                        DelegateData data = GetDelegateInfo(removeDelegate.Delegate, removeDelegate.DelegateToAdd);
                        return new K2Node_RemoveDelegate(data, instr) { DeclaringClass = data.Owner };
                    }
                case EX_BindDelegate bindDelegate:
                    {
                        DelegateData data = GetDelegateInfo(bindDelegate.Delegate, null);
                        string eventName = bindDelegate.FunctionName.ToString();

                        // The function can be another object's.
                        if (bindDelegate.ObjectTerm is not EX_Self)
                        {
                            var createNode = new K2Node_CreateDelegate(eventName, ArgToPin(bindDelegate.ObjectTerm, "Object"), instr);
                            Graph.AddNode(createNode);
                            LocalVars.Create(data.Name, createNode.EventPin);
                        }
                        else
                        {
                            LocalVars.Create(data.Name, new GraphPin("", eventName, EEdGraphPinDirection.EGPD_Input, MakePinType(PinType.Delegate)));
                        }
                        return null;
                    }
                case EX_Let let:
                    {
                        return ProcessLetNode(instr, let.Variable, let.Assignment);
                    }
                case EX_LetBase letBase:
                    {
                        return ProcessLetNode(instr, letBase.Variable, letBase.Assignment);
                    }
                case EX_Context context:
                    {
                        GraphPin contextPin = ArgToPin(context.ObjectExpression, "Target");

                        UObject? target = null;
                        string? targetPath = null;
                        if (!contextPin.IsConnected)
                        {
                            if (context.ObjectExpression is EX_ObjectConst objConst)
                            {
                                var constObject = objConst.Value?.ResolvedObject;
                                if (constObject == null)
                                    _result.AddProblem($"A call target (instr - {context.StatementIndex}) is in a package that isn't in the archives; its class is unknown and the call is shown on self", null, false);
                                if (constObject?.Class != null)
                                {
                                    target = constObject.Class.Load();
                                    targetPath = constObject.Class.GetPathName();
                                }
                                // A class import from a package that isn't loaded can come back as a bare name.
                                if ((targetPath == null || !targetPath.StartsWith('/')) && constObject?.GetPathName() is { } objectPath
                                    && objectPath.Contains(".Default__", StringComparison.Ordinal))
                                {
                                    // A placeholder class for the missing import carries only its name; keep it for lookups, use the full path.
                                    // Not in the archives (e.g. another mod's library): its class is named after the CDO.
                                    targetPath = objectPath.Replace(".Default__", ".", StringComparison.Ordinal);
                                }
                            }
                            contextPin.HidePin();
                        }
                        else
                        {
                            if (contextPin.Property is not { IsUnresolved: false })
                            {
                                targetPath = UnknownClass;
                            }
                            else if (contextPin.Property.PropertyClassPackageIndex == null)
                            {
                                target = new UScriptClass(contextPin.Property.PinType.PinSubCategoryObject);
                                targetPath = contextPin.Property.PinType.PinSubCategoryObject;
                            }
                            else
                            {
                                target = contextPin.Property.PropertyClassPackageIndex.Load();
                                targetPath = contextPin.Property.PropertyClassPackageIndex.ResolvedObject.GetPathName();
                            }
                        }

                        if (InstrToNodes(context.ContextExpression, target, targetPath) is not BPNode Node)
                            throw new DecompilerException($"InstrToNodes: ContextExpression was not decompiled to node - {context.ContextExpression.StatementIndex}");

                        Node.NodeInstr = context;

                        // if function has target pin, it overrides from context
                        // if not, create it
                        GraphPin? targetPin = Node.GetFirstInputParam();
                        if (targetPin is { Value: "self" })
                        {
                            Node.SetInputPin(contextPin, 0);
                        }
                        else
                        {
                            Node.AddInputPin(contextPin, 0);
                        }

                        return Node;
                    }
                case EX_SetArray setArray:
                    {
                        PropertyData assignProp = VarInstrToProperty(setArray.AssigningProperty!, GlobalContext);
                        List<GraphPin> elements = [.. setArray.Elements.Select(o => ArgToPin(o))];
                        K2Node_MakeArray node = new K2Node_MakeArray(elements, assignProp.PinType, instr);
                        LocalVars.Create(assignProp.Name, node.GetFirstOutputParam()!);
                        return node;
                    }
                case EX_SetSet setSet:
                    {
                        PropertyData assignProp = VarInstrToProperty(setSet.SetProperty, GlobalContext);
                        List<GraphPin> elements = [.. setSet.Elements.Select(o => ArgToPin(o))];
                        K2Node_MakeSet node = new K2Node_MakeSet(elements, assignProp.PinType, instr);
                        LocalVars.Create(assignProp.Name, node.GetFirstOutputParam()!);
                        return node;
                    }
                case EX_SetMap setMap:
                    {
                        PropertyData assignProp = VarInstrToProperty(setMap.MapProperty, GlobalContext);
                        List<GraphPin> elements = [.. setMap.Elements.Select(o => ArgToPin(o))];
                        K2Node_MakeMap node = new K2Node_MakeMap(elements, assignProp.PinType, instr);
                        LocalVars.Create(assignProp.Name, node.GetFirstOutputParam()!);
                        return node;
                    }
                default:
                    _result.AddProblem($"InstrToNodes: unknown instruction of type {instr.GetType()} (instr - {instr.StatementIndex})", null, false);
                    return new UnknownNode(instr.Token.ToString(), instr);
            }
        }
        
        /// <summary>The object's path, unless it's a bare name and the given path is a full one.</summary>
        private static string PreferFullPath(string? path, UObject? obj)
        {
            var objectPath = obj?.GetPathName();
            if (!string.IsNullOrEmpty(path) && path.StartsWith('/') && (objectPath == null || !objectPath.StartsWith('/'))) return path;
            return objectPath ?? path ?? "?";
        }

        private static bool IsPromotableOperator(string funcName, string outerPath, KismetExpression call) =>
            call is EX_CallMath { Parameters.Length: 2 } &&
            outerPath is "/Script/Engine.KismetMathLibrary" or "/Script/Engine.KismetInputLibrary" or "/Script/Engine.KismetSystemLibrary" or "/Script/Engine.InputDeviceLibrary" &&
            PromotableOperators.Any(o => funcName.Starts($"{o.Key}_"));

        /// <summary>Parameters the editor's nodes hide, by part of their names: the world context, and who owns a gameplay task.</summary>
        private static readonly string[] FilledIn = ["WorldContext", "ContextObject", "OwningAbility", "TaskOwner"];

        internal const string ImplicitCast = "_ImplicitCast";

        /// <summary>What the compiler adds if there are several of a name.</summary>
        [System.Text.RegularExpressions.GeneratedRegex(@"_\d+$")]
        private static partial System.Text.RegularExpressions.Regex VariableNumber();

        /// <summary>The node for a call: an operator, one of the array library's, or an ordinary one.</summary>
        private static BPNode MakeCall(string funcName, string outerPath, KismetExpression call, List<GraphPin> parms, KismetExpression instr, bool pure)
        {
            if (IsPromotableOperator(funcName, outerPath, call)) return new K2Node_PromotableOperator(funcName, parms, instr) { OuterName = outerPath };
            if (outerPath == "/Script/Engine.KismetArrayLibrary" && funcName.Starts("Array_")) return new K2Node_CallArrayFunction(funcName, outerPath, parms, instr, pure);
            return new K2Node_CallFunction(funcName, outerPath, parms, instr, pure);
        }

        private static FunctionData? TryFindFunction(Func<FunctionData?> find)
        {
            try { return find(); }
            catch (DecompilerException) { return null; } // not in the mappings
        }

        /// <summary>
        /// A call whose function isn't in the archives or the mappings (e.g. a library from another mod). Its outputs
        /// are the compiler's <c>CallFunc_{Function}_{Param}</c> temporaries, which give their names and types; inputs keep
        /// their order but not their names; a trailing self is a function library's hidden world context.
        /// </summary>
        private BPNode UnresolvedCall(string funcName, string outerPath, KismetExpression[] parameters, KismetExpression expr, KismetExpression instr, bool pure, bool isOnSelf = false)
        {
            // Once per function, not per call. Without a .jmap it goes for all C++ functions.
            var isExpected = !GlobalContext.Game.Jmap.HasFunctions;
            if (!isExpected && _unresolvedFunctions.Add((outerPath, funcName)))
                _result.AddProblem($"Function {funcName} not found in {(outerPath is null or "" or UnknownClass ? "a class that isn't loaded" : outerPath)}: its pins are inferred from the call (input names unknown)", null, false);

            // Called directly and on self, although this Blueprint has one of that name: the parent's version, with the same parameters.
            var ownClass = GlobalContext.CurrentAsset.GeneratedClass;
            var overriding = isOnSelf && expr is EX_FinalFunction and not EX_CallMath && ownClass != null && outerPath != ownClass.GetPathName()
                ? ownClass.FuncMap.FirstOrDefault(f => f.Key.Text == funcName).Value?.Load() as UFunction : null;
            var names = IsPromotableOperator(funcName, outerPath, expr) ? ["A", "B"]
                : overriding != null ? GetStructProperties(overriding).Where(p => p.IsFunctionParam()).Select(p => p.Name).ToArray()
                : KnownFunctions.ParametersOf((outerPath ?? "").SubstringAfterLast('.'), funcName);
            var args = InferArgs(parameters, $"CallFunc_{funcName}_", names, expr is EX_CallMath);
            var assumed = false;
            if (!GlobalContext.Game.Jmap.HasFunctions) pure = IsPure(funcName, outerPath ?? "", expr, args, out assumed);
            var call = overriding != null ? new K2Node_CallParentFunction(funcName, outerPath ?? "", args, instr, pure) : MakeCall(funcName, outerPath ?? "", expr, args, instr, pure);
            call.IsPurityAssumed = assumed;
            if (expr is EX_FinalFunction && outerPath?.StartsWith('/') == true) call.DeclaringClass = outerPath; // named in the call itself
            _unresolvedCalls.Add(call);
            return call;
        }

        /// <summary>
        /// Whether a call is pure, without the function's flags. Some things only fit one of the two: the compiler leaves out a pure node whose outputs
        /// nobody reads, and repeats one for each node that uses it. Otherwise the engine's most used functions are known, and for the rest the name decides.
        /// </summary>
        private bool IsPure(string funcName, string outerPath, KismetExpression call, List<GraphPin> args, out bool isAssumed)
        {
            isAssumed = false;
            if (_outputs == null)
            {
                _outputs = [];
                foreach (var statement in GlobalContext.CurrentFunction.ScriptBytecode ?? []) CollectOutputs(statement, null);
                foreach (var name in _outputs.Values.SelectMany(o => o)) _outputWrites[name] = _outputWrites.GetValueOrDefault(name) + 1;
                CountMentions(GlobalContext.CurrentFunction.ScriptBytecode);
            }
            // Not a statement of its own but another call's argument.
            if (!_outputs.TryGetValue(call, out var outputs)) return true;
            if (outputs.All(o => _mentions.GetValueOrDefault(o) <= _outputWrites[o])) return false;
            if (_outputWrites[outputs[0]] > 1) return true;

            var pure = KnownFunctions.IsPure(outerPath.SubstringAfterLast('.'), funcName, call is EX_CallMath, out var isCertain);
            isAssumed = !isCertain;
            return pure;
        }

        // Calls that are statements → the variables their outputs are written to; how often each is written, and mentioned at all.
        private Dictionary<KismetExpression, List<string>>? _outputs;
        private readonly Dictionary<string, int> _outputWrites = [], _mentions = [];

        private void CollectOutputs(KismetExpression statement, KismetExpression? result)
        {
            switch (statement)
            {
                case EX_LetBase let: CollectOutputs(let.Assignment, let.Variable); break;
                case EX_Let let: CollectOutputs(let.Assignment, let.Variable); break;
                case EX_Context context: CollectOutputs(context.ContextExpression, result); break;
                case EX_FinalFunction call: Add(call, call.StackNode.Name, call.Parameters); break;
                case EX_VirtualFunction call: Add(call, call.VirtualFunctionName.Text, call.Parameters); break;
            }

            void Add(KismetExpression call, string function, KismetExpression[] parameters)
            {
                var prefix = $"CallFunc_{function}_";
                var outputs = parameters.OfType<EX_VariableBase>().Select(VarInstrToName).Where(o =>
                    o.StartsWith(prefix, StringComparison.Ordinal) && !o.Contains(ImplicitCast) && !o.AsSpan(prefix.Length).StartsWith("ReturnValue")).ToList();
                if (result is EX_VariableBase variable) outputs.Insert(0, VarInstrToName(variable));
                _outputs![call] = outputs;
            }
        }

        private static readonly ConcurrentDictionary<Type, FieldInfo[]> ExpressionFields = [];

        private void CountMentions(object? value)
        {
            switch (value)
            {
                case EX_VariableBase variable:
                    var name = VarInstrToName(variable);
                    _mentions[name] = _mentions.GetValueOrDefault(name) + 1;
                    break;
                case KismetExpression or FKismetSwitchCase or FScriptText:
                    foreach (var field in ExpressionFields.GetOrAdd(value.GetType(), t => [.. t.GetFields().Where(f => !f.FieldType.IsPrimitive && f.FieldType != typeof(string))]))
                        CountMentions(field.GetValue(value));
                    break;
                case Array items:
                    foreach (var item in items) CountMentions(item);
                    break;
            }
        }

        /// <param name="outputPrefix">What the compiler names the temporaries for outputs after; null if there are none.</param>
        /// <param name="names">The parameters' names, if they're known.</param>
        /// <param name="isStatic">A static function's first parameter is its world context if it's set to self.</param>
        internal List<GraphPin> InferArgs(KismetExpression[] parameters, string? outputPrefix, string[]? names = null, bool isStatic = false)
        {
            List<GraphPin> parms = [];
            for (int i = 0; i < parameters.Length; i++)
            {
                var arg = parameters[i];
                var name = names != null && i < names.Length ? names[i] : null;
                var varName = arg is EX_LocalVariable or EX_LocalOutVariable ? VarInstrToName(arg) : "";
                // A return value is never written by a parameter: that's the result of an earlier call of the same function.
                var isOwn = outputPrefix != null && varName.StartsWith(outputPrefix, StringComparison.Ordinal) && !varName.AsSpan(outputPrefix.Length).StartsWith("ReturnValue");
                if (isOwn && varName.IndexOf(ImplicitCast, StringComparison.Ordinal) is > 0 and var cast)
                {
                    name ??= varName[outputPrefix!.Length..cast]; // an input that had to be converted
                }
                else if (isOwn)
                {
                    var local = VarInstrToProperty(arg, GlobalContext);
                    var outName = name ?? VariableNumber().Replace(varName[outputPrefix!.Length..], "");
                    var flags = EPropertyFlags.Parm | EPropertyFlags.OutParm | (outName == "ReturnValue" ? EPropertyFlags.ReturnParm : 0);
                    var outPin = new GraphPin(outName, EEdGraphPinDirection.EGPD_Output, local.PinType) { Property = local.Renamed(outName, flags) };
                    LocalVars.Create(varName, outPin);
                    parms.Add(outPin);
                    continue;
                }

                var worldContext = arg is EX_Self && (i == parameters.Length - 1 && i > 0 || i == 0 && isStatic);
                var inPin = ArgToPin(arg, name ?? (worldContext ? i == 0 ? "WorldContextObject" : "__WorldContext" : $"Param {i + 1}"));
                if (worldContext) inPin.HidePin();
                parms.Add(inPin);
            }

            return parms;
        }

        private FunctionData? FindFunctionInAsset(UObject? obj, string pathName, string funcName)
        {
            if (string.IsNullOrEmpty(funcName)) return null;
            if (obj is UScriptClass || (obj is null && pathName.Starts("/Script/")))
            {
                return GlobalContext.Game.Jmap.GetFunctionData(pathName, funcName);
            }

            if (obj is UClass cl)
            {
                var func = cl.FuncMap.FirstOrDefault(o => o.Key.Text == funcName).Value?.Load() as UFunction;
                if (func is { })
                    return ToFuncData(func, cl);
                if (cl.SuperStruct is null) return null;
                if (FindFunctionInAsset(cl.SuperStruct.Load(), cl.SuperStruct.ResolvedObject.GetPathName(), funcName) is { } f)
                    return f;
                foreach (var fImplementedInterface in cl.Interfaces)
                {
                    var i = fImplementedInterface.Class.Load();
                    if (FindFunctionInAsset(i, i.GetPathName(), funcName) is { } f2)
                        return f2;
                }
            }

            return null;

            FunctionData ToFuncData(UFunction func, UObject outer)
            {
                return new FunctionData(func.Name, func.FunctionFlags)
                {
                    Params = GetStructProperties(func),
                    Outer = new ObjectData(outer)
                };
            }
        }

        private DelegateData GetDelegateInfo(KismetExpression delegateExpr, KismetExpression? delegateToAddExpr)
        {
            GetVarWithTarget(delegateExpr, out PropertyData Delegate, out GraphPin? contextInputPin);
            contextInputPin ??= new GraphPin("Target", "self", EEdGraphPinDirection.EGPD_Input, MakePinType(PinType.Object));

            DelegateData data = new()
            {
                Name = Delegate.Name,
                ContextInputPin = contextInputPin,
                Owner = Delegate.Owner,
                OwnerObject = Delegate.OwnerObject,
                SignatureName = Delegate.DelegateSignatureFunction,
                SignaturePath = Delegate.DelegateSignatureObjectPath,
                SignatureObject = Delegate.DelegateSignatureObject
            };

            if (delegateToAddExpr != null)
            {
                // A pin of its own: the event can come from another node (a parameter), or be bound more than once.
                data.Delegate = ArgToPin(delegateToAddExpr, "Event");
            }

            return data;
        }

        // Get variable or context property and target pin
        private void GetVarWithTarget(KismetExpression ex, out PropertyData property, out GraphPin? contextInputPin)
        {
            if (ex is EX_Context or EX_StructMemberContext)
            {
                ParseContext(ex, out contextInputPin, out property);
            }
            else
            {
                contextInputPin = null;
                property = VarInstrToProperty(ex, GlobalContext);
            }
        }

        // Get context property and target pin
        private void ParseContext(KismetExpression expr, out GraphPin contextPin, out PropertyData property)
        {
            switch (expr)
            {
                case EX_Context context:
                    {
                        if (context.ContextExpression is not EX_VariableBase)
                        {
                            throw new DecompilerException($"ParseContext: ContextExpression isn't variable - {context.StatementIndex}");
                        }
                        contextPin = ArgToPin(context.ObjectExpression, "Target");
                        property = VarInstrToProperty(context.ContextExpression, GlobalContext);
                        return;
                    }
                case EX_StructMemberContext context:
                    {
                        contextPin = ArgToPin(context.StructExpression);
                        property = KismetPointerToProperty(context.Property, GlobalContext);
                        return;
                    }
                default:
                    throw new DecompilerException($"ParseContext: unexpected instruction - {expr.StatementIndex}");
            }
        }

        private BPNode? ProcessLetNode(KismetExpression instr, KismetExpression variable, KismetExpression assignment)
        {
            // Set by reference: what to set is an element of an array, or one of several variables that a Select picks.
            if (variable is EX_ArrayGetByRef or EX_SwitchValue)
            {
                var variablePin = ArgToPin(variable, "Reference");
                var newValue = ArgToPin(assignment, "New value");
                GiveType(newValue, variablePin.PinType);
                return new K2Node_VariableSet(variable is EX_SwitchValue ? null : variablePin.Property, newValue, variablePin, instr);
            }

            GetVarWithTarget(variable, out PropertyData property, out GraphPin? contextInputPin);

            if (IsCallFuncInstr(assignment) || assignment is EX_Context context && IsCallFuncInstr(context.ContextExpression))
            {
                var node = LetFunctionValue(assignment, property);
                node.NodeInstr = instr;
                return node;
            }

            // don't make node for temp primitive cast params, just define its value
            if (assignment is EX_Cast cast)
            {
                var castPin = ArgToPin(cast.Target);
                if (cast.ConversionType is ECastToken.CST_FloatToDouble) GiveType(castPin, MakePinType(PinType.Float));
                else if (cast.ConversionType is ECastToken.CST_DoubleToFloat) GiveType(castPin, MakePinType(PinType.Double));
                LocalVars.Create(property.Name, castPin.LinkedTo.First());
                return null;
            }

            GraphPin valuePin = ArgToPin(assignment, property.Name);
            GiveType(valuePin, property.PinType);

            // don't make node for output params, just define its value
            if (property.IsOutParam())
            {
                LocalVars.SetOut(property.Name, valuePin);
                return null;
            }

            // don't make node for temp params, just define its value
            if (property.IsTempVar())
            {
                GraphPin tempVarPin = LocalVars.Find(property.Name)!.ParamPin;

                LocalVars.Create(property.Name, tempVarPin);
                GraphPin variableIn = new("Variable", true, property.PinType);
                Connect(tempVarPin, variableIn);
                valuePin.SetName("Value");
                return new K2Node_AssignmentStatement(variableIn, valuePin, instr);
            }

            return new K2Node_VariableSet(property, valuePin, contextInputPin, instr);
        }

        private BPNode LetFunctionValue(KismetExpression ex, PropertyData prop)
        {
            BPNode? node = InstrToNodes(ex);
            if (!(node is K2Node_CallFunction or K2Node_PromotableOperator))
                throw new DecompilerException($"Set return value of non-function. Node - {node?.Name} ({ex.StatementIndex})");

            if (node.Output.Find(o => o.PinName == "ReturnValue") is not { } returnValuePin)
            {
                if (_unresolvedCalls.Contains(node))
                {
                    returnValuePin = new GraphPin("ReturnValue", EEdGraphPinDirection.EGPD_Output, prop.PinType)
                        { Property = prop.Renamed("ReturnValue", EPropertyFlags.Parm | EPropertyFlags.OutParm | EPropertyFlags.ReturnParm) };
                    if (node is K2Node_PromotableOperator) returnValuePin.PinFriendlyName = "";
                    else if (node.ShowNameAsBody) returnValuePin.IsNameHidden = true;
                    node.AddOutputPin(returnValuePin);
                    LocalVars.Create(prop.Name, returnValuePin);
                    return node;
                }
                throw new DecompilerException($"LetFunctionValue: failed to find ReturnValue pin for node {node.Name} ({ex.StatementIndex})");
            }

            // ignore int as it can be pointer to object
            if (!prop.IsUnresolved && returnValuePin.PinType.PinCategory != PinType.Int && prop.PinType.PinCategory != PinType.Int && returnValuePin.PinType.PinCategory != prop.PinType.PinCategory)
                throw new DecompilerException($"LetFunctionValue: node {node.Name} return type is {returnValuePin.PinType.PinCategory} but expected is {prop.PinType.PinCategory} ({ex.StatementIndex})");

            TakeRealType(returnValuePin, prop);
            LocalVars.Create(prop.Name, returnValuePin);
            return node;
        }

        /// <summary>
        /// The variable the compiler made for an output has the pin's real type, where the function only declares a general one: the
        /// class picked for Get Component by Class, a data table's row, the element of an array.
        /// </summary>
        private static void TakeRealType(GraphPin output, PropertyData variable)
        {
            if (variable.IsUnresolved || !variable.Name.Starts("CallFunc_") || variable.PinType.PinCategory == PinType.Unknown) return;
            var type = variable.PinType;
            type.IsReference = output.PinType.IsReference;
            output.PinType = type;
        }
    }
}