using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.Nodes
{
    internal class K2Node_MakeStruct : BPNode
    {
        /// <summary>Object path of the struct (e.g. /Game/Mods/X/BP_Struct.BP_Struct).</summary>
        public string? StructPath;
        /// <summary>Full member property names, in input pin order (Blueprint structs: "MemberVar_0_&lt;guid&gt;").</summary>
        public List<string> MemberNames = [];

        public K2Node_MakeStruct(string StructName, List<GraphPin> Pins, KismetExpression Instr) : base($"Make {StructName}", Instr)
        {
            MakePins(false, false);

            GraphPin CaseExec = new GraphPin(StructName, Engine.EngineEnums.EEdGraphPinDirection.EGPD_Output, MakePinType(PinType.Struct));
            AddOutputPin(CaseExec);

            foreach (GraphPin pin in Pins)
            {
                AddInputPin(pin);
            }
        }
    }
}
