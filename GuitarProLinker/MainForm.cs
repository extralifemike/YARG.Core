using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using RealGuitarShared;
using YARG.Core.Chart.RealGuitar.GuitarPro;

namespace GuitarProLinker
{
    /// <summary>
    /// Pick a song on the left, drop a Guitar Pro tab on the right (or find one on GProTab), choose which
    /// tracks are Lead, Rhythm and Bass, and create the Real Guitar chart.
    /// </summary>
    public sealed class MainForm : Form
    {
        private const string NOT_USED = "Not used";
        private const string DRUMS = "Drums (used for timing)";
        private static readonly string[] Roles = { NOT_USED, "Lead", "Rhythm", "Bass" };

        private readonly LinkerSettings _settings = LinkerSettings.Load();
        private readonly GProTabClient _site = new(LinkerSettings.Folder);

        // Songs
        private readonly TextBox _songsBox = new() { Width = 420 };
        private readonly TextBox _songFilter = new() { Dock = DockStyle.Top, PlaceholderText = "Filter by artist or title" };
        private readonly ListView _songList = NewList();
        private List<SongFolder> _songs = new();

        // Tab
        private readonly Label _tabLabel = new()
        {
            Dock = DockStyle.Top, Height = 56, TextAlign = ContentAlignment.MiddleCenter,
            BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(245, 248, 252),
            Text = "Drop a Guitar Pro file here (.gp, .gpx, .gp5, .gp4, .gp3), or click Open tab…",
        };
        private readonly DataGridView _trackGrid = new()
        {
            Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            EditMode = DataGridViewEditMode.EditOnEnter, BackgroundColor = SystemColors.Window,
        };
        private string? _tabPath;
        private GpSong? _tab;
        // A chart with its own timing (feedpak), loaded in place of a tab
        private ArrangementLinking.Loaded? _loaded;
        private List<TabTrackInfo> _tracks = new();

        // GProTab
        private readonly TextBox _siteSearch = new() { Width = 260, PlaceholderText = "Artist" };
        private readonly ListView _siteList = NewList();
        private readonly Label _siteStatus = new() { Dock = DockStyle.Bottom, Height = 38, ForeColor = Color.DimGray };
        private TabSiteEntry? _siteArtist;
        private FileSystemWatcher? _downloads;
        private DateTime _expectDownloadUntil = DateTime.MinValue;

        // Shared
        // Step 2's two pages (0 = the Guitar Pro tab, 1 = finding one on GProTab), switched by the buttons above them
        private readonly Panel[] _pages = new Panel[2];
        private readonly Button[] _pageButtons = new Button[2];
        private static readonly Color Accent = Color.FromArgb(0, 103, 192);
        private static readonly Color AccentDark = Color.FromArgb(0, 84, 158);
        private static readonly Color Idle = Color.FromArgb(228, 234, 243);
        private static readonly Color IdleBorder = Color.FromArgb(140, 160, 190);
        private readonly Button _create = new()
        {
            Text = "Create Real Guitar chart", Dock = DockStyle.Top, Height = 64, FlatStyle = FlatStyle.Flat,
            BackColor = Accent, ForeColor = Color.White, Font = new Font("Segoe UI", 11f, FontStyle.Bold),
            Cursor = Cursors.Hand,
        };
        private readonly TextBox _log = new()
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            BackColor = SystemColors.Window, Font = new Font("Consolas", 9f),
        };
        private CancellationTokenSource _siteCancel = new();
        private CancellationTokenSource _ratingsCancel = new();
        private bool _busy;

        public MainForm(string? startTab)
        {
            Text = "Guitar Pro Linker — Guitar Pro tabs as Real Guitar charts for YARG";
            Width = 1340;
            Height = 820;
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;

            BuildLayout();
            WireEvents();

            _songsBox.Text = _settings.SongsFolder;
            Shown += async (_, _) =>
            {
                await ScanSongsAsync();
                WatchDownloads();
                if (startTab != null && File.Exists(startTab))
                    LoadTab(startTab);
            };
        }

