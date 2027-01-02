using System.Collections.Generic;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>The dot between an object or class and a soft reference to it.</summary>
    internal class K2Node_ConvertAsset : K2Node_CallFunction
    {
        /// <summary>What the editor calls it in its menu and hover text.</summary>
        public string Title => FunctionName.StartsWith("Conv_Soft", System.StringComparison.Ordinal) ? "Resolve Soft Reference" : "Make Soft Reference";

        public K2Node_ConvertAsset(K2Node_CallFunction call, GraphPin input, GraphPin output) : base(call.FunctionName, call.OuterName, new List<GraphPin> { input, output }, call.NodeInstr, true)
        {
            FunctionFlags = call.FunctionFlags;
            DeclaringClass = call.DeclaringClass;
        }
    }
}
