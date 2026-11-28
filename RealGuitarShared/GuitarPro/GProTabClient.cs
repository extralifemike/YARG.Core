using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace RealGuitarShared
{
    public sealed class TabSiteEntry
    {
        public string Artist = string.Empty;
        public string ArtistSlug = string.Empty;
        /// <summary>Empty for an artist.</summary>
        public string Song = string.Empty;
        public string Url = string.Empty;

        public bool IsArtist => Song.Length == 0;
    }

    /// <summary>A tab's rating as shown on its own GProTab page ("4.5/5 - 12 votes").</summary>
    public sealed class TabRating
    {
        public double Score;
        public int Votes;
        public int Downloads;
        public DateTime Checked;

        public override string ToString() => Votes == 0
            ? "No votes"
            : $"{Score:0.#}/5 ({Votes} vote{(Votes == 1 ? "" : "s")})";
    }

    /// <summary>
    /// Browses GProTab.net (free Guitar Pro tabs) the way a person would: the A–Z artist index (read once and
    /// kept for two weeks) and one artist's song list at a time. Tab files themselves are downloaded by the
    /// user's browser, never by this client.
    /// </summary>
    public sealed class GProTabClient : IDisposable
    {
        public const string BASE = "https://gprotab.net";
        private static readonly string[] Letters =
            "09 a b c d e f g h i j k l m n o p q r s t u v w x y z".Split(' ');
        private static readonly TimeSpan CacheLife = TimeSpan.FromDays(14);
        private static readonly TimeSpan PoliteDelay = TimeSpan.FromMilliseconds(400);

        private readonly HttpClient _http;
        private readonly string _cachePath;
        private readonly string _ratingsPath;
        private List<TabSiteEntry>? _artists;
        private Dictionary<string, TabRating>? _ratings;

        public GProTabClient(string cacheFolder)
        {
            _cachePath = Path.Combine(cacheFolder, "gprotab-artists.json");
            _ratingsPath = Path.Combine(cacheFolder, "gprotab-ratings.json");
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) YARG-GuitarProLinker/1.0");
        }

        public void Dispose() => _http.Dispose();

        public static string SongUrl(string artistSlug, string songSlug) => $"{BASE}/en/tabs/{artistSlug}/{songSlug}";
        public static string ArtistUrl(string artistSlug) => $"{BASE}/en/tabs/{artistSlug}";
        public static string DownloadUrl(string songUrl) => songUrl + "?download";

        /// <summary>Every artist on the site (cached; the first time reads the 27 index pages).</summary>
        public async Task<List<TabSiteEntry>> GetArtistsAsync(IProgress<string>? progress, CancellationToken cancel)
        {
            if (_artists != null)
                return _artists;

            try
            {
                if (File.Exists(_cachePath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(_cachePath) < CacheLife)
                {
                    var cached = JsonConvert.DeserializeObject<List<TabSiteEntry>>(File.ReadAllText(_cachePath));
                    if (cached != null && cached.Count > 0)
                        return _artists = cached;
                }
            }
            catch (Exception)
            {
                // read it again
            }

            var artists = new Dictionary<string, TabSiteEntry>();
            for (int i = 0; i < Letters.Length; i++)
            {
                progress?.Report($"Reading GProTab's artist list ({i + 1} of {Letters.Length})...");
                string html = await GetAsync($"{BASE}/en/artists/{Letters[i]}", cancel);
                foreach (var entry in ParseArtists(html))
                    artists.TryAdd(entry.ArtistSlug, entry);
                await Task.Delay(PoliteDelay, cancel);
            }

            _artists = artists.Values.OrderBy(a => a.Artist, StringComparer.OrdinalIgnoreCase).ToList();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                File.WriteAllText(_cachePath, JsonConvert.SerializeObject(_artists));
            }
            catch (Exception)
            {
                // fine, just slower next time
            }
            return _artists;
        }

        /// <summary>The tabs listed on an artist's page.</summary>
        public async Task<List<TabSiteEntry>> GetSongsAsync(TabSiteEntry artist, CancellationToken cancel)
        {
            string html = await GetAsync(ArtistUrl(artist.ArtistSlug), cancel);
            return ParseSongs(html, artist);
        }

        /// <summary>A tab's rating if it was read in the last two weeks, without going to the site.</summary>
        public TabRating? CachedRating(string songUrl)
        {
            var ratings = Ratings();
            return ratings.TryGetValue(songUrl, out var rating) && DateTime.UtcNow - rating.Checked < CacheLife
                ? rating
                : null;
        }

        /// <summary>
        /// A tab's rating, read from its page (the artist list doesn't show ratings). Kept for two weeks; each
        /// page actually read is followed by the same pause as the artist index, so the site isn't hammered.
        /// </summary>
        public async Task<TabRating> GetRatingAsync(string songUrl, CancellationToken cancel)
        {
            var cached = CachedRating(songUrl);
            if (cached != null)
                return cached;

            string html = await GetAsync(songUrl, cancel);
            var rating = ParseRating(html);
            rating.Checked = DateTime.UtcNow;
            Ratings()[songUrl] = rating;
            SaveRatings();
            await Task.Delay(PoliteDelay, cancel);
            return rating;
        }

        private Dictionary<string, TabRating> Ratings()
        {
            if (_ratings != null)
                return _ratings;
            try
            {
                if (File.Exists(_ratingsPath))
                    _ratings = JsonConvert.DeserializeObject<Dictionary<string, TabRating>>(File.ReadAllText(_ratingsPath));
            }
            catch (Exception)
            {
                // start over
            }
            return _ratings ??= new Dictionary<string, TabRating>();
        }

        private void SaveRatings()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_ratingsPath)!);
                File.WriteAllText(_ratingsPath, JsonConvert.SerializeObject(_ratings));
            }
            catch (Exception)
            {
                // fine, read again next time
            }
        }

        /// <summary>Artists whose names contain every word of the query.</summary>
        public static List<TabSiteEntry> Search(IEnumerable<TabSiteEntry> artists, string query)
        {
            var words = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                return new List<TabSiteEntry>();
            return artists
                .Where(a => { string n = Normalize(a.Artist); return words.All(w => n.Contains(w)); })
                .OrderBy(a => Normalize(a.Artist).Length)
                .Take(200)
                .ToList();
        }

        /// <summary>The artist best matching a song's artist name (ignoring "The", punctuation and case), or null.</summary>
        public static TabSiteEntry? FindArtist(IEnumerable<TabSiteEntry> artists, string name)
        {
            string wanted = StripThe(Normalize(name));
            return artists.FirstOrDefault(a => StripThe(Normalize(a.Artist)) == wanted);
        }

        /// <summary>Songs whose titles share words with <paramref name="title"/>, best first.</summary>
        public static List<TabSiteEntry> RankSongs(IEnumerable<TabSiteEntry> songs, string title)
        {
            var wanted = Normalize(title).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            return songs
                .Select(s => (Song: s, Score: Normalize(s.Song).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Count(w => wanted.Contains(w))))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Song.Song, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Song)
                .ToList();
        }

        private async Task<string> GetAsync(string url, CancellationToken cancel)
        {
            using var response = await _http.GetAsync(url, cancel);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return string.Empty;
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }

        // ------------------------------------------------------------------------------------------------
        // Parsing (by link pattern, so small layout changes don't matter)

        private static readonly Regex Link = new(
            "<a\\b[^>]*?href\\s*=\\s*[\"'](?:https?://(?:www\\.)?gprotab\\.net)?/en/tabs/([^\"'?#]+)[\"'][^>]*>(.*?)</a>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        public static List<TabSiteEntry> ParseArtists(string html)
        {
            var list = new List<TabSiteEntry>();
            foreach (Match m in Link.Matches(html))
            {
                string path = m.Groups[1].Value.Trim('/');
                if (path.Length == 0 || path.Contains('/'))
                    continue;
                string text = Text(m.Groups[2].Value);
                if (text.Length == 0)
                    continue;
                list.Add(new TabSiteEntry { Artist = text, ArtistSlug = path, Url = ArtistUrl(path) });
            }
            return list;
        }

        public static List<TabSiteEntry> ParseSongs(string html, TabSiteEntry artist)
        {
            var list = new List<TabSiteEntry>();
            var seen = new HashSet<string>();
            foreach (Match m in Link.Matches(html))
            {
                var parts = m.Groups[1].Value.Trim('/').Split('/');
                if (parts.Length != 2 || !string.Equals(parts[0], artist.ArtistSlug, StringComparison.OrdinalIgnoreCase))
                    continue;
                string text = Text(m.Groups[2].Value);
                if (text.Length == 0 || !seen.Add(parts[1]))
                    continue;
                list.Add(new TabSiteEntry
                {
                    Artist = artist.Artist,
                    ArtistSlug = artist.ArtistSlug,
                    Song = text,
                    Url = SongUrl(artist.ArtistSlug, parts[1]),
                });
            }
            return list;
        }

        // "5/5 - 2 votes" and "Times downloaded 866", read from the page's text so markup changes don't matter
        private static readonly Regex RatingText = new(
            "(\\d+(?:[.,]\\d+)?)\\s*/\\s*5\\s*[-\u2013\u2014]\\s*(\\d[\\d,.]*)\\s*votes?", RegexOptions.IgnoreCase);
        private static readonly Regex DownloadsText = new(
            "times\\s+downloaded\\s*:?\\s*(\\d[\\d,.]*)", RegexOptions.IgnoreCase);

        public static TabRating ParseRating(string html)
        {
            var rating = new TabRating();
            string text = Text(html);
            var m = RatingText.Match(text);
            if (m.Success)
            {
                double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out rating.Score);
                int.TryParse(Regex.Replace(m.Groups[2].Value, "[,.]", ""), out rating.Votes);
            }
            var d = DownloadsText.Match(text);
            if (d.Success)
                int.TryParse(Regex.Replace(d.Groups[1].Value, "[,.]", ""), out rating.Downloads);
            return rating;
        }

        private static string Text(string html)
        {
            string text = Regex.Replace(html, "<[^>]*>", " ");
            text = WebUtility.HtmlDecode(text);
            return Regex.Replace(text, "\\s+", " ").Trim();
        }

        public static string Normalize(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (char c in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
            {
                var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
                if (category == System.Globalization.UnicodeCategory.NonSpacingMark || c == '\'' || c == '’')
                    continue;
                builder.Append(char.IsLetterOrDigit(c) ? c : ' ');
            }
            return Regex.Replace(builder.ToString(), "\\s+", " ").Trim();
        }

        private static string StripThe(string normalized) =>
            normalized.StartsWith("the ") ? normalized.Substring(4) : normalized;
    }
}
