using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RealGuitarShared
{
    /// <summary>A Clone Hero chart listed on Chorus Encore (enchor.us).</summary>
    public sealed class EncoreChart
    {
        public string Name = string.Empty;
        public string Artist = string.Empty;
        public string Album = string.Empty;
        public string Charter = string.Empty;
        public string Md5 = string.Empty;
        public double LengthSeconds;
        public bool HasGuitar, HasBass, HasDrums, HasVocals, HasKeys;

        public string DownloadUrl => $"{EncoreClient.FILES}/{Md5}.sng";
        public string PageUrl => $"https://www.enchor.us/chart/{Md5}";

        public string Instruments
        {
            get
            {
                var list = new List<string>();
                if (HasGuitar) list.Add("Guitar");
                if (HasBass) list.Add("Bass");
                if (HasDrums) list.Add("Drums");
                if (HasKeys) list.Add("Keys");
                if (HasVocals) list.Add("Vocals");
                return string.Join(", ", list);
            }
        }
    }

    /// <summary>
    /// Searches and downloads charts from Chorus Encore, the public Clone Hero chart index (the same service
    /// Clone Hero Chart Manager uses).
    /// </summary>
    public sealed class EncoreClient : IDisposable
    {
        public const string API = "https://api.enchor.us";
        public const string FILES = "https://files.enchor.us";

        private readonly HttpClient _http;

        public EncoreClient()
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("RealGuitarHub/1.0 (YARG real guitar mod)");
        }

        public async Task<List<EncoreChart>> SearchAsync(string text, int perPage = 25, CancellationToken token = default)
        {
            var body = new JObject { ["search"] = text, ["page"] = 1, ["per_page"] = perPage };
            for (int attempt = 0; ; attempt++)
            {
                using var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync($"{API}/search", content, token);
                if (((int) response.StatusCode == 429 || (int) response.StatusCode == 503) && attempt < 3)
                {
                    await Task.Delay(500 * (attempt + 1), token);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                return Parse(json["data"] as JArray);
            }
        }

        public static List<EncoreChart> Parse(JArray? rows)
        {
            var charts = new List<EncoreChart>();
            var seen = new HashSet<string>();
            if (rows == null)
                return charts;

            foreach (var row in rows)
            {
                string md5 = (string?) row["md5"] ?? string.Empty;
                if (md5.Length == 0 || !seen.Add(md5))
                    continue;
                charts.Add(new EncoreChart
                {
                    Name = SongLibrary.StripTags((string?) row["name"] ?? string.Empty),
                    Artist = SongLibrary.StripTags((string?) row["artist"] ?? string.Empty),
                    Album = SongLibrary.StripTags((string?) row["album"] ?? string.Empty),
                    Charter = SongLibrary.StripTags((string?) row["charter"] ?? string.Empty),
                    Md5 = md5,
                    LengthSeconds = ((double?) row["song_length"] ?? 0) / 1000.0,
                    HasGuitar = Has(row, "diff_guitar"),
                    HasBass = Has(row, "diff_bass"),
                    HasDrums = Has(row, "diff_drums") || Has(row, "diff_drums_real"),
                    HasVocals = Has(row, "diff_vocals"),
                    HasKeys = Has(row, "diff_keys"),
                });
            }
            return charts;
        }

        private static bool Has(JToken row, string key)
        {
            var value = row[key];
            return value != null && value.Type is JTokenType.Integer or JTokenType.Float && (double) value >= 0;
        }

        public async Task DownloadAsync(EncoreChart chart, string destination, IProgress<double>? progress = null,
            CancellationToken token = default)
        {
            using var response = await _http.GetAsync(chart.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;

            string temp = destination + ".part";
            await using (var input = await response.Content.ReadAsStreamAsync())
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                {
                    await output.WriteAsync(buffer, 0, read, token);
                    done += read;
                    if (total > 0)
                        progress?.Report((double) done / total.Value);
                }
            }
            if (File.Exists(destination))
                File.Delete(destination);
            File.Move(temp, destination);
        }

        public void Dispose() => _http.Dispose();
    }
}
