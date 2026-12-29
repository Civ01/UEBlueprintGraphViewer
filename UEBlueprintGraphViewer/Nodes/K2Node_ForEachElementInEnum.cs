using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.Utils;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>"ForEach EMyEnum": a loop over the entries of an enum.</summary>
    internal class K2Node_ForEachElementInEnum : BPNode
    {
        /// <summary>Object path of the enum.</summary>
        public readonly string EnumPath;

        public K2Node_ForEachElementInEnum(string enumPath, List<GraphPin> parms, KismetExpression? instr) : base($"ForEach {enumPath.SubstringAfterLast('.')}", instr)
        {
            EnumPath = enumPath;
            MakePins(true, false, parms);
        }
    }
}
