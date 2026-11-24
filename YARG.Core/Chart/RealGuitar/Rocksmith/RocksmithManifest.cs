using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace YARG.Core.Chart.RealGuitar.Rocksmith
{
    /// <summary>
    /// The per-arrangement JSON manifest (manifests/songs_dlc_*/*.json) inside a PSARC.
    /// </summary>
    public sealed class RocksmithManifest
    {
        public string SongKey = string.Empty;
        public string SongName = string.Empty;
        public string ArtistName = string.Empty;
        public string AlbumName = string.Empty;
        public string ArrangementName = string.Empty;
        public double SongLength;
        public double CentOffset;
        public int CapoFret;
        public short[] Tuning = new short[6];

        public bool IsBass;
        public bool IsLead;
        public bool IsRhythm;
        public bool IsBonus;

        /// <summary>Name of the arrangement's SNG inside the archive.</summary>
        public string SngPath = string.Empty;

        public static RocksmithManifest? Parse(byte[] json)
        {
            var root = JObject.Parse(Encoding.UTF8.GetString(json));
            if (root["Entries"] is not JObject entries)
                return null;

            foreach (var property in entries.Properties())
            {
                if (property.Value["Attributes"] is not JObject attributes)
                    continue;

                // Vocals and showlights manifests have no tuning
                if (attributes["Tuning"] is not JObject tuning)
                    return null;

                var manifest = new RocksmithManifest
                {
                    SongKey = (string?) attributes["SongKey"] ?? string.Empty,
                    SongName = (string?) attributes["SongName"] ?? string.Empty,
                    ArtistName = (string?) attributes["ArtistName"] ?? string.Empty,
                    AlbumName = (string?) attributes["AlbumName"] ?? string.Empty,
                    ArrangementName = (string?) attributes["ArrangementName"] ?? string.Empty,
                    SongLength = (double?) attributes["SongLength"] ?? 0,
                    CentOffset = (double?) attributes["CentOffset"] ?? 0,
                    CapoFret = (int?) attributes["CapoFret"] ?? 0,
                };

                for (int i = 0; i < 6; i++)
                    manifest.Tuning[i] = (short?) tuning[$"string{i}"] ?? 0;

                if (attributes["ArrangementProperties"] is JObject props)
                {
                    manifest.IsBass = (int?) props["pathBass"] == 1;
                    manifest.IsLead = (int?) props["pathLead"] == 1;
                    manifest.IsRhythm = (int?) props["pathRhythm"] == 1;
                    manifest.IsBonus = (int?) props["bonusArr"] == 1;
                }

                // e.g. "urn:application:musicgamesong:whatsup_lead" -> songs/bin/generic/whatsup_lead.sng
                var sngAsset = (string?) attributes["SongAsset"];
                if (!string.IsNullOrEmpty(sngAsset))
                {
                    string name = sngAsset!.Substring(sngAsset.LastIndexOf(':') + 1);
                    manifest.SngPath = $"songs/bin/generic/{name}.sng";
                }

                return manifest;
            }

            return null;
        }

        /// <summary>Finds every playable (guitar/bass) arrangement manifest in an archive.</summary>
        public static List<RocksmithManifest> FindArrangements(PsarcArchive archive)
        {
            var result = new List<RocksmithManifest>();
            foreach (var name in archive.FileNames)
            {
                if (!name.StartsWith("manifests/", StringComparison.OrdinalIgnoreCase) ||
                    !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;

                var manifest = Parse(archive.Extract(name));
                if (manifest != null)
                    result.Add(manifest);
            }
            return result;
        }
    }
}
