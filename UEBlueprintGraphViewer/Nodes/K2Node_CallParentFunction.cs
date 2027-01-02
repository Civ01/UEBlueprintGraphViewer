using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>"Parent: BeginPlay": the parent class's version of a function this Blueprint overrides.</summary>
    internal class K2Node_CallParentFunction : K2Node_CallFunction
    {
        public K2Node_CallParentFunction(string funcName, string outerName, List<GraphPin> parms, KismetExpression instr, bool isPure) : base(funcName, outerName, parms, instr, isPure)
        {
            Name = $"Parent: {Name}";
        }
    }
}
