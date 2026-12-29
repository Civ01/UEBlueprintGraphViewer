using CUE4Parse.UE4.Kismet;
using System.Collections.Generic;
using CUE4Parse.Utils;
using UEBlueprintGraphViewer.Decompiler;
using UEBlueprintGraphViewer.Engine;
using UEBlueprintGraphViewer.Nodes;
using static UEBlueprintGraphViewer.Engine.PropertiesUtils;

namespace UEBlueprintGraphViewer.ControlFlow.Statements
{
    public class MakeStructStatement(DecompilerContext context, KismetExpression firstInstr, EX_StructMemberContext structContext)
        : ControlFlowStatement(context)
    {
        private KismetExpression _firstInstr = firstInstr;
        private EX_StructMemberContext _structContext = structContext;

        public override void Decompile()
        {
            PropertyData firstStructVar = VarInstrToProperty(_structContext.StructExpression, Context.Global);
            string structVarName = firstStructVar.Name;
            string structName = firstStructVar.PinType.PinSubCategoryObject.SubstringAfterLast('.');

            List<GraphPin> structMembersPin = [];
            List<string> memberNames = [];

            while (IsThisMakeStructSetter(structVarName, out string propName, out KismetExpression? assignment, out EX_StructMemberContext? member))
            {
                GraphPin memberPin = Context.Decompiler.ArgToPin(assignment!, propName);
                Context.Global.Enums.TellMember(memberPin, assignment!, member!.Property);
                structMembersPin.Add(memberPin);
                memberNames.Add(ToName(member!.Property));
                Context.MarkAsParsed();
                Context.BlockIndex++;
                RunConversions(o => ParseStructSetter(o, out string name, out _, out _, out _) && name == structVarName);
            }

            K2Node_MakeStruct node = new K2Node_MakeStruct(structName, structMembersPin, _firstInstr)
            {
                StructPath = firstStructVar.PinType.PinSubCategoryObject,
                MemberNames = memberNames,
            };
            node.Output[0].PinType = firstStructVar.PinType;
            Context.AddNode(node);
            Context.LocalVars.Create(structVarName, node.GetFirstOutputParam()!);
        }
        
        public static bool CheckAndDecompile(KismetExpression expr, DecompilerContext context)
        {
            if (!ParseStructSetter(expr, out _, out _, out _, out EX_StructMemberContext? structContext)) return false;
            new MakeStructStatement(context, expr, structContext!).Decompile();
            return true;
        }

        private bool IsThisMakeStructSetter(string structVarName, out string propName, out KismetExpression? assignment, out EX_StructMemberContext? member)
        {
            return ParseStructSetter(Context.GetInstr(), out string structName, out propName, out assignment, out member) &&
                structName == structVarName;
        }

        internal static bool ParseStructSetter(KismetExpression ex, out string structVarName, out string propName, out KismetExpression? assignment, out EX_StructMemberContext? structContext)
            => ParseStructMemberAssignment(ex, out structVarName, out propName, out assignment, out structContext) && structVarName.Starts("K2Node_MakeStruct_");

        /// <summary>A "struct.member = value" assignment on a struct variable (Make Struct's temporary or a real variable).</summary>
        internal static bool ParseStructMemberAssignment(KismetExpression ex, out string structVarName, out string propName, out KismetExpression? assignment, out EX_StructMemberContext? structContext)
        {
            structVarName = "";
            propName = "";
            assignment = null;
            structContext = null;
            
            switch (ex)
            {
                case EX_LetBase { Variable: EX_StructMemberContext context1, Assignment: { } assignment1 }:
                    structContext = context1;
                    assignment = assignment1;
                    break;
                case EX_Let { Variable: EX_StructMemberContext context2, Assignment: { } assignment2 }:
                    structContext = context2;
                    assignment = assignment2;
                    break;
                default:
                    return false;
            }

            if (structContext.StructExpression is not EX_VariableBase)
                return false;

            propName = Utils.StructMemberNameToFriendlyName(ToName(structContext.Property));
            structVarName = VarInstrToName(structContext.StructExpression);
            return true;
        }
    }

    /// <summary>
    /// "Set members in Struct": consecutive member assignments on the same struct variable (not Make Struct's temporary)
    /// become one node. A member assigned again starts a new node, as two Set Members on one variable compile back to back.
    /// </summary>
    public class SetFieldsInStructStatement(DecompilerContext context) : ControlFlowStatement(context)
    {
        public override void Decompile()
        {
            var first = Context.GetInstr();
            MakeStructStatement.ParseStructMemberAssignment(first, out string structVarName, out _, out _, out EX_StructMemberContext? firstContext);
            var structVar = VarInstrToProperty(firstContext!.StructExpression, Context.Global);
            var structPath = structVar.PinType.PinSubCategoryObject;
            var structRef = Context.Decompiler.ArgToPin(firstContext.StructExpression, "StructRef");

            List<GraphPin> members = [];
            List<string> memberNames = [];
            while (MakeStructStatement.ParseStructMemberAssignment(Context.GetInstr(), out string name, out string propName, out KismetExpression? assignment, out EX_StructMemberContext? member) &&
                   name == structVarName && !name.Starts("K2Node_MakeStruct_") && !memberNames.Contains(ToName(member!.Property)))
            {
                var memberPin = Context.Decompiler.ArgToPin(assignment!, propName);
                Context.Global.Enums.TellMember(memberPin, assignment!, member.Property);
                members.Add(memberPin);
                memberNames.Add(ToName(member.Property));
                Context.MarkAsParsed();
                Context.BlockIndex++;
                if (Context.BlockIndex >= Context.Block.Instructions.Count) break;
                RunConversions(o => MakeStructStatement.ParseStructMemberAssignment(o, out string next, out _, out _, out var nextMember) && next == structVarName && !memberNames.Contains(ToName(nextMember!.Property)));
            }

            var node = new K2Node_SetFieldsInStruct(structPath.SubstringAfterLast('.'), structRef, members, structVar.PinType, first)
            {
                StructPath = structPath,
                MemberNames = memberNames,
            };
            Context.AddNode(node);
            Utils.Connect(Context.LastPin, node.ExecPin!);
            Context.LastPin = node.ExecOutPin!;
        }

        public static bool CheckAndDecompile(KismetExpression expr, DecompilerContext context)
        {
            if (!MakeStructStatement.ParseStructMemberAssignment(expr, out string structVarName, out _, out _, out _) ||
                structVarName.Starts("K2Node_MakeStruct_"))
                return false;
            new SetFieldsInStructStatement(context).Decompile();
            return true;
        }
    }
}