        private static ListView NewList() => new()
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false,
        };

        // ------------------------------------------------------------------------------------------------
        // Layout

        private void BuildLayout()
        {
            // Top: songs folder
            // Extra room underneath, so the folder line stands apart from the steps
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 54, Padding = new Padding(6, 8, 6, 14), WrapContents = false };
            var browse = new Button { Text = "Browse…", AutoSize = true };
            var rescan = new Button { Text = "Rescan", AutoSize = true };
            browse.Click += (_, _) => BrowseSongsFolder();
            rescan.Click += async (_, _) => await ScanSongsAsync();
            top.Controls.Add(new Label { Text = "Songs folder:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
            top.Controls.Add(_songsBox);
            top.Controls.Add(browse);
            top.Controls.Add(rescan);

            // Left: songs
            _songList.Columns.Add("Artist", 170);
            _songList.Columns.Add("Title", 200);
            _songList.Columns.Add("Real guitar", 90);
            var songGroup = new GroupBox { Text = "1. Pick the song", Dock = DockStyle.Fill, Padding = new Padding(6) };
            songGroup.Controls.Add(_songList);
            songGroup.Controls.Add(_songFilter);

            // Right, tab 1: the Guitar Pro file
            var open = new Button { Text = "Open tab…", AutoSize = true };
            open.Click += (_, _) => BrowseTab();
            var tabButtons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0) };
            tabButtons.Controls.Add(open);
            tabButtons.Controls.Add(new Label
            {
                AutoSize = true, Padding = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray,
                Text = "Choose which track plays which part. Drum tracks are used to line the tab up with the song.",
            });

            _trackGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Track", ReadOnly = true, FillWeight = 40 });
            _trackGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Tuning", ReadOnly = true, FillWeight = 30 });
            _trackGrid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Notes", ReadOnly = true, FillWeight = 12 });
            var roleColumn = new DataGridViewComboBoxColumn
            {
                HeaderText = "Use as", FillWeight = 30, FlatStyle = FlatStyle.Flat,
                DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
            };
            roleColumn.Items.AddRange(Roles);
            roleColumn.Items.Add(DRUMS);
            _trackGrid.Columns.Add(roleColumn);

            var tabPage = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
            tabPage.Controls.Add(_trackGrid);
            tabPage.Controls.Add(tabButtons);
            tabPage.Controls.Add(_tabLabel);

            // Right, tab 2: GProTab
            _siteList.Columns.Add("Artist", 200);
            _siteList.Columns.Add("Tab", 270);
            _siteList.Columns.Add("Rating", 140);
            var siteGo = new Button { Text = "Search", AutoSize = true };
            var siteForSong = new Button { Text = "Find tabs for the picked song", AutoSize = true };
            var siteOpen = new Button { Text = "Show this artist's tabs", AutoSize = true };
            var siteDownload = new Button { Text = "Download tab (opens your browser)", AutoSize = true };
            var sitePage = new Button { Text = "View page", AutoSize = true };
            siteGo.Click += async (_, _) => await SearchSiteAsync(_siteSearch.Text);
            siteForSong.Click += async (_, _) => await FindTabsForSongAsync();
            siteOpen.Click += async (_, _) => await OpenSelectedArtistAsync();
            siteDownload.Click += (_, _) => DownloadSelected();
            sitePage.Click += (_, _) =>
            {
                var entry = SelectedSiteEntry();
                if (entry != null) OpenInBrowser(entry.Url);
            };
            _siteSearch.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SearchSiteAsync(_siteSearch.Text); }
            };
            _siteList.DoubleClick += async (_, _) =>
            {
                var entry = SelectedSiteEntry();
                if (entry == null) return;
                if (entry.IsArtist) await OpenSelectedArtistAsync(); else DownloadSelected();
            };

            var siteTop = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(0, 4, 0, 0) };
            siteTop.Controls.Add(_siteSearch);
            siteTop.Controls.Add(siteGo);
            siteTop.Controls.Add(siteForSong);
            var siteBottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(0, 4, 0, 0) };
            siteBottom.Controls.Add(siteOpen);
            siteBottom.Controls.Add(siteDownload);
            siteBottom.Controls.Add(sitePage);
            _siteStatus.Text = "Free Guitar Pro tabs from GProTab.net. Downloaded tabs are picked up from your Downloads folder automatically.";

            var siteTab = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
            siteTab.Controls.Add(_siteList);
            siteTab.Controls.Add(siteBottom);
            siteTab.Controls.Add(_siteStatus);
            siteTab.Controls.Add(siteTop);

            // Step 2: two clear buttons choose the page (Find tabs first, then the tab itself)
            _pages[0] = tabPage;
            _pages[1] = siteTab;
            _pageButtons[0] = PageButton("Guitar Pro tab", 0);
            _pageButtons[1] = PageButton("Find tabs (GProTab)", 1);
            var pageBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(0, 2, 0, 0), WrapContents = false };
            pageBar.Controls.Add(_pageButtons[1]);
            pageBar.Controls.Add(_pageButtons[0]);
            var pageHost = new Panel { Dock = DockStyle.Fill };
            pageHost.Controls.Add(tabPage);
            pageHost.Controls.Add(siteTab);
            var tabGroup = new GroupBox { Text = "2. Get the Guitar Pro tab", Dock = DockStyle.Fill, Padding = new Padding(6) };
            tabGroup.Controls.Add(pageHost);
            tabGroup.Controls.Add(pageBar);
            ShowPage(0);

            var split = new SplitContainer { Dock = DockStyle.Fill };
            split.Panel1.Controls.Add(songGroup);
            split.Panel2.Controls.Add(tabGroup);

            // Step 3, to the right of step 2
            _create.FlatAppearance.BorderColor = AccentDark;
            _create.FlatAppearance.MouseOverBackColor = AccentDark;
            var createGroup = new GroupBox { Text = "3. Create", Dock = DockStyle.Right, Width = 230, Padding = new Padding(8) };
            createGroup.Controls.Add(new Label
            {
                Dock = DockStyle.Top, Height = 90, ForeColor = Color.DimGray, Padding = new Padding(0, 10, 0, 0),
                Text = "Lines the tab up with the song and saves the Real Guitar chart in the song's folder.",
            });
            createGroup.Controls.Add(_create);

            // Bottom: log
            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 200, Padding = new Padding(6, 4, 6, 6) };
            bottom.Controls.Add(_log);

            Controls.Add(split);
            Controls.Add(createGroup);
            Controls.Add(bottom);
            Controls.Add(top);

            // Only once the window has its size (setting it earlier throws)
            Load += (_, _) =>
            {
                try { split.SplitterDistance = Math.Min(470, Math.Max(200, split.Width / 2)); }
                catch (InvalidOperationException) { }
            };
        }

        private Button PageButton(string text, int index)
        {
            var button = new Button
            {
                Text = text, AutoSize = true, MinimumSize = new Size(0, 38), Padding = new Padding(12, 2, 12, 2),
                Margin = new Padding(0, 0, 8, 0), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                Cursor = Cursors.Hand,
            };
            button.Click += (_, _) => ShowPage(index);
            return button;
        }

        /// <summary>Shows one of step 2's pages and highlights its button.</summary>
        private void ShowPage(int index)
        {
            for (int i = 0; i < _pages.Length; i++)
            {
                bool shown = i == index;
                _pages[i].Visible = shown;
                var button = _pageButtons[i];
                button.BackColor = shown ? Accent : Idle;
                button.ForeColor = shown ? Color.White : Color.FromArgb(25, 35, 50);
                button.FlatAppearance.BorderColor = shown ? AccentDark : IdleBorder;
                button.FlatAppearance.MouseOverBackColor = shown ? AccentDark : Color.FromArgb(210, 222, 238);
            }
        }

        private void WireEvents()
        {
            _songFilter.TextChanged += (_, _) => FillSongList();
            _create.Click += async (_, _) => await CreateAsync();

            DragEnter += (_, e) =>
            {
                if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                    e.Effect = DragDropEffects.Copy;
            };
            DragDrop += (_, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
                    return;
                foreach (var path in paths)
                {
                    if (File.Exists(path) || ArrangementLinking.CanRead(path))
                        LoadTab(path);
                    else if (Directory.Exists(path))
                        SelectSongFolder(path);
                }
            };
            FormClosed += (_, _) =>
            {
                _settings.SongsFolder = _songsBox.Text.Trim();
                _settings.Save();
                _downloads?.Dispose();
                _ratingsCancel.Cancel();
                _site.Dispose();
            };
        }

        // ------------------------------------------------------------------------------------------------
        // Songs

        private void BrowseSongsFolder()
        {
            using var dialog = new FolderBrowserDialog { SelectedPath = _songsBox.Text, Description = "Your YARG / Clone Hero songs folder" };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _songsBox.Text = dialog.SelectedPath;
                _ = ScanSongsAsync();
            }
        }

        private async Task ScanSongsAsync()
        {
            string folder = _songsBox.Text.Trim();
            if (!Directory.Exists(folder))
            {
                Log($"Songs folder not found: {folder}. Pick it with Browse…");
                return;
            }
            Log($"Scanning {folder}…");
            _songs = await Task.Run(() => SongLibrary.Scan(new[] { folder })
                .Where(s => GuitarProLinking.FindChart(s.Path) != null)
                .OrderBy(s => s.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
                .ToList());
            _settings.SongsFolder = folder;
            _settings.Save();
            FillSongList();
            Log($"{_songs.Count} songs with a chart.");
        }

        private void FillSongList()
        {
            string filter = GProTabClient.Normalize(_songFilter.Text);
            var words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? selected = SelectedSong()?.Path;

            _songList.BeginUpdate();
            _songList.Items.Clear();
            foreach (var song in _songs)
            {
                string text = GProTabClient.Normalize(song.Artist + " " + song.Title);
                if (words.Any(w => !text.Contains(w)))
                    continue;
                var item = new ListViewItem(new[] { song.Artist, song.Title, LinkKind(song.Path) }) { Tag = song };
                _songList.Items.Add(item);
                if (song.Path == selected)
                    item.Selected = true;
            }
            _songList.EndUpdate();
        }

        private static string LinkKind(string folder)
        {
            string? source = GuitarProLinking.ExistingSource(folder);
            if (source == null) return "";
            if (source.Equals(GuitarProLinking.ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase)) return "Tab";
            return source.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase) ? "CDLC" : "Linked";
        }

        /// <summary>Refreshes one song's "Real guitar" column without rebuilding the list.</summary>
        private void UpdateSongRow(SongFolder song)
        {
            foreach (ListViewItem item in _songList.Items)
            {
                if (item.Tag == song)
                {
                    item.SubItems[2].Text = LinkKind(song.Path);
                    break;
                }
            }
        }

                private SongFolder? SelectedSong() =>
            _songList.SelectedItems.Count > 0 ? _songList.SelectedItems[0].Tag as SongFolder : null;

        private void SelectSongFolder(string folder)
        {
            var song = _songs.FirstOrDefault(s => string.Equals(s.Path, folder, StringComparison.OrdinalIgnoreCase));
            if (song == null)
            {
                var ini = Path.Combine(folder, "song.ini");
                song = File.Exists(ini) ? SongLibrary.ReadSongIni(ini) : null;
                if (song == null || GuitarProLinking.FindChart(folder) == null)
                {
                    Log($"{folder} isn't a song folder with a chart.");
                    return;
                }
                _songs.Add(song);
            }
            _songFilter.Text = string.Empty;
            FillSongList();
            foreach (ListViewItem item in _songList.Items)
            {
                if (item.Tag == song)
                {
                    item.Selected = true;
                    item.EnsureVisible();
                }
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Tab

        private void BrowseTab()
        {
            using var dialog = new OpenFileDialog
            {
                Filter = "Guitar Pro tabs and feedpaks|*.gp;*.gpx;*.gp5;*.gp4;*.gp3;*.feedpak|All files|*.*",
                InitialDirectory = Directory.Exists(_settings.DownloadsFolder) ? _settings.DownloadsFolder : "",
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                LoadTab(dialog.FileName);
        }

        private void LoadTab(string path)
        {
            if (ArrangementLinking.CanRead(path))
            {
                LoadArrangements(path);
                return;
            }
            try
            {
                var song = GuitarProFile.Load(path);
                _tab = song;
                _loaded = null;
                _tabPath = path;
                _tracks = GuitarProLinking.DescribeTracks(song);
                _tabLabel.Text = $"{Path.GetFileName(path)}\n" +
                    (song.Title.Length > 0 ? song.Title : "(untitled)") + (song.Artist.Length > 0 ? " — " + song.Artist : "") +
                    $", {song.MasterBars.Count} bars, {song.Tracks.Count} tracks";

                _trackGrid.Rows.Clear();
                foreach (var t in _tracks)
                {
                    int row = _trackGrid.Rows.Add(t.Name, t.Tuning, t.Notes, t.IsPercussion ? DRUMS : RoleText(t.Role));
                    if (t.IsPercussion)
                        _trackGrid.Rows[row].Cells[3].ReadOnly = true;
                }
                ShowPage(0);
                Log($"Opened {Path.GetFileName(path)}: " + string.Join(", ",
                    _tracks.Where(t => t.Role != TabRole.None).Select(t => $"{t.Role} = \"{t.Name}\"")));

                // Point the song list at a likely match
                if (SelectedSong() == null && song.Title.Length > 0)
                    _songFilter.Text = song.Title;
            }
            catch (Exception ex)
            {
                Log($"Couldn't open {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        /// <summary>A chart that has its own timing (a feedpak): its parts go in the same track list.</summary>
        private void LoadArrangements(string path)
        {
            try
            {
                var loaded = ArrangementLinking.Load(path);
                _loaded = loaded;
                _tab = null;
                _tabPath = path;
                _tracks = ArrangementLinking.Describe(loaded);
                _tabLabel.Text = $"{Path.GetFileName(path.TrimEnd('\\', '/'))}\n" +
                    (loaded.Title.Length > 0 ? loaded.Title : "(untitled)") + (loaded.Artist.Length > 0 ? " — " + loaded.Artist : "") +
                    $", {loaded.Arrangements.Count} parts";

                _trackGrid.Rows.Clear();
                foreach (var t in _tracks)
                    _trackGrid.Rows.Add(t.Name, t.Tuning, t.Notes, RoleText(t.Role));
                ShowPage(0);
                Log($"Opened {Path.GetFileName(path.TrimEnd('\\', '/'))}: " + string.Join(", ",
                    _tracks.Where(t => t.Role != TabRole.None).Select(t => $"{t.Role} = \"{t.Name}\"")));
                foreach (var warning in loaded.Warnings) Log("Note: " + warning);

                if (SelectedSong() == null && loaded.Title.Length > 0)
                    _songFilter.Text = loaded.Title;
            }
            catch (Exception ex)
            {
                Log($"Couldn't open {Path.GetFileName(path.TrimEnd('\\', '/'))}: {ex.Message}");
            }
        }

        private static string RoleText(TabRole role) => role == TabRole.None ? NOT_USED : role.ToString();

        /// <summary>Reads the roles back from the grid; a part can only be used once.</summary>
        private bool ReadRoles()
        {
            var used = new HashSet<TabRole>();
            for (int i = 0; i < _tracks.Count && i < _trackGrid.Rows.Count; i++)
            {
                string value = _trackGrid.Rows[i].Cells[3].Value as string ?? NOT_USED;
                var role = value switch
                {
                    "Lead" => TabRole.Lead,
                    "Rhythm" => TabRole.Rhythm,
                    "Bass" => TabRole.Bass,
                    _ => TabRole.None,
                };
                if (role != TabRole.None && !used.Add(role))
                {
                    Log($"Only one track can be {role}.");
                    return false;
                }
                _tracks[i].Role = _tracks[i].IsPercussion ? TabRole.None : role;
            }
            return true;
        }

        // ------------------------------------------------------------------------------------------------
        // Create

        private async Task CreateAsync()
        {
            if (_busy) return;
            var song = SelectedSong();
            if (song == null) { Log("Pick the song on the left first."); return; }
            if ((_tab == null && _loaded == null) || _tabPath == null) { Log("Open or drop a Guitar Pro tab first."); return; }
            if (!_trackGrid.EndEdit() || !ReadRoles()) return;

            string? existing = GuitarProLinking.ExistingSource(song.Path);
            if (existing != null && !existing.Equals(GuitarProLinking.ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase))
            {
                var answer = MessageBox.Show(this,
                    $"\"{song.Title}\" is already linked to {Path.GetFileName(existing)}.\n\nReplace that link with this tab? " +
                    "(The old link file is kept as realguitar.json.before-tab.)",
                    "Replace link?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) return;
            }

            SetBusy(true);
            try
            {
                Log($"Lining \"{Path.GetFileName(_tabPath)}\" up with {song.Artist} — {song.Title}…");
                var tab = _tab;
                var loaded = _loaded;
                var path = _tabPath;
                var tracks = _tracks;
                TabLinkResult Run(bool saveAnyway) => loaded != null
                    ? ArrangementLinking.Link(song.Path, loaded, tracks, saveAnyway)
                    : GuitarProLinking.Link(song.Path, path, tab!, tracks, saveAnyway);
                var result = await Task.Run(() => Run(false));
                if (!result.Saved && result.Confidence is double confidence && confidence < result.GoodConfidence)
                {
                    ShowResult(result);
                    var answer = MessageBox.Show(this,
                        $"It lines up with this song's chart with only {confidence:P0} confidence. It may be a " +
                        "different version of the song, or a very different arrangement.\n\nSave it anyway?",
                        "Doesn't line up well", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (answer != DialogResult.Yes) return;
                    result = await Task.Run(() => Run(true));
                }
                ShowResult(result);
                UpdateSongRow(song); // just this row, so the list keeps its scroll position
            }
            catch (Exception ex)
            {
                Log($"Something went wrong: {ex.Message}");
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void ShowResult(TabLinkResult result)
        {
            foreach (var line in result.Report) Log(line);
            foreach (var line in result.Warnings) Log("Note: " + line);
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _create.Enabled = !busy;
            _create.BackColor = busy ? Color.FromArgb(150, 170, 195) : Accent;
            UseWaitCursor = busy;
        }

        // ------------------------------------------------------------------------------------------------
        // GProTab

        private async Task<List<TabSiteEntry>?> ArtistsAsync()
        {
            try
            {
                var progress = new Progress<string>(s => _siteStatus.Text = s);
                var artists = await _site.GetArtistsAsync(progress, _siteCancel.Token);
                _siteStatus.Text = $"{artists.Count} artists on GProTab. Double-click an artist to see their tabs, or a tab to download it.";
                return artists;
            }
            catch (Exception ex)
            {
                _siteStatus.Text = $"Couldn't reach GProTab: {ex.Message}";
                return null;
            }
        }

        private async Task SearchSiteAsync(string query)
        {
            var artists = await ArtistsAsync();
            if (artists == null) return;
            var found = GProTabClient.Search(artists, query);
            ShowSiteEntries(found);
            if (found.Count == 0)
                _siteStatus.Text = $"No artist matching \"{query}\" on GProTab.";
        }

        private async Task FindTabsForSongAsync()
        {
            var song = SelectedSong();
            if (song == null) { _siteStatus.Text = "Pick a song on the left first."; return; }
            ShowPage(1);
            var artists = await ArtistsAsync();
            if (artists == null) return;

            var artist = GProTabClient.FindArtist(artists, song.Artist);
            if (artist == null)
            {
                _siteSearch.Text = song.Artist;
                await SearchSiteAsync(song.Artist);
                return;
            }
            await ShowArtistAsync(artist, song.Title);
        }

        private async Task OpenSelectedArtistAsync()
        {
            var entry = SelectedSiteEntry();
            if (entry == null) return;
            if (!entry.IsArtist) { OpenInBrowser(entry.Url); return; }
            await ShowArtistAsync(entry, null);
        }

        private async Task ShowArtistAsync(TabSiteEntry artist, string? title)
        {
            try
            {
                _siteStatus.Text = $"Reading {artist.Artist}'s tabs…";
                var songs = await _site.GetSongsAsync(artist, _siteCancel.Token);
                if (title != null)
                    songs = GProTabClient.RankSongs(songs, title);
                _siteArtist = artist;
                ShowSiteEntries(songs);
                _siteStatus.Text = songs.Count == 0
                    ? $"No tabs found for {artist.Artist}."
                    : $"{songs.Count} tabs by {artist.Artist}. Pick one and click Download (or double-click).";
            }
            catch (Exception ex)
            {
                _siteStatus.Text = $"Couldn't read {artist.Artist}'s page: {ex.Message}";
            }
        }

        private void ShowSiteEntries(List<TabSiteEntry> entries)
        {
            _siteList.BeginUpdate();
            _siteList.Items.Clear();
            foreach (var e in entries)
            {
                string rating = e.IsArtist ? "" : _site.CachedRating(e.Url)?.ToString() ?? "…";
                _siteList.Items.Add(new ListViewItem(new[] { e.Artist, e.IsArtist ? "(show tabs)" : e.Song, rating }) { Tag = e });
            }
            if (_siteList.Items.Count > 0)
                _siteList.Items[0].Selected = true;
            _siteList.EndUpdate();
            _ = LoadRatingsAsync(entries);
        }

        /// <summary>Fills in the Rating column one tab at a time (each needs its own page); stops when the list changes.</summary>
        private async Task LoadRatingsAsync(List<TabSiteEntry> entries)
        {
            _ratingsCancel.Cancel();
            var cancel = new CancellationTokenSource();
            _ratingsCancel = cancel;

            int failures = 0;
            foreach (var entry in entries)
            {
                if (cancel.IsCancellationRequested || entry.IsArtist || _site.CachedRating(entry.Url) != null)
                    continue;
                string text;
                try
                {
                    text = (await _site.GetRatingAsync(entry.Url, cancel.Token)).ToString();
                    failures = 0;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    text = "—";
                    if (++failures >= 3) return; // the site isn't answering; leave the rest
                }
                if (cancel.IsCancellationRequested)
                    return;
                foreach (ListViewItem item in _siteList.Items)
                {
                    if (item.Tag == entry)
                    {
                        item.SubItems[2].Text = text;
                        break;
                    }
                }
            }
        }

        private TabSiteEntry? SelectedSiteEntry() =>
            _siteList.SelectedItems.Count > 0 ? _siteList.SelectedItems[0].Tag as TabSiteEntry : null;

        private void DownloadSelected()
        {
            var entry = SelectedSiteEntry();
            if (entry == null) return;
            if (entry.IsArtist) { _ = ShowArtistAsync(entry, null); return; }

            _expectDownloadUntil = DateTime.Now.AddMinutes(10);
            OpenInBrowser(GProTabClient.DownloadUrl(entry.Url));
            _siteStatus.Text = $"Downloading \"{entry.Song}\" in your browser. It'll open here when it lands in {_settings.DownloadsFolder}.";
        }

        private static void OpenInBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // nothing more we can do
            }
        }

        /// <summary>Picks up Guitar Pro files that arrive in the Downloads folder after a Download click.</summary>
        private void WatchDownloads()
        {
            if (!Directory.Exists(_settings.DownloadsFolder))
                return;
            try
            {
                _downloads = new FileSystemWatcher(_settings.DownloadsFolder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = true,
                };
                _downloads.Created += (_, e) => OnDownloaded(e.FullPath);
                _downloads.Renamed += (_, e) => OnDownloaded(e.FullPath);
            }
            catch (Exception ex)
            {
                Log($"Can't watch the Downloads folder ({ex.Message}); open downloaded tabs with Open tab….");
            }
        }

        private void OnDownloaded(string path)
        {
            if (DateTime.Now > _expectDownloadUntil ||
                !(GuitarProFile.HasGuitarProExtension(path) || path.EndsWith(".feedpak", StringComparison.OrdinalIgnoreCase)))
                return;
            _expectDownloadUntil = DateTime.MinValue;
            BeginInvoke(new Action(async () =>
            {
                // The browser may still be writing it
                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(300);
                    try
                    {
                        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read)) { }
                        break;
                    }
                    catch (IOException)
                    {
                    }
                }
                Log($"Downloaded {Path.GetFileName(path)}.");
                LoadTab(path);
            }));
        }

        // ------------------------------------------------------------------------------------------------

        private void Log(string line)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Log(line)));
                return;
            }
            _log.AppendText(line + Environment.NewLine);
        }
    }
}
