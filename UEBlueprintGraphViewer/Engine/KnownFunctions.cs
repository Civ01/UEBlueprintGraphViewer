using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace UEBlueprintGraphViewer.Engine;

/// <summary>
/// What's known about engine functions without a .jmap, which has all of this for every function: the parameter names of the few that macros
/// and nodes made of several calls are recognized by, and which ones are pure. Read from .jmaps of UE 4.27, 5.3, 5.6 and 5.8.
/// </summary>
public static partial class KnownFunctions
{
    // In the order of the parameters, the return value left out.
    private static readonly FrozenDictionary<string, string[]> Parameters = new Dictionary<string, string[]>
    {
        ["Actor.AddComponent"] = ["TemplateName", "bManualAttachment", "RelativeTransform", "ComponentTemplateContext", "bDeferredFinish"],
        ["Actor.AddComponentByClass"] = ["Class", "bManualAttachment", "RelativeTransform", "bDeferredFinish"],
        ["Actor.FinishAddComponent"] = ["Component", "bManualAttachment", "RelativeTransform"],
        ["GameplayStatics.BeginDeferredActorSpawnFromClass"] = ["WorldContextObject", "ActorClass", "SpawnTransform", "CollisionHandlingOverride", "Owner", "TransformScaleMethod"],
        ["GameplayStatics.SpawnObject"] = ["ObjectClass", "Outer"],
        ["WidgetBlueprintLibrary.Create"] = ["WorldContextObject", "WidgetType", "OwningPlayer"],
        ["DataTableFunctionLibrary.GetDataTableRowFromName"] = ["Table", "RowName", "OutRow"],
        ["KismetArrayLibrary.Array_Get"] = ["TargetArray", "Index", "Item"],
        ["KismetArrayLibrary.Array_Length"] = ["TargetArray"],
        ["KismetMathLibrary.Conv_ByteToInt"] = ["InByte"],
        ["KismetMathLibrary.Conv_IntToByte"] = ["inInt"],
        ["KismetMathLibrary.BooleanAND"] = ["A", "B"],
        ["KismetMathLibrary.BooleanOR"] = ["A", "B"],
        ["KismetMathLibrary.Max"] = ["A", "B"],
        ["KismetMathLibrary.Not_PreBool"] = ["A"],
        ["KismetNodeHelperLibrary.GetEnumeratorValueFromIndex"] = ["Enum", "EnumeratorIndex"],
        ["KismetNodeHelperLibrary.GetEnumeratorName"] = ["Enum", "EnumeratorValue"],
        ["KismetNodeHelperLibrary.GetEnumeratorUserFriendlyName"] = ["Enum", "EnumeratorValue"],
        ["KismetNodeHelperLibrary.GetValidValue"] = ["Enum", "EnumeratorValue"],
        ["KismetSystemLibrary.IsValid"] = ["Object"],
        ["KismetSystemLibrary.LoadAsset"] = ["WorldContextObject", "Asset", "OnLoaded", "LatentInfo"],
        ["KismetSystemLibrary.LoadAssetClass"] = ["WorldContextObject", "AssetClass", "OnLoaded", "LatentInfo"],
        ["KismetSystemLibrary.MakeLiteralInt"] = ["Value"],
        ["KismetTextLibrary.Format"] = ["InPattern", "InArgs"],
        ["WidgetAnimationPlayCallbackProxy.CreatePlayAnimationProxyObject"] = ["Result", "Widget", "InAnimation", "StartAtTime", "NumLoopsToPlay", "PlayMode", "PlaybackSpeed"],
        ["WidgetAnimationPlayCallbackProxy.CreatePlayAnimationTimeRangeProxyObject"] = ["Result", "Widget", "InAnimation", "StartAtTime", "EndAtTime", "NumLoopsToPlay", "PlayMode", "PlaybackSpeed"],
        ["WidgetAnimationPlayCallbackProxy.NewPlayAnimationProxyObject"] = ["Result", "Widget", "InAnimation", "StartAtTime", "NumLoopsToPlay", "PlayMode", "PlaybackSpeed"],
        ["WidgetAnimationPlayCallbackProxy.NewPlayAnimationTimeRangeProxyObject"] = ["Result", "Widget", "InAnimation", "StartAtTime", "EndAtTime", "NumLoopsToPlay", "PlayMode", "PlaybackSpeed"],
    }.ToFrozenDictionary();

