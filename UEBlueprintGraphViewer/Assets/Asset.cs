using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Kismet;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using System;
using System.Collections.Generic;
using System.Linq;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.Utils;
using UEBlueprintGraphViewer.Engine;
using static UEBlueprintGraphViewer.Engine.Utils;
using static UEBlueprintGraphViewer.Engine.PropertiesUtils;

namespace UEBlueprintGraphViewer.Assets
{
    public class Asset
    {
        public string ObjectName = null!;
        public string Name = null!;
        public bool IsBP;
        public UBlueprintGeneratedClass? GeneratedClass;
        public UObject? ClassDefaultObject;

        public UFunction? UbergraphFunction;

        private readonly List<UFunction> _events = [];
        public List<UFunction> SortedEvents = [];
        public Dictionary<string, UFunction> Events = [];
        public readonly List<UFunction> Functions = [];
        public readonly Dictionary<string, PropertyData> LoadedProperties = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<PropertyData> ParentProperties = [];

        public readonly List<ComponentDelegateData> ComponentDelegates = [];
        public readonly List<InputEventData> InputEvents = [];
        /// <summary>Events bound in a way that isn't known here (touch, a plugin's own input, …). They're shown as ordinary events.</summary>
        public readonly List<string> UnknownBindings = [];
        public readonly List<WidgetAnimationEventData> WidgetAnimationEvents = [];
        public readonly List<TimelineData> Timelines = [];
        
        public readonly string SuperStruct;
        
        public Asset(IPackage package, string name)
        {
            Name = package.Name;
            
            // try to find generated class with the name "{FileName}_C"
            int index = package.GetExportIndex($"{name}_C", StringComparison.OrdinalIgnoreCase);
        
            // if generated class have a different name from filename,
            // trying to find export with generated class
            if (index < 0)
                index = GetBPClassIndex(package);
            
            if (index < 0 || package.ExportsLazy[index].Value is not UBlueprintGeneratedClass BPClass)
                return;
        
            IsBP = true;
            GeneratedClass = BPClass;
            ClassDefaultObject = GeneratedClass.ClassDefaultObject.Load<UObject>();
            SuperStruct = GeneratedClass.SuperStruct.ResolvedObject?.GetPathName() ?? "None";
            ProcessBPClass();
        }

        public bool IsEvent(UFunction? func) => _events.Contains(func);

