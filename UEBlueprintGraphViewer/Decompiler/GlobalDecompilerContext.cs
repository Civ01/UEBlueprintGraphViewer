using CUE4Parse.UE4.Objects.UObject;
using System.Collections.Generic;
using UEBlueprintGraphViewer.Assets;
using UEBlueprintGraphViewer.Engine;
using UEBlueprintGraphViewer.Nodes;

namespace UEBlueprintGraphViewer.Decompiler
{
    public class GlobalDecompilerContext
    {
        public readonly Asset CurrentAsset;
        public readonly GameSettings Game;
        public readonly bool IsUbergraph;
        public readonly UFunction FunctionToDecompile;
        public readonly UFunction CurrentFunction;
        public readonly List<PropertyData> FunctionLocals = [];

        public readonly List<int> ParsedInstructions = [];
        public readonly HashSet<int> ParsedInstructionsCanVisitAgain = [];
        /// <summary>The exec pin that led to an instruction when it was parsed. A path that gets there later goes wherever that pin goes.</summary>
        public readonly Dictionary<int, GraphPin> ExecBefore = [];
        
        /// <summary>Variables (owner, name) whose class isn't in the archives or the mappings.</summary>
        public readonly HashSet<(string Owner, string Name)> UnresolvedVariables = [];

        public readonly EnumValues Enums;

        public bool IsParsingMacros = true;
        public bool IsClearingTempVars = true;

        public GlobalDecompilerContext(Asset asset, GameSettings game, UFunction function)
        {
            CurrentAsset = asset;
            Game = game;
            Enums = new EnumValues(asset, game);
            IsUbergraph = asset.IsEvent(function);
            FunctionToDecompile = function;
            CurrentFunction = IsUbergraph ? CurrentAsset.UbergraphFunction! : FunctionToDecompile;
        }

        public bool CanVisitThisInstruction(int statementIndex)
        {
            return !ParsedInstructions.Contains(statementIndex) || ParsedInstructionsCanVisitAgain.Contains(statementIndex);
        }

        public void MarkAsParsed(int index, GraphPin? execBefore = null)
        {
            if (execBefore != null) ExecBefore.TryAdd(index, execBefore);
            if (!ParsedInstructions.Contains(index))
                ParsedInstructions.Add(index);
        }

        public void MarkAsParsedAndCanVisitAgain(int index, GraphPin? execBefore = null)
        {
            MarkAsParsed(index, execBefore);
            ParsedInstructionsCanVisitAgain.Add(index);
        }
    }
}
