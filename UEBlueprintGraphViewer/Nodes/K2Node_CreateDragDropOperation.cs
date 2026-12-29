using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>Create Drag and Drop Operation: the class, the object made, and the values set on it.</summary>
    internal class K2Node_CreateDragDropOperation : BPNode
    {
        public K2Node_CreateDragDropOperation(List<GraphPin> parms, KismetExpression instr) : base("", instr)
        {
            MakePins(true, true, parms);
            Name = $"Create {parms[0].Value}";
        }
    }
}
