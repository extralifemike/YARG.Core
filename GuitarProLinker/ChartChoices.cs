using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RealGuitarShared;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Chart.RealGuitar.GuitarPro;

namespace GuitarProLinker
{
    /// <summary>
    /// A song can have more than one Real Guitar chart (a Guitar Pro tab and an other chart, say). Each one made is
    /// kept in the song's realguitar-charts folder; the one in use is the song's realguitar.json and
    /// realguitar-tab.json, which is what YARG reads.
    /// </summary>
    public static class ChartChoices
    {
        public const string FOLDER = "realguitar-charts";

        public sealed class Choice
        {
            public string Key = string.Empty;
            public string Label = string.Empty;
            public string Folder = string.Empty;
            public bool InUse;
        }

        private static string LinkName => Path.GetFileName(RealGuitarLink.GetPath("x"));

        /// <summary>Names a chart by what it was made from. Null for none (or an old-style link).</summary>
        private static (string Key, string Label)? Describe(string linkFolder)
        {
            string tab = Path.Combine(linkFolder, GuitarProLinking.ARRANGEMENT_FILE);
            if (!File.Exists(tab) || !File.Exists(Path.Combine(linkFolder, LinkName)))
                return null;
            string madeFrom = RealGuitarArrangementFile.ReadSource(tab) ?? string.Empty;
            if (RealGuitarArrangementFile.IsGuitarProSource(madeFrom))
                return ("Guitar Pro", "Guitar Pro tab");
            string name = madeFrom.Length > 0 ? madeFrom : "chart";
            return ("Other - " + name, $"Other chart ({name})");
        }

        private static string? CurrentKey(string songFolder)
        {
            string? source = GuitarProLinking.ExistingSource(songFolder);
            if (source == null || !source.Equals(GuitarProLinking.ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase))
                return null;
            return Describe(songFolder)?.Key;
        }

        private static string SafeName(string key)
        {
            var bad = Path.GetInvalidFileNameChars();
            return new string(key.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        }

        /// <summary>Keeps a copy of the chart the song uses now, so it can be chosen again later.</summary>
        public static void RememberCurrent(string songFolder)
        {
            try
            {
                string? key = CurrentKey(songFolder);
                if (key == null) return;
                string folder = Path.Combine(songFolder, FOLDER, SafeName(key));
                Directory.CreateDirectory(folder);
                File.Copy(Path.Combine(songFolder, LinkName), Path.Combine(folder, LinkName), true);
                File.Copy(Path.Combine(songFolder, GuitarProLinking.ARRANGEMENT_FILE),
                    Path.Combine(folder, GuitarProLinking.ARRANGEMENT_FILE), true);
            }
            catch (Exception)
            {
                // best effort: the chart in use is untouched
            }
        }

        /// <summary>Every chart the song has, the one in use marked.</summary>
        public static List<Choice> List(string songFolder)
        {
            RememberCurrent(songFolder);
            string? current = CurrentKey(songFolder);
            var choices = new List<Choice>();
            string root = Path.Combine(songFolder, FOLDER);
            if (!Directory.Exists(root)) return choices;
            foreach (var folder in Directory.GetDirectories(root).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var described = Describe(folder);
                if (described == null) continue;
                choices.Add(new Choice
                {
                    Key = described.Value.Key, Label = described.Value.Label, Folder = folder,
                    InUse = described.Value.Key == current,
                });
            }
            // Guitar Pro first
            return choices.OrderByDescending(c => c.Key == "Guitar Pro").ThenBy(c => c.Label).ToList();
        }

        /// <summary>Makes the song use a kept chart (keeping the one in use too).</summary>
        public static void Use(string songFolder, Choice choice)
        {
            RememberCurrent(songFolder);
            File.Copy(Path.Combine(choice.Folder, GuitarProLinking.ARRANGEMENT_FILE),
                Path.Combine(songFolder, GuitarProLinking.ARRANGEMENT_FILE), true);
            File.Copy(Path.Combine(choice.Folder, LinkName), Path.Combine(songFolder, LinkName), true);
        }
    }
}
