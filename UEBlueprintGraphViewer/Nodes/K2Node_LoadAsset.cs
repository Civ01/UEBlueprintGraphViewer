using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>Async Load Asset / Async Load Class Asset.</summary>
    internal class K2Node_LoadAsset : BPNode
    {
        public bool IsClass;

        public K2Node_LoadAsset(bool isClass, List<GraphPin> parms, KismetExpression? instr) : base(isClass ? "Async Load Class Asset" : "Async Load Asset", instr)
        {
            IsClass = isClass;
            MakePins(true, true, parms);
            ExecOutPin!.IsNameHidden = false;
        }
    }
}
