using System;
using CUE4Parse.UE4.Kismet;
using UEBlueprintGraphViewer.Decompiler;

namespace UEBlueprintGraphViewer.ControlFlow
{
    public abstract class ControlFlowStatement
    {
        protected DecompilerContext Context;

        protected ControlFlowStatement(DecompilerContext context)
        {
            Context = context;
        }

        public abstract void Decompile();

        /// <summary>UE5 converts a float to a double (or back) right before the assignment it's for. Those in front of one that belongs to this node are done here, so that they don't split it.</summary>
        protected void RunConversions(Predicate<KismetExpression> belongs)
        {
            var instructions = Context.Block.Instructions;
            var count = 0;
            while (Context.BlockIndex + count < instructions.Count && instructions[Context.BlockIndex + count] is EX_Let { Assignment: EX_Cast } or EX_LetBase { Assignment: EX_Cast }) count++;
            if (count == 0 || Context.BlockIndex + count >= instructions.Count || !belongs(instructions[Context.BlockIndex + count])) return;

            for (; count > 0; count--)
            {
                Context.MarkAsParsed();
                if (Context.Decompiler.InstrToNodes(Context.GetInstr()) is { } node) Context.AddNode(node);
                Context.BlockIndex++;
            }
        }
    }
}
