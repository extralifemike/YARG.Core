using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using YARG.Core.Chart.RealGuitar;

namespace RealGuitarShared
{
    /// <summary>A YARG / Clone Hero song stored as a folder with a song.ini.</summary>
    public sealed class SongFolder
    {
        public string Path = string.Empty;
        public string Artist = string.Empty;
        public string Title = string.Empty;
        public string Charter = string.Empty;
        public double LengthSeconds;

        public string LinkPath => RealGuitarLink.GetPath(Path);
        public bool IsLinked => File.Exists(LinkPath);
    }

    /// <summary>Finds YARG / Clone Hero song folders and reads their song.ini.</summary>
    public static class SongLibrary
    {
        public static List<SongFolder> Scan(IEnumerable<string> roots)
        {
            var songs = new List<SongFolder>();
            foreach (var root in roots)
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (var ini in EnumerateSongInis(root))
                {
                    var song = ReadSongIni(ini);
                    if (song != null)
                        songs.Add(song);
                }
            }
            return songs;
        }

        public static string NormalizePath(string path)
        {
            try
            {
                return System.IO.Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant();
            }
            catch (Exception)
            {
                return path.ToLowerInvariant();
            }
        }

        private static IEnumerable<string> EnumerateSongInis(string root)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string folder = pending.Pop();
                string[] files, folders;
                try
                {
                    files = Directory.GetFiles(folder);
                    folders = Directory.GetDirectories(folder);
                }
                catch (Exception)
                {
                    continue; // unreadable folder
                }

                foreach (var file in files)
                {
                    if (string.Equals(System.IO.Path.GetFileName(file), "song.ini", StringComparison.OrdinalIgnoreCase))
                        yield return file;
                }
                foreach (var sub in folders)
                    pending.Push(sub);
            }
        }

        /// <summary>Reads name, artist, charter and song_length (ms) from a song.ini.</summary>
        public static SongFolder? ReadSongIni(string iniPath)
        {
            try
            {
                var song = new SongFolder { Path = System.IO.Path.GetDirectoryName(iniPath)! };
                foreach (var raw in File.ReadLines(iniPath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    string key = raw.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = raw.Substring(eq + 1).Trim();
                    switch (key)
                    {
                        case "name": song.Title = StripTags(value); break;
                        case "artist": song.Artist = StripTags(value); break;
                        case "charter":
                        case "frets": if (song.Charter.Length == 0) song.Charter = StripTags(value); break;
                        case "song_length":
                            if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double ms))
                                song.LengthSeconds = ms / 1000.0;
                            break;
                    }
                }
                return song.Title.Length > 0 ? song : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Removes Clone Hero colour/formatting tags such as &lt;color=#fff&gt;.</summary>
        public static string StripTags(string text)
        {
            var builder = new StringBuilder(text.Length);
            bool inTag = false;
            foreach (char c in text)
            {
                if (c == '<') { inTag = true; continue; }
                if (c == '>') { inTag = false; continue; }
                if (!inTag) builder.Append(c);
            }
            return builder.ToString().Trim();
        }

        /// <summary>A folder name that is safe on Windows.</summary>
        public static string SafeFileName(string name)
        {
            var invalid = System.IO.Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|', '/', '\\' }).ToHashSet();
            var builder = new StringBuilder(name.Length);
            foreach (char c in name)
                builder.Append(invalid.Contains(c) ? '_' : c);
            string result = builder.ToString().Trim().TrimEnd('.');
            return result.Length > 80 ? result.Substring(0, 80).Trim() : result;
        }
    }
}