        private void ProcessBPClass()
        {
            ObjectName = GeneratedClass!.Name;
            var functions = GeneratedClass.FuncMap.Select(o => o.Value.ResolvedObject?.Object?.Value).OfType<UFunction>().ToArray();
            
            // finding ubergraph
            UbergraphFunction = GeneratedClass.UberGraphFunction?.Load<UFunction>();

            // finding events/functions
            foreach (UFunction func in functions)
            {
                // skip delegate signatures and ubergraph itself
                if (func.FunctionFlags.HasFlag(EFunctionFlags.FUNC_Delegate) || func == UbergraphFunction)
                    continue;

                if (IsUbergraphEvent(func.ScriptBytecode))
                    _events.Add(func);
                else
                    Functions.Add(func);
            }

            SortedEvents = Settings.Instance.ReorderEvents ? _events.OrderBy(o => GetUbergraphEntryPoint(o.ScriptBytecode)).ToList() : _events;
            Events = SortedEvents.ToDictionary(o => o.Name, o => o);

            // get dynamic bindings
            foreach (var index in GeneratedClass.DynamicBindingObjects)
            {
                var bindingObj = index?.ResolvedObject?.Object?.Value;
                if (bindingObj == null) continue;
                if (bindingObj.Class?.Name.ToString() == "ComponentDelegateBinding")
                {
                    ComponentDelegates.AddRange(GetComponentEvents(bindingObj));
                }
                else if (bindingObj.Class?.Name.ToString() == "WidgetAnimationDelegateBinding")
                {
                    WidgetAnimationEvents.AddRange(GetWidgetAnimationEvents(bindingObj));
                }
                else
                {
                    InputEvents.AddRange(GetInputEvents(bindingObj));
                }
            }
            
            // rename component delegate event to friendly name
            foreach (var delegateData in ComponentDelegates.Where(o => o.FunctionName != "None"))
            {
                Events.Remove(delegateData.FunctionName);
                string eventName = $"{delegateData.DelegateName} ({delegateData.ComponentName})";
                if (!Events.ContainsKey(eventName))
                {
                    Events[eventName] = _events.Find(o => o.Name == delegateData.FunctionName)!;
                }
            }
            
            // rename input event to friendly name
            foreach (var inputEvent in InputEvents.Where(o => o.FunctionName != "None"))
            {
                Events.Remove(inputEvent.FunctionName);
                if (!Events.ContainsKey(inputEvent.Name))
                {
                    Events[inputEvent.Name] = _events.Find(o => o.Name == inputEvent.FunctionName)!;
                }
            }

            foreach (var index in GeneratedClass.Timelines)
            {
                Timelines.Add(GetTimelineData(index?.ResolvedObject?.Object?.Value));
            }

            foreach (var timeline in Timelines)
            {
                Events.Remove(timeline.UpdateFunctionName);
                Events.Remove(timeline.FinishedFunctionName);
            }

            T? GetPropValue<T>(AbstractPropertyHolder? obj, string name) where T : class
            {
                return obj?.Properties.FirstOrDefault(o => o.Name.ToString() == name)?.Tag?.GetValue(typeof(T)) as T;
            }
            
            string GetPropValueName(AbstractPropertyHolder? obj, string name)
            {
                return GetPropValue<object>(obj, name)?.ToString() ?? "None";
            }
            
            IEnumerable<T> GetPropsValues<T>(UScriptArray? obj) where T : class
            {
                return obj?.Properties.Select(o => o.GenericValue).OfType<T>() ?? [];
            }

            List<ComponentDelegateData> GetComponentEvents(UObject? obj)
            {
                List<ComponentDelegateData> result = [];

                if (obj?.Properties.FirstOrDefault()?.Tag?.GenericValue is UScriptArray eventsArray)
                {
                    foreach (var eventInfo in GetPropsValues<FScriptStruct>(eventsArray).Select(o => o.StructType)
                                 .OfType<FStructFallback>())
                    {
                        result.Add(new()
                        {
                            DelegateName = GetPropValueName(eventInfo, "DelegatePropertyName"),
                            FunctionName = GetPropValueName(eventInfo, "FunctionNameToBind"),
                            ComponentName = GetPropValueName(eventInfo, "ComponentPropertyName")
                        });
                    }
                }

                return result;
            }

            List<WidgetAnimationEventData> GetWidgetAnimationEvents(UObject? obj)
            {
                List<WidgetAnimationEventData> result = [];
                if (GetPropValue<UScriptArray>(obj, "WidgetAnimationDelegateBindings") is { } array)
                {
                    foreach (var ev in GetPropsValues<FScriptStruct>(array).Select(o => o.StructType).OfType<FStructFallback>())
                    {
                        string funcName = GetPropValueName(ev, "FunctionNameToBind");
                        WidgetAnimationEventType? type = GetPropValueName(ev, "Action") switch
                        {
                            "EWidgetAnimationEvent::Started" or "Started" => WidgetAnimationEventType.Started,
                            "EWidgetAnimationEvent::Finished" or "Finished" => WidgetAnimationEventType.Finished,
                            _ => null,
                        };
                        if (!IsKnown(type != null, funcName, obj)) continue;
                        result.Add(new WidgetAnimationEventData()
                        {
                            FunctionName = funcName,
                            AnimationName = GetPropValueName(ev, "AnimationToBind"),
                            Type = type!.Value,
                            UserTag = GetPropValueName(ev, "UserTag")
                        });
                    }
                }
                return result;
            }
            
            List<InputEventData> GetInputEvents(UObject? obj)
            {
                List<InputEventData> result = [];
                InputEventType? eventType = obj?.Class?.Name.ToString() switch
                {
                    "InputKeyDelegateBinding" => InputEventType.Key,
                    "InputAxisKeyDelegateBinding" => InputEventType.InputAxisKey,
                    "InputActionDelegateBinding" => InputEventType.InputAction,
                    "InputAxisDelegateBinding" => InputEventType.InputAxisAction,
                    "EnhancedInputActionDelegateBinding" => InputEventType.EnhancedInputAction,
                    "InputDebugKeyDelegateBinding" => InputEventType.DebugKey,
                    _ => null,
                };
                
                if (obj?.Properties.FirstOrDefault()?.Tag?.GenericValue is UScriptArray eventsArray)
                {
                    foreach (var eventInfo in GetPropsValues<FScriptStruct>(eventsArray).Select(o => o.StructType).OfType<FStructFallback>())
                    {
                        string funcName = GetPropValueName(eventInfo, "FunctionNameToBind");
                        string? inputActionPath = eventType == InputEventType.EnhancedInputAction
                            ? GetPropValue<FPackageIndex>(eventInfo, "InputAction")?.ResolvedObject?.GetPathName()
                            : null;
                        
                        string name = eventType switch
                        {
                            InputEventType.Key => funcName.SubstringBefore("_K2Node_").SubstringAfter("InpActEvt_").Replace('_', ' '),
                            InputEventType.InputAxisKey => funcName.SubstringBefore("_K2Node_").SubstringAfter("InpAxisKeyEvt_").Replace('_', ' '),
                            InputEventType.InputAction => $"InputAction {GetPropValueName(eventInfo, "InputActionName")}",
                            InputEventType.InputAxisAction => $"InputAxis {GetPropValueName(eventInfo, "InputAxisName")}",
                            InputEventType.EnhancedInputAction => $"EnhancedInputAction {GetPropValue<FPackageIndex>(eventInfo, "InputAction")?.Name ?? "None"}",
                            InputEventType.DebugKey => DebugKeyName(eventInfo),
                            _ => funcName,
                        };

                        InputEventPinType? pinType = null;
                        
                        switch (eventType)
                        {
                            case InputEventType.Key:
                            case InputEventType.DebugKey:
                            case InputEventType.InputAction:
                            {
                                string type = GetPropValueName(eventInfo, "InputKeyEvent");
                                pinType = type switch
                                {
                                    "EInputEvent::IE_Pressed" or "IE_Pressed" => InputEventPinType.Pressed,
                                    "EInputEvent::IE_Released" or "IE_Released" => InputEventPinType.Released,
                                    _ => null,
                                };
                                break;
                            }
                            case InputEventType.InputAxisAction:
                            case InputEventType.InputAxisKey:
                            {
                                pinType = InputEventPinType.AxisExec;
                                break;
                            }
                            case InputEventType.EnhancedInputAction:
                            {
                                string type = GetPropValueName(eventInfo, "TriggerEvent");
                                pinType = type switch
                                {
                                    "ETriggerEvent::Triggered" => InputEventPinType.Triggered,
                                    "ETriggerEvent::Started" => InputEventPinType.Started,
                                    "ETriggerEvent::Ongoing" => InputEventPinType.Ongoing,
                                    "ETriggerEvent::Canceled" => InputEventPinType.Canceled,
                                    "ETriggerEvent::Completed" => InputEventPinType.Completed,
                                    _ => null,
                                };
                                break;
                            }
                        }
                        if (!IsKnown(pinType != null, funcName, obj)) continue;
                        
                        result.Add(new() { Name = name, FunctionName = funcName,
                            InputActionPath = inputActionPath, PinType = pinType!.Value, Type = eventType!.Value, NodeProperties = NodeProperties(eventInfo, eventType.Value)});
                    }
                }

                return result;
            }

            // False: left alone, so an event stays an ordinary one. Some bindings aren't events at all (a value read from an Enhanced Input action).
            bool IsKnown(bool known, string funcName, UObject? binding)
            {
                var exists = _events.Any(o => o.Name == funcName);
                if (!known && exists) UnknownBindings.Add($"{funcName} ({binding?.Class?.Name})");
                return known && (exists || funcName == "None");
            }

            List<string> NodeProperties(FStructFallback eventInfo, InputEventType type)
            {
                var chord = GetPropValue<FScriptStruct>(eventInfo, "InputChord")?.StructType as FStructFallback;
                List<string> properties = type switch
                {
                    InputEventType.Key or InputEventType.DebugKey => [$"InputKey={KeyName(chord, "Key")}"],
                    InputEventType.InputAxisKey => [$"AxisKey={KeyName(eventInfo, "AxisKey")}"],
                    _ => [], // the exporter knows the action's or axis' name
                };
                // The binding has the node's own flags. Not stored: the default.
                if (IsSet(eventInfo, "bConsumeInput", false)) properties.Add("bConsumeInput=False");
                if (IsSet(eventInfo, "bExecuteWhenPaused", true)) properties.Add("bExecuteWhenPaused=True");
                if (IsSet(eventInfo, "bOverrideParentBinding", false)) properties.Add("bOverrideParentBinding=False");
                foreach (var (stored, node) in new[] { ("bCtrl", "bControl"), ("bAlt", "bAlt"), ("bShift", "bShift"), ("bCmd", "bCommand") })
                    if (IsSet(chord, stored, true)) properties.Add($"{node}=True");
                return properties;
            }

            string KeyName(FStructFallback? owner, string property) =>
                GetPropValueName(GetPropValue<FScriptStruct>(owner, property)?.StructType as FStructFallback, "KeyName");

            bool IsSet(FStructFallback? owner, string property, bool value) => GetPropValueName(owner, property).StartsWith(value.ToString(), StringComparison.OrdinalIgnoreCase);

            // "Debug Key Alt+Shift V"
            string DebugKeyName(FStructFallback eventInfo)
            {
                var chord = GetPropValue<FScriptStruct>(eventInfo, "InputChord")?.StructType as FStructFallback;
                var modifiers = new[] { "Ctrl", "Cmd", "Alt", "Shift" }.Where(o => IsSet(chord, "b" + o, true));
                return string.Join(' ', new[] { "Debug Key", string.Join('+', modifiers), KeyName(chord, "Key") }.Where(o => o.Length > 0));
            }

            TimelineData GetTimelineData(UObject? obj)
            {
                List<FloatTrack> floatTracks = [];
                if (GetPropValue<UScriptArray>(obj, "FloatTracks") is { } array)
                {
                    floatTracks.AddRange(GetPropsValues<FScriptStruct>(array)
                        .Select(o => o.StructType)
                        .OfType<FStructFallback>()
                        .Select(track => new FloatTrack()
                        {
                            //CurveFloat = GetPropValue<FPackageIndex>(track, "CurveFloat").ResolvedObject.Object.Value,
                            PropertyName = GetPropValueName(track, "PropertyName"),
                            TrackName = GetPropValueName(track, "TrackName"),
                            IsExternalCurve = bool.Parse(GetPropValue<object>(track, "bIsExternalCurve")?.ToString() ?? "false")
                        }));
                }

                return new()
                {
                    FloatTracks = floatTracks,
                    TimelineGuid = GetPropValueName(obj, "TimelineGuid"),
                    VariableName = GetPropValueName(obj, "VariableName"),
                    DirectionPropertyName = GetPropValueName(obj, "DirectionPropertyName"),
                    UpdateFunctionName = GetPropValueName(obj, "UpdateFunctionName"),
                    FinishedFunctionName = GetPropValueName(obj, "FinishedFunctionName"),
                };
            }
        }

