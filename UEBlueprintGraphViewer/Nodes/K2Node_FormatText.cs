using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>Format Text: a format and one input per named argument.</summary>
    internal class K2Node_FormatText : BPNode
    {
        public List<string> ArgumentNames;

        public K2Node_FormatText(List<string> argumentNames, List<GraphPin> parms, KismetExpression? instr) : base("Format Text", instr)
        {
            ArgumentNames = argumentNames;
            MakePins(false, false, parms);
        }
    }
}