    /// <param name="library">Name of the class, without its path.</param>
    public static string[]? ParametersOf(string library, string function) => Parameters.GetValueOrDefault($"{library}.{function}");

    /// <summary>
    /// Whether a function with outputs is pure. For the engine's most used classes that's certain. For the rest the name decides: pure unless it starts
    /// with something to do. That's right for 99% of the calls in three games.
    /// </summary>
    public static bool IsPure(string library, string function, bool isStatic, out bool isCertain)
    {
        var name = $"{library}.{function}";
        isCertain = Listed.Contains(library);
        if (Pure.Contains(name)) return true;
        if (Impure.Contains(name) || isStatic && AsyncClass().IsMatch(library)) return false;
        if (isCertain) return PureLibraries.Contains(library) || !IsAction(function);
        // Called on a child class of one of these, maybe.
        if (!isStatic && Pure.Any(o => o.EndsWith("." + function, StringComparison.Ordinal))) return true;
        if (!isStatic && Impure.Any(o => o.EndsWith("." + function, StringComparison.Ordinal))) return false;
        return !IsAction(function);
    }

    private static bool IsAction(string function) => Actions.Contains(FirstWord().Match(function).Groups[1].Value) || function.Contains("OrCreate");

    // Their static functions start something: AITask_MoveTo, PlayMontageCallbackProxy, AsyncActionLoadPrimaryAsset.
    [GeneratedRegex("Task|Proxy|Async")]
    private static partial Regex AsyncClass();

    [GeneratedRegex("^(?:(?:K2|BP|Blueprint)_)?([A-Z][a-z0-9]*)")]
    private static partial Regex FirstWord();

    private static readonly FrozenSet<string> Actions = new[]
    {
        "Abort", "Accept", "Accumulate", "Acquire", "Activate", "Add", "Advance", "Allocate", "Append", "Apply", "Approve", "Assign", "Async", "Attach", "Attempt", "Auto",
        "Batch", "Begin", "Bind", "Block", "Build", "Cache", "Cancel", "Check", "Claim", "Cleanup", "Clear", "Clone", "Close", "Collapse", "Commit", "Compute", "Configure",
        "Connect", "Consume", "Copy", "Create", "Deactivate", "Deallocate", "Decrypt", "Delete", "Deselect", "Destroy", "Detach", "Disable", "Disconnect", "Dismember",
        "Dispatch", "Download", "Draw", "Drop", "Duplicate", "Edit", "Empty", "Enable", "Encrypt", "End", "Enqueue", "Enumerate", "Eval", "Execute", "Exit", "Extend", "Extract",
        "Fetch", "Fill", "Finalize", "Finish", "Flush", "Force", "Gather", "Generate", "Give", "Handle", "Import", "Init", "Initialize", "Insert", "Install", "Invalidate",
        "Invite", "Invoke", "Join", "Jump", "Kick", "Launch", "Leave", "Link", "Listen", "Load", "Login", "Logout", "Mark", "Merge", "Mount", "Move", "Mute", "Open", "Override",
        "Paste", "Pause", "Perform", "Pickup", "Ping", "Play", "Predict", "Prepare", "Press", "Process", "Promote", "Push", "Put", "Query", "Queue", "Quit", "Read", "Record",
        "Redeem", "Refresh", "Regenerate", "Register", "Reject", "Release", "Remove", "Rename", "Render", "Reopen", "Reorder", "Repeat", "Replace", "Request", "Reset", "Resize",
        "Restore", "Resume", "Retry", "Revert", "Revoke", "Rewind", "Run", "Save", "Schedule", "Scrub", "Seek", "Send", "Set", "Setup", "Show", "Sort", "Spawn", "Split", "Start",
        "Stop", "Submit", "Subscribe", "Suggest", "Swap", "Switch", "Sync", "Take", "Teleport", "Toggle", "Trace", "Trigger", "Try", "Unbind", "Unblock", "Unload", "Unmute",
        "Unregister", "Unset", "Unsubscribe", "Unwatch", "Update", "Use", "Validate", "Visualize", "Wait", "Watch", "Write",
    }.ToFrozenSet();

