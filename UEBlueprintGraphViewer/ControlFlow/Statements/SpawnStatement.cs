using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;
using System.Linq;
using UEBlueprintGraphViewer.Decompiler;
using UEBlueprintGraphViewer.Engine;
using UEBlueprintGraphViewer.Nodes;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;
using static UEBlueprintGraphViewer.Engine.PropertiesUtils;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.ControlFlow.Statements
{
    public class SpawnStatement : ControlFlowStatement
    {
        SpawnNodeType Type;

        string _spawnReturn = "";

        BPNode _spawnNode;
        GraphPin _returnPin;

        public SpawnStatement(SpawnNodeType type, DecompilerContext context) : base(context)
        {
            Type = type;
        }

        // Processing spawn node instructions
        // Structure:
        // Begin spawn function call
        // Some instructions setting exposed on spawn variables mixed with something else
        // Make finish spawn transform (actor only)
        // Finish spawn call (actor only)
        public override void Decompile()
        {
            EX_LetObj spawnInstr = (Context.GetInstr() as EX_LetObj)!;

            // get spawn function parameters
            EX_FinalFunction spawnCall = GetSpawnCall(spawnInstr);
            List<GraphPin> parms;
            if (Context.Jmap.HasFunctions)
            {
                var func = Context.Jmap.GetFunctionData(spawnCall.StackNode.ResolvedObject.Outer.GetPathName(), spawnCall.StackNode.Name);
                parms = Context.Decompiler.ParseArgs(spawnCall.Parameters, func.Params);
            }
            else
            {
                (string name, string library) = spawnCall.GetNameAndOuter();
                parms = Context.Decompiler.InferArgs(spawnCall.Parameters, null, KnownFunctions.ParametersOf(library, name));
                parms.Add(new GraphPin("ReturnValue", false, VarInstrToProperty(spawnInstr.Variable, Context.Global).PinType));
            }

            _returnPin = parms.Last();
            _spawnReturn = VarInstrToName(spawnInstr.Variable);

            Context.BlockIndex++;
            Context.LocalVars.Create(_spawnReturn, _returnPin);

            // add node
            _spawnNode = Type switch
            {
                SpawnNodeType.Actor => new K2Node_SpawnActorFromClass(parms, spawnInstr),
                SpawnNodeType.Obj => new K2Node_GenericCreateObject(parms, spawnInstr),
                SpawnNodeType.Widget => new K2Node_CreateWidget(parms, spawnInstr),
                SpawnNodeType.DragDrop => new K2Node_CreateDragDropOperation(parms, spawnInstr),
                _ => throw new DecompilerException($"Unknown spawn node type {Type}", Context),
            };
            Context.AddNode(_spawnNode);
            Connect(Context.LastPin, _spawnNode.ExecPin);
            Context.LastPin = _spawnNode.ExecOutPin!;
        }

        public bool IsThisObject(string name)
        {
            return _spawnReturn == name;
        }

        private void AddExposedParam(DecompilerContext context, EX_FinalFunction call)
        {
            context.MarkAsParsed();
            _spawnNode.AddInputPin(ExposedOnSpawnSetterToPin(call));
            context.BlockIndex++;
        }

        private void FinishSpawnActor(DecompilerContext context, EX_LetObj letObj)
        {
            context.MarkAsParsed();
            context.LocalVars.Create(VarInstrToName(letObj.Variable), _returnPin);
            context.BlockIndex++;

            // The compiler works out the transform again for this call. In the editor it's only there once.
            if (letObj.Assignment is EX_FinalFunction { Parameters: [_, EX_VariableBase transform, ..] } && context.LocalVars.TryFind(VarInstrToName(transform), out LocalVar? local))
                context.Decompiler.Graph.RemoveUnread(local!.ParamPin.ParentNode);
        }

        private EX_FinalFunction GetSpawnCall(EX_LetObj spawnInstr)
        {
            // UE5 calls all of these directly, UE4 calls the widget library's through its default object.
            return ((spawnInstr.Assignment is EX_Context context ? context.ContextExpression : spawnInstr.Assignment) as EX_FinalFunction)!;
        }

        private GraphPin ExposedOnSpawnSetterToPin(EX_FinalFunction setter)
        {
            KismetExpression[] parms = setter.Parameters;
            string exposedVarName = (parms[1] as EX_NameConst)!.Value.ToString();

            GraphPin pin = Context.Decompiler.ArgToPin(parms[2], exposedVarName);
            // An asset given as a constant doesn't say whether the variable is an object or a class, the function does.
            if (pin.PinType.PinCategory is PinType.Object or PinType.Class && setter.GetNameAndOuter().Item1 == "SetObjectPropertyByName")
                pin.PinType.PinCategory = PinType.Object;
            return pin;
        }
        
        public static bool CheckAndDecompile(KismetExpression expr, DecompilerContext context)
        {
            if (expr is not EX_LetObj letObj) return false;
            var type = GetSpawnNodeType(letObj);
            if (type == SpawnNodeType.None) return false;
            
            SpawnStatement spawnStatement = new SpawnStatement(type, context);
            context.ControlFlow.SpawnNodes.Add(spawnStatement);
            spawnStatement.Decompile();
            return true;
        }

        private static SpawnNodeType GetSpawnNodeType(EX_LetObj expr)
        {
            if (expr.Assignment is EX_CallMath callMath)
            {
                (string name, string outer) = callMath.GetNameAndOuter();
                if (outer == WidgetSpawnFunctionOuter && name == DragDropSpawnFunctionName) return SpawnNodeType.DragDrop;
                if (outer != ActorAndObjectSpawnFunctionOuter) return SpawnNodeType.None;

                return name switch
                {
                    ActorSpawnFunctionName => SpawnNodeType.Actor,
                    ObjectSpawnFunctionName => SpawnNodeType.Obj,
                    _ => SpawnNodeType.None,
                };
            }
            
            if (expr.Assignment is EX_Context context)
            {
                bool isWidgetSpawn = IsFinalFunc(context.ContextExpression, WidgetSpawnFunctionName, WidgetSpawnFunctionOuter);
                if (isWidgetSpawn) return SpawnNodeType.Widget;
                return IsFinalFunc(context.ContextExpression, DragDropSpawnFunctionName, WidgetSpawnFunctionOuter) ? SpawnNodeType.DragDrop : SpawnNodeType.None;
            }

            return SpawnNodeType.None;
        }

        public static bool IsSpawnActorEndFunc(KismetExpression expr, DecompilerContext context)
        {
            if (expr is EX_LetObj letObj && IsCallMathFunc(letObj.Assignment, "FinishSpawningActor", "GameplayStatics"))
            {
                string objectVar = VarInstrToName((letObj.Assignment as EX_CallMath)!.Parameters[0]);
                SpawnStatement? spawn = context.ControlFlow.FindSpawnStatement(objectVar);
                spawn?.FinishSpawnActor(context, letObj);
                return spawn != null;
            }
            return false;
        }

        public static bool IsExposedOnSpawnSetter(KismetExpression expr, DecompilerContext context)
        {
            if (expr is EX_CallMath call &&
                call.Parameters.Length == 3 &&
                call.Parameters[0] is EX_VariableBase)
            {
                (string funcName, string outerName) = call.GetNameAndOuter();
                if (outerName == "KismetSystemLibrary" && IsByNameSetter(funcName))
                {
                    return AddExposedPin(context, call);
                }
            }
            else if (expr is EX_Context con &&
                con.ContextExpression is EX_FinalFunction finalCall &&
                finalCall.Parameters.Length == 3 &&
                finalCall.Parameters[0] is EX_VariableBase)
            {
                (string funcName, string outerName) = finalCall.GetNameAndOuter();
                if ((outerName == "KismetSystemLibrary" && IsByNameSetter(funcName)) || // structs
                    (outerName == "KismetArrayLibrary" && funcName == "SetArrayPropertyByName") ||
                    (outerName == "BlueprintSetLibrary" && funcName == "SetSetPropertyByName") ||
                    (outerName == "BlueprintMapLibrary" && funcName == "SetMapPropertyByName"))
                {
                    return AddExposedPin(context, finalCall);
                }
            }
            return false;
        }

        /// <summary>KismetSystemLibrary's functions that set a variable with Expose on Spawn.</summary>
        internal static bool IsByNameSetter(string function) =>
            function.Starts("Set") && function.Ends("PropertyByName") || function == "SetCollisionProfileNameProperty";

        private static bool AddExposedPin(DecompilerContext context, EX_FinalFunction call)
        {
            string objectVar = VarInstrToName(call.Parameters[0]);
            SpawnStatement? spawn = context.ControlFlow.FindSpawnStatement(objectVar);
            spawn?.AddExposedParam(context, call);
            return spawn != null;
        }
    }
}
