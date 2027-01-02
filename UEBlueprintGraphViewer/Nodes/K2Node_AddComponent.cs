using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.Utils;
using static UEBlueprintGraphViewer.Engine.EngineBPData;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>
    /// "Add Arrow Component": the one with a template in the Blueprint (UK2Node_AddComponent), or Add Component by Class (UK2Node_AddComponentByClass).
    /// Blueprints can't call the functions behind them in another way.
    /// </summary>
    internal class K2Node_AddComponent : K2Node_CallFunction
    {
        public const string Template = "AddComponent", ByClass = "AddComponentByClass";

        /// <summary>Full path of the component's class, null if only known at runtime.</summary>
        public string? ComponentClass { get; }

        /// <summary>The pins of the component's variables with Expose on Spawn, which can have any name.</summary>
        public IReadOnlyList<GraphPin> Exposed { get; }

        public K2Node_AddComponent(K2Node_CallFunction call, List<GraphPin> parms, IReadOnlyList<GraphPin> exposed) : base(call.FunctionName, call.OuterName, parms, call.NodeInstr, false)
        {
            Exposed = exposed;
            FunctionFlags = call.FunctionFlags;
            DeclaringClass = call.DeclaringClass;
            var type = parms.Find(p => p.IsOutput && p.PinType.PinCategory == PinType.Object)?.PinType.PinSubCategoryObject;
            if (type is { Length: > 0 } && type.Contains('.') && type != "/Script/Engine.ActorComponent") ComponentClass = type;
            Name = ComponentClass != null ? $"Add {ComponentClass.SubstringAfterLast('.')}" : call.FunctionName == ByClass ? "Add Component by Class" : "Add Component";
        }
    }
}
