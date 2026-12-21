using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>"Set members in &lt;Struct&gt;": member assignments on a struct variable, compiled as one EX_Let per member.</summary>
    internal class K2Node_SetFieldsInStruct : BPNode
    {
        /// <summary>Object path of the struct (e.g. /Game/Mods/X/BP_Struct.BP_Struct).</summary>
        public string? StructPath;
        /// <summary>Full member property names, in the order of the member input pins (after StructRef).</summary>
        public List<string> MemberNames = [];
        public readonly GraphPin StructRefPin;

        public K2Node_SetFieldsInStruct(string structName, GraphPin structRef, List<GraphPin> members, GraphPinType structType, KismetExpression instr)
            : base($"Set members in {structName}", instr)
        {
            MakePins(true, true);
            StructRefPin = structRef;
            AddInputPin(structRef);
            foreach (var pin in members) AddInputPin(pin);
            AddOutputPin(new GraphPin("StructOut", Engine.EngineEnums.EEdGraphPinDirection.EGPD_Output, structType));
        }
    }
}