    private static readonly FrozenSet<string> PureLibraries = new[]
    {
        "KismetMathLibrary", "KismetStringLibrary", "KismetTextLibrary", "KismetInputLibrary", "BlueprintPathsLibrary", "BlueprintSpringMathLibrary", "SlateBlueprintLibrary",
        "KismetGuidLibrary", "BlueprintGameplayTagLibrary", "KismetNodeHelperLibrary",
    }.ToFrozenSet();

    // With PureLibraries, the classes whose exceptions below are complete.
    private static readonly FrozenSet<string> Listed = new[]
    {
        "KismetArrayLibrary", "BlueprintMapLibrary", "BlueprintSetLibrary", "KismetSystemLibrary", "GameplayStatics", "WidgetBlueprintLibrary", "WidgetLayoutLibrary",
        "DataTableFunctionLibrary", "KismetMaterialLibrary", "SplineComponent", "AnimInstance", "Actor", "PrimitiveComponent", "MaterialInstanceDynamic", "PlayerController",
        "SkeletalMeshComponent", "NavigationSystemV1",
    }.Concat(PureLibraries).ToFrozenSet();

    // Named like something to do.
    private static readonly FrozenSet<string> Pure = new[]
    {
        "AnimInstance.QueryAndMarkTransitionEvent", "AnimInstance.QueryTransitionEvent", "AnimInstance.TryGetPawnOwner",
        "BlueprintSetLibrary.Set_Contains", "BlueprintSetLibrary.Set_GetItemByIndex", "BlueprintSetLibrary.Set_GetLastIndex", "BlueprintSetLibrary.Set_IsEmpty",
        "BlueprintSetLibrary.Set_IsNotEmpty", "BlueprintSetLibrary.Set_Length",
        "SplineComponent.SetFloatPropertyAtSplineInputKey",
        "WidgetBlueprintLibrary.ClearUserFocus", "WidgetBlueprintLibrary.EndDragDrop", "WidgetBlueprintLibrary.ReleaseJoystickCapture",
        "WidgetBlueprintLibrary.ReleaseMouseCapture", "WidgetBlueprintLibrary.SetMousePosition", "WidgetBlueprintLibrary.SetUserFocus",
    }.ToFrozenSet();

