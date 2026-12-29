using CUE4Parse.UE4.Kismet;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;
using static UEBlueprintGraphViewer.Engine.Utils;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>"Create Event": a delegate to a function of another object. One to a function of this Blueprint is shown as the bound event's name.</summary>
    public class K2Node_CreateDelegate : BPNode
    {
        public string FunctionName { get; }
        public GraphPin ObjectPin { get; }
        public GraphPin EventPin { get; }

        public K2Node_CreateDelegate(string functionName, GraphPin objectPin, KismetExpression Instr) : base($"Create Event: {functionName}", Instr)
        {
            Pure = true;
            FunctionName = functionName;
            ObjectPin = objectPin;
            EventPin = new GraphPin("Event", EEdGraphPinDirection.EGPD_Output, MakePinType(PinType.Delegate));
            AddInputPin(ObjectPin);
            AddOutputPin(EventPin);
        }
    }
}
