using System.Collections.Frozen;
using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;
using System.Linq;
using UEBlueprintGraphViewer.Engine;

namespace UEBlueprintGraphViewer.Nodes
{
    internal class K2Node_CallArrayFunction : K2Node_CallFunction
    {
        public K2Node_CallArrayFunction(string funcName, string outerName, List<GraphPin> Parms, KismetExpression Instr, bool isPure) : base(funcName, outerName, Parms, Instr, isPure) { }

        protected override void CheckCustomLook(string funcName, string outerName, List<GraphPin> parms)
        {
            if (outerName is "/Script/Engine.KismetArrayLibrary" &&
                EngineBPData.KismetArrayLibrarySpecialNodes.TryGetValue(funcName, out var op))
                MakeShowNameAsBody(parms, op);

            // HACK: change array getter return type from int to actual array type
            if (funcName is "Array_Get" && parms.FirstOrDefault(o => o.IsOutput) is { } outPin)
                outPin.PinType = parms.FirstOrDefault(o => o.PinName == "TargetArray") is { } array ? Utils.ElementType(array.PinType) : Utils.MakePinType(EngineBPData.PinType.Unknown);
        }
    }
}
