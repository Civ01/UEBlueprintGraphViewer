using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace UEBlueprintGraphViewer
{
    // Core-library addition: load the built-in macro graphs from embedded resources instead of the
    // working directory's Macros folder (Settings.LoadMacros), so a host process can use them.
    public partial class Settings
    {
        private const string MacroResourcePrefix = "UEBlueprintGraphViewer.Macros.";

        /// <summary>Built-in macro graphs as (name, json), in the same order as <see cref="LoadMacros(Settings)"/>.</summary>
        public static IEnumerable<(string Name, string Json)> ReadEmbeddedMacros()
        {
            var assembly = typeof(Settings).Assembly;
            // LoadMacros orders "Macros/<name>.json" paths with the default comparer; same prefix, so ordering by name matches.
            foreach (var resource in assembly.GetManifestResourceNames()
                         .Where(n => n.StartsWith(MacroResourcePrefix) && n.EndsWith(".json"))
                         .OrderBy(n => n))
            {
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                var name = resource[MacroResourcePrefix.Length..^".json".Length];
                yield return (name, reader.ReadToEnd());
            }
        }

        /// <summary>Replaces <paramref name="settings"/>' macros with the embedded built-in ones. Returns how many were loaded.</summary>
        public static int LoadEmbeddedMacros(Settings settings)
        {
            settings.Macros.Clear();
            foreach (var (name, json) in ReadEmbeddedMacros())
                settings.Macros.Add(name, GraphJson.FromJson(json));
            return settings.Macros.Count;
        }
    }
}
