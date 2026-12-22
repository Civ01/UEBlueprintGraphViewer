using System.Collections.Generic;
using CUE4Parse.UE4.Kismet;

namespace UEBlueprintGraphViewer.Nodes
{
    /// <summary>
    /// Play Montage and the other nodes built on UK2Node_BaseAsyncTask: a factory call that makes a proxy object, with one
    /// exec output per delegate of the proxy and the delegates' parameters as data outputs.
    /// </summary>
    internal class K2Node_AsyncTask : BPNode
    {
        /// <summary>Function that makes the proxy, and the class it belongs to.</summary>
        public string FactoryFunction;
        public string FactoryClass;
        /// <summary>Class of the proxy object (declares the delegates).</summary>
        public string? ProxyClass;
        /// <summary>
        /// Call that starts the proxy: Activate (UBlueprintAsyncActionBase), ReadyForActivation (gameplay tasks such as AI Move
        /// To), or null when the factory starts it (Play Montage).
        /// </summary>
        public string? ActivateFunction;

        public K2Node_AsyncTask(string title, string factoryFunction, string factoryClass, List<GraphPin> parms, KismetExpression? instr) : base(title, instr)
        {
            FactoryFunction = factoryFunction;
            FactoryClass = factoryClass;
            MakePins(true, true, parms);
            ExecOutPin!.IsNameHidden = false;
        }
    }
}
