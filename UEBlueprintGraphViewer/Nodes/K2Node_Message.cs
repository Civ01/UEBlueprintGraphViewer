using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.Utils;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>A call of an interface's function on any object: does nothing if the object doesn't implement the interface.</summary>
    internal class K2Node_Message : K2Node_CallFunction
    {
        public K2Node_Message(string function, string interfacePath, List<GraphPin> parms, KismetExpression? instr) : base(function, interfacePath, parms, instr!, false)
        {
            Name = $"{function} (Message: {interfacePath.SubstringAfterLast('.')})";
        }
    }
}
