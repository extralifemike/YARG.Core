using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GuitarProLinker
{
    /// <summary>Remembered between runs in %APPDATA%\GuitarProLinker\settings.json.</summary>
    public sealed class LinkerSettings
    {
        public string SongsFolder = string.Empty;
        /// <summary>Which songs the list shows: all, Guitar Pro, Other or no chart yet.</summary>
        public string SongKind = "All songs";
        public string DownloadsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

        public static string Folder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GuitarProLinker");

        private static string FilePath => Path.Combine(Folder, "settings.json");

        public static LinkerSettings Load()
        {
            LinkerSettings settings;
            try
            {
                settings = File.Exists(FilePath)
                    ? JsonConvert.DeserializeObject<LinkerSettings>(File.ReadAllText(FilePath)) ?? new LinkerSettings()
                    : new LinkerSettings();
            }
            catch (Exception)
            {
                settings = new LinkerSettings();
            }

            if (settings.SongsFolder.Length == 0)
            {
                // Start from the Real Guitar Hub's songs folder, if it has one
                settings.SongsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
                try
                {
                    string hub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RealGuitarHub", "settings.json");
                    if (File.Exists(hub))
                    {
                        string? songs = (string?) JObject.Parse(File.ReadAllText(hub))["SongsFolder"];
                        if (!string.IsNullOrEmpty(songs))
                            settings.SongsFolder = songs!;
                    }
                }
                catch (Exception)
                {
                    // keep the default
                }
            }
            return settings;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
            }
            catch (Exception)
            {
                // not worth bothering the user about
            }
        }
    }
}