        bool IsUbergraphEvent(KismetExpression[] script)
        {
            if (script.Length < 3 || UbergraphFunction == null)
                return false;
            
            return script[^3] switch
            {
                EX_LocalFinalFunction ex => ex.StackNode.IsExport && ex.StackNode.Load() == UbergraphFunction,
                EX_VirtualFunction ex => ex.VirtualFunctionName == UbergraphFunction.Name,
                _ => false,
            };
        }

        // Method to find index of generated class export index.
        // We don't want to load all exports to check their classes
        // so instead we resolve class names from ExportMap
        // (this will not load the exports themselves)
        static int GetBPClassIndex(IPackage package)
        {
            switch (package)
            {
                case Package pack:
                    for (int i = 0; i < pack.ExportMap.Length; i++)
                    {
                        if (pack.ExportMap[i].ClassName.Ends("BlueprintGeneratedClass"))
                            return i;
                    }
                    break;
                case IoPackage io:
                    for (int i = 0; i < io.ExportMap.Length; i++)
                    {
                        var classIndex = io.ResolveObjectIndex(io.ExportMap[i].ClassIndex)?.Object?.Value as UStruct;
                        if (classIndex?.Name.Ends("BlueprintGeneratedClass") == true)
                            return i;
                    }
                    break;
            }
            return -1;
        }
        
