using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>Debug Key: like a key event, but left out of shipping builds (Enhanced Input plugin).</summary>
    internal class K2Node_InputDebugKey : K2Node_InputAction
    {
        public K2Node_InputDebugKey(string funcName, string eventName, List<GraphPin> parms, KismetExpression? instr) : base(funcName, eventName, parms, instr) { }
    }
}
