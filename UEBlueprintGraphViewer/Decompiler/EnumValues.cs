using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.Utils;
using UEBlueprintGraphViewer.Assets;
using UEBlueprintGraphViewer.Engine;
using UEBlueprintGraphViewer.Nodes;
using static UEBlueprintGraphViewer.Engine.EngineBPData;
using static UEBlueprintGraphViewer.Engine.EngineEnums;

namespace UEBlueprintGraphViewer.Decompiler;

/// <summary>
/// Names for enum values: bytecode has only their number, on a pin that doesn't say which enum. Done last, as everything that compares
/// values goes by the number. C++ enums are in the mappings, Blueprint ones are assets.
/// </summary>
public class EnumValues(Asset? asset, GameSettings game)
{
    private readonly Dictionary<string, EnumData?> _enums = [];

    public EnumData? Find(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == None) return null;
        if (_enums.TryGetValue(path, out var known)) return known;
        return _enums[path] = game.Jmap.TryFindEnum(path) ?? Load(path);
    }

    public void Apply(IEnumerable<BPNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is K2Node_Select select) NameCases(select);
            if (IsByteComparison(node)) TypeComparison(node);
        }

        foreach (var node in nodes)
        foreach (var pin in node.Input)
        {
            if (pin.LinkedTo.Count > 0 || !IsEnumLike(pin.PinType) || !long.TryParse(pin.Value, out var number)) continue;
            var path = EnumOf(pin.PinType) ?? EnumOf(pin.Property?.PinType) ?? EnumOf(Declared(node, pin));
            if (path == null) continue;

            pin.PinType.PinSubCategoryObject = path;
            if (Find(path) is not { } data || data.EntryOf(number) is not { } entry) continue;
            pin.StoredValue = entry.SubstringAfterLast(':');
            pin.Value = data.DisplayName(entry);
        }

        // What a Select gives is of the same enum in every case.
        foreach (var select in nodes.OfType<K2Node_Select>())
            if (select.Cases.Select(o => EnumOf(o.PinType)).FirstOrDefault(o => o != null) is { } path)
                foreach (var pin in select.Cases.Append(select.GetFirstOutputParam()!).Where(o => IsEnumLike(o.PinType)))
                    pin.PinType.PinSubCategoryObject = path;
    }

    /// <summary>"Equal (Enum)" compiles to a comparison of bytes: it is one if everything wired to it is of the same enum.</summary>
    private static void TypeComparison(BPNode node)
    {
        var wired = node.Input.SelectMany(o => o.LinkedTo).Select(o => EnumOf(o.PinType)).Distinct().ToList();
        if (wired is not [{ } path]) return;
        foreach (var pin in node.Input.Where(o => IsEnumLike(o.PinType))) pin.PinType.PinSubCategoryObject = path;
    }

    /// <summary>A Select over an enum has a pin per entry, called like it.</summary>
    private void NameCases(K2Node_Select select)
    {
        var index = select.IndexPin;
        if ((EnumOf(index.PinType) ?? index.LinkedTo.Select(o => EnumOf(o.PinType)).FirstOrDefault()) is not { } path || Find(path) is not { } data) return;
        var entries = select.Cases.Select(o => long.TryParse(o.PinName, out var number) ? data.EntryOf(number) : null).ToList();
        if (entries.Contains(null) || entries.Distinct().Count() < entries.Count) return;

        index.PinType.PinSubCategoryObject = path;
        foreach (var (pin, entry) in select.Cases.Zip(entries))
        {
            pin.SetName(entry!);
            pin.PinFriendlyName = data.DisplayName(entry!);
        }
    }

    private static bool IsByteComparison(BPNode node) => (node switch
    {
        K2Node_PromotableOperator op => op.FunctionName,
        K2Node_CallFunction call => call.FunctionName,
        _ => null,
    }) is "EqualEqual_ByteByte" or "NotEqual_ByteByte";

    /// <summary>Notes which struct member a number is for, as only that says which enum it's of.</summary>
    public void TellMember(GraphPin pin, KismetExpression value, FKismetPropertyPointer member)
    {
        if (value is not (EX_ByteConst or EX_IntConstByte) || pin.Property != null) return;
        try { pin.Property = PropertiesUtils.KismetPointerToPropertyUnknownType(member, game); }
        catch (Exception) { } // not in the mappings: stays a number
    }

    /// <summary>The type a value has to have where its own pin doesn't tell.</summary>
    private static GraphPinType? Declared(BPNode node, GraphPin pin) => node switch
    {
        K2Node_VariableSet set when pin == set.ValuePin => set.Property?.PinType,
        K2Node_MakeArray or K2Node_MakeSet => ElementType(node.Output.FirstOrDefault()?.PinType),
        _ => null,
    };

    private static GraphPinType? ElementType(GraphPinType? container)
    {
        if (container is not { } type) return null;
        type.ContainerType = EPinContainerType.None;
        return type;
    }

    private static bool IsEnumLike(GraphPinType type) => type is { PinCategory: PinType.Byte or PinType.Enum, ContainerType: EPinContainerType.None };

    private static string? EnumOf(GraphPinType? type) =>
        type is { } t && IsEnumLike(t) && !string.IsNullOrEmpty(t.PinSubCategoryObject) && t.PinSubCategoryObject != None ? t.PinSubCategoryObject : null;

    private EnumData? Load(string path)
    {
        if (path.StartsWith("/Script/", StringComparison.Ordinal) || asset?.GeneratedClass?.Owner?.Provider is not { } provider) return null;
        try
        {
            if (!provider.TryLoadPackageObject<UUserDefinedEnum>(path, out var type)) return null;
            var data = new EnumData(path);
            foreach (var (name, value) in type.Names) data.Elements.TryAdd(name.Text, value);
            if (type.GetOrDefault<UScriptMap>("DisplayNameMap") is { } map)
                foreach (var (key, value) in map.Properties)
                    if (key.GenericValue is FName entry && value?.GenericValue is FText { Text.Length: > 0 } text) data.DisplayNames[entry.Text] = text.Text;
            return data;
        }
        catch (Exception)
        {
            return null; // the number is shown
        }
    }
}