        public void LoadAllProperties(GameSettings settings)
        {
            if (GeneratedClass == null) return;
            foreach (var prop in GetStructProperties(GeneratedClass))
            {
                if (ClassDefaultObject != null)
                    prop.SetPropertyDefaults(ClassDefaultObject);
                LoadedProperties.Add(prop.Name, prop);
            }

            UClass? superStruct = GeneratedClass;
            FPackageIndex currentPackageIndex = GeneratedClass.SuperStruct;
            while (superStruct.SuperStruct.TryLoad<UClass>(out superStruct) && superStruct != null)
            {
                if (superStruct is UScriptClass)
                {
                    if (settings != null! &&
                        settings.Jmap.TryFindProperties(currentPackageIndex, out var properties))
                    {
                        foreach (var prop in properties!)
                        {
                            if (ClassDefaultObject != null)
                                prop.SetPropertyDefaults(ClassDefaultObject);
                            ParentProperties.Add(prop);
                        }
                        
                    }

                    return;
                }
                
                currentPackageIndex = superStruct.SuperStruct;
                
                foreach (var prop in GetStructProperties(superStruct))
                {
                    if (ClassDefaultObject != null)
                        prop.SetPropertyDefaults(ClassDefaultObject);
                    ParentProperties.Add(prop);
                }
            }
            
        }
    }

    public class AssetIsNotBlueprintException : Exception
    {
        public AssetIsNotBlueprintException() : base("Asset is not blueprint") { }
    }
}
