using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;

namespace UEBlueprintGraphViewer.Nodes
{
    internal class K2Node_ComponentBoundEvent : K2Node_Event
    {
        /// <summary>Binding data, kept for consumers that rebuild the editor node (e.g. clipboard export).</summary>
        public string? ComponentName;
        public string? DelegateName;
        /// <summary>Class path of the component property, when known.</summary>
        public string? ComponentClass;
        /// <summary>Class path that declares the delegate property (e.g. /Script/Engine.PrimitiveComponent).</summary>
        public string? DelegateOwnerClass;
        /// <summary>Signature function name and its outer path (e.g. ComponentBeginOverlapSignature__DelegateSignature, /Script/Engine).</summary>
        public string? SignatureFunction;
        public string? SignatureOuter;

        public K2Node_ComponentBoundEvent(string funcName, string action, List<GraphPin> parms, KismetExpression? instr) : base(funcName, parms,
            instr)
        {
            Name = action;
        }
    }
}
