using System.Collections.Generic;
using System.Linq;

namespace UEBlueprintGraphViewer.Engine;

public class EnumData
{
    public string Name;
    public Dictionary<string, long> Elements = [];
    /// <summary>What a Blueprint enum's entries are called in the editor, by their internal names without the enum's.</summary>
    public Dictionary<string, string> DisplayNames = [];

    public EnumData(string name)
    {
        Name = name;
    }

    /// <summary>Full name of the entry with that value, e.g. "EShape::Box", or null.</summary>
    public string? EntryOf(long value) => Elements.FirstOrDefault(o => o.Value == value).Key;

    public string DisplayName(string entry)
    {
        var name = entry[(entry.LastIndexOf(':') + 1)..];
        return DisplayNames.GetValueOrDefault(name, name);
    }
}