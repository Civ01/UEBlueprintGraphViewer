using CUE4Parse.UE4.Kismet;
using CUE4Parse.Utils;
using System.Linq;
using UEBlueprintGraphViewer.Engine;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;

namespace UEBlueprintGraphViewer.Nodes
{
    public class K2Node_TemporaryVariable : BPNode
    {
        private GraphPinType Type;
        public string VarName;
        public GraphPin VarPin;

        /// <summary>The comment on the node, which the compiler puts into the name: "Loop Counter" in <c>Temp_int_Loop_Counter_Variable</c>. Empty if none.</summary>
        public string Comment { get; }

        public K2Node_TemporaryVariable(PropertyData prop, KismetExpression? instr) : base($"Local {prop.PinType.PinCategory}{GetNamePostfix(prop.Name)}", instr)
        {
            Pure = true;
            VarName = prop.Name;
            Comment = GetComment(prop.Name);
            Type = prop.PinType;
            MakePins(prop);
        }

        private static string GetComment(string varName)
        {
            string[] parts = varName.SubstringBefore("_Variable").Split('_');
            return parts.Length > 2 ? string.Join(' ', parts[2..]) : "";
        }

        private static string GetNamePostfix(string varName)
        {
            string comment = GetComment(varName);
            return string.IsNullOrEmpty(comment) ? "" : $" ({comment})";
        }

        protected void MakePins(PropertyData prop)
        {
            VarPin = new GraphPin("Variable", EEdGraphPinDirection.EGPD_Output, Type);
            VarPin.Property = prop;
            AddOutputPin(VarPin);
        }
    }
}