    // Not named like something to do, or in a library of pure ones.
    private static readonly FrozenSet<string> Impure = new[]
    {
        "Actor.GetPhysicsReplicationMode", "Actor.GetTickableWhenPaused", "Actor.MakeMIDForMaterial",
        "AnimInstance.Montage_Play", "AnimInstance.Montage_PlayWithBlendIn", "AnimInstance.Montage_PlayWithBlendSettings",
        "BlueprintMapLibrary.Map_Keys", "BlueprintMapLibrary.Map_Remove", "BlueprintMapLibrary.Map_Values",
        "DataTableFunctionLibrary.CurveTableToJson", "DataTableFunctionLibrary.DoesDataTableRowExist", "DataTableFunctionLibrary.EvaluateCurveTableRow",
        "DataTableFunctionLibrary.GetCurveTableKeys", "DataTableFunctionLibrary.GetCurveTableRowNames", "DataTableFunctionLibrary.GetDataTableColumnAsString",
        "DataTableFunctionLibrary.GetDataTableColumnExportNames", "DataTableFunctionLibrary.GetDataTableColumnNameFromExportName",
        "DataTableFunctionLibrary.GetDataTableColumnNames", "DataTableFunctionLibrary.GetDataTableRowFromName", "DataTableFunctionLibrary.GetDataTableRowNames",
        "DataTableFunctionLibrary.JsonToCurveTable",
        "GameplayStatics.AreAnyListenersWithinRange", "GameplayStatics.BlueprintSuggestProjectileVelocity", "GameplayStatics.DoesSaveGameExist",
        "GameplayStatics.GetActiveSpatialPluginName", "GameplayStatics.GetActorArrayAverageLocation", "GameplayStatics.GetActorArrayBounds", "GameplayStatics.GetActorOfClass",
        "GameplayStatics.GetAllActorsOfClass", "GameplayStatics.GetAllActorsOfClassWithTag", "GameplayStatics.GetAllActorsWithInterface", "GameplayStatics.GetAllActorsWithTag",
        "GameplayStatics.GetAvailableSpatialPluginNames", "GameplayStatics.GetClosestListenerLocation", "GameplayStatics.GetCurrentLevelName",
        "GameplayStatics.GetCurrentReverbEffect", "GameplayStatics.GetEnableWorldRendering", "GameplayStatics.GetMaxAudioChannelCount",
        "GameplayStatics.GrassOverlappingSphereCount",
        "KismetArrayLibrary.Array_Add", "KismetArrayLibrary.Array_AddUnique", "KismetArrayLibrary.Array_RemoveItem", "KismetArrayLibrary.FilterArray",
        "KismetMaterialLibrary.GetScalarParameterValue", "KismetMaterialLibrary.GetVectorParameterValue",
        "KismetMathLibrary.FloatSpringInterp", "KismetMathLibrary.MinAreaRectangle", "KismetMathLibrary.MinimumAreaRectangle", "KismetMathLibrary.QuaternionSpringInterp",
        "KismetMathLibrary.VectorSpringInterp",
        "KismetNodeHelperLibrary.BitIsMarked", "KismetNodeHelperLibrary.ClearAllBits", "KismetNodeHelperLibrary.ClearBit", "KismetNodeHelperLibrary.GetFirstUnmarkedBit",
        "KismetNodeHelperLibrary.GetRandomUnmarkedBit", "KismetNodeHelperLibrary.GetUnmarkedBit", "KismetNodeHelperLibrary.HasMarkedBit",
        "KismetNodeHelperLibrary.HasUnmarkedBit", "KismetNodeHelperLibrary.MarkBit",
        "KismetStringLibrary.ReplaceInline",
        "KismetSystemLibrary.BoxOverlapActors", "KismetSystemLibrary.BoxOverlapActorsWithOrientation", "KismetSystemLibrary.BoxOverlapComponents",
        "KismetSystemLibrary.BoxOverlapComponentsWithOrientation", "KismetSystemLibrary.BoxTraceMulti", "KismetSystemLibrary.BoxTraceMultiByProfile",
        "KismetSystemLibrary.BoxTraceMultiForObjects", "KismetSystemLibrary.BoxTraceSingle", "KismetSystemLibrary.BoxTraceSingleByProfile",
        "KismetSystemLibrary.BoxTraceSingleForObjects", "KismetSystemLibrary.CanLaunchURL", "KismetSystemLibrary.CapsuleOverlapActors",
        "KismetSystemLibrary.CapsuleOverlapActorsWithOrientation", "KismetSystemLibrary.CapsuleOverlapComponents", "KismetSystemLibrary.CapsuleOverlapComponentsWithOrientation",
        "KismetSystemLibrary.CapsuleTraceMulti", "KismetSystemLibrary.CapsuleTraceMultiByProfile", "KismetSystemLibrary.CapsuleTraceMultiForObjects",
        "KismetSystemLibrary.CapsuleTraceSingle", "KismetSystemLibrary.CapsuleTraceSingleByProfile", "KismetSystemLibrary.CapsuleTraceSingleForObjects",
        "KismetSystemLibrary.ComponentOverlapActors", "KismetSystemLibrary.ComponentOverlapComponents", "KismetSystemLibrary.GetActorListFromComponentList",
        "KismetSystemLibrary.GetCommandLine", "KismetSystemLibrary.GetConsoleVariableBoolValue", "KismetSystemLibrary.GetConsoleVariableFloatValue",
        "KismetSystemLibrary.GetConsoleVariableIntValue", "KismetSystemLibrary.GetConsoleVariableStringValue", "KismetSystemLibrary.GetConvenientWindowedResolutions",
        "KismetSystemLibrary.GetCurrentBundleState", "KismetSystemLibrary.GetLocalCurrencyCode", "KismetSystemLibrary.GetLocalCurrencySymbol",
        "KismetSystemLibrary.GetPreferredLanguages", "KismetSystemLibrary.GetPrimaryAssetIdList", "KismetSystemLibrary.GetPrimaryAssetsWithBundleState",
        "KismetSystemLibrary.GetSupportedFullscreenResolutions", "KismetSystemLibrary.IsInterstitialAdAvailable", "KismetSystemLibrary.IsInterstitialAdRequested",
        "KismetSystemLibrary.IsObjectOfSoftClass", "KismetSystemLibrary.IsScreensaverEnabled", "KismetSystemLibrary.LineTraceMulti",
        "KismetSystemLibrary.LineTraceMultiByProfile", "KismetSystemLibrary.LineTraceMultiForObjects", "KismetSystemLibrary.LineTraceSingle",
        "KismetSystemLibrary.LineTraceSingleByProfile", "KismetSystemLibrary.LineTraceSingleForObjects", "KismetSystemLibrary.ParseCommandLine",
        "KismetSystemLibrary.SphereOverlapActors", "KismetSystemLibrary.SphereOverlapComponents", "KismetSystemLibrary.SphereTraceMulti",
        "KismetSystemLibrary.SphereTraceMultiByProfile", "KismetSystemLibrary.SphereTraceMultiForObjects", "KismetSystemLibrary.SphereTraceSingle",
        "KismetSystemLibrary.SphereTraceSingleByProfile", "KismetSystemLibrary.SphereTraceSingleForObjects",
        "KismetTextLibrary.EditTextPropertySourceString", "KismetTextLibrary.EditTextSourceString",
        "MaterialInstanceDynamic.K2_GetScalarParameterValue", "MaterialInstanceDynamic.K2_GetScalarParameterValueByInfo",
        "MaterialInstanceDynamic.K2_GetTextureCollectionParameterValue", "MaterialInstanceDynamic.K2_GetTextureCollectionParameterValueByInfo",
        "MaterialInstanceDynamic.K2_GetTextureParameterValue", "MaterialInstanceDynamic.K2_GetTextureParameterValueByInfo", "MaterialInstanceDynamic.K2_GetVectorParameterValue",
        "MaterialInstanceDynamic.K2_GetVectorParameterValueByInfo",
        "NavigationSystemV1.FindPathToActorSynchronously", "NavigationSystemV1.FindPathToLocationSynchronously", "NavigationSystemV1.K2_GetRandomLocationInNavigableRadius",
        "NavigationSystemV1.NavigationRaycast",
        "PlayerController.CanRestartPlayer",
        "PrimitiveComponent.GetMaxDepenetrationVelocity", "PrimitiveComponent.GetPhysicsLinearVelocity", "PrimitiveComponent.GetPhysicsLinearVelocityAtPoint",
        "PrimitiveComponent.K2_BoxOverlapComponent", "PrimitiveComponent.K2_LineTraceComponent", "PrimitiveComponent.K2_SphereOverlapComponent",
        "PrimitiveComponent.K2_SphereTraceComponent",
        "SkeletalMeshComponent.FindConstraintBoneName", "SkeletalMeshComponent.GetBoneLinearVelocity", "SkeletalMeshComponent.GetConstraintByName",
        "SkeletalMeshComponent.GetConstraints", "SkeletalMeshComponent.GetConstraintsFromBody", "SkeletalMeshComponent.GetCurrentJointAngles",
        "SkeletalMeshComponent.GetFloatAttribute", "SkeletalMeshComponent.GetFloatAttribute_Ref", "SkeletalMeshComponent.GetIntegerAttribute",
        "SkeletalMeshComponent.GetIntegerAttribute_Ref", "SkeletalMeshComponent.GetQuaternionAttribute", "SkeletalMeshComponent.GetQuaternionAttribute_Ref",
        "SkeletalMeshComponent.GetStringAttribute", "SkeletalMeshComponent.GetStringAttribute_Ref", "SkeletalMeshComponent.GetTransformAttribute",
        "SkeletalMeshComponent.GetTransformAttribute_Ref", "SkeletalMeshComponent.GetVectorAttribute", "SkeletalMeshComponent.GetVectorAttribute_Ref",
        "SkeletalMeshComponent.IsBodyGravityEnabled",
        "SplineComponent.ConvertSplineToPolyLineWithDistances", "SplineComponent.ConvertSplineToPolyline_InDistanceRange", "SplineComponent.ConvertSplineToPolyline_InTimeRange",
        "WidgetBlueprintLibrary.DetectDragIfPressed", "WidgetBlueprintLibrary.GetAllWidgetsOfClass", "WidgetBlueprintLibrary.GetAllWidgetsWithInterface",
        "WidgetBlueprintLibrary.GetSafeZonePadding",
        "WidgetLayoutLibrary.GetMousePositionOnPlatform", "WidgetLayoutLibrary.GetMousePositionOnViewport", "WidgetLayoutLibrary.GetPlayerScreenWidgetGeometry",
        "WidgetLayoutLibrary.GetViewportWidgetGeometry",
    }.ToFrozenSet();
}
