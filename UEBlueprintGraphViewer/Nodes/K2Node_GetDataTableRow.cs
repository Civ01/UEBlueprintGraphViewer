using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>Get Data Table Row.</summary>
    internal class K2Node_GetDataTableRow : BPNode
    {
        public K2Node_GetDataTableRow(List<GraphPin> parms, KismetExpression? instr) : base("Get Data Table Row", instr)
        {
            MakePins(true, true, parms);
            ExecOutPin!.PinFriendlyName = "Row Found";
            ExecOutPin.IsNameHidden = false;
        }
    }
}
