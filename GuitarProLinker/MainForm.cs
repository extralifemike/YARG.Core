using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using RealGuitarShared;
using YARG.Core.Chart.RealGuitar;
using YARG.Core.Chart.RealGuitar.GuitarPro;

namespace GuitarProLinker
{
    /// <summary>
    /// Pick a song on the left, drop a Guitar Pro tab or other chart on the right (or find one), choose which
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
        private readonly TextBox _songFilter = new() { Dock = DockStyle.Fill, PlaceholderText = "Filter by artist or title" };
        // Which songs to list, by the kind of Real Guitar chart they have
        private static readonly string[] SongKinds = { "All songs", "Guitar Pro", "Other", "No chart yet" };
        private readonly ComboBox _songKind = new() { Dock = DockStyle.Right, Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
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
        // An other chart (with its own timing), loaded in place of a tab
        private ArrangementLinking.Loaded? _loaded;
        private List<TabTrackInfo> _tracks = new();

        // GProTab
        private readonly TextBox _siteSearch = new() { Width = 260, PlaceholderText = "Artist" };
        private readonly ListView _siteList = NewList();
        private readonly Label _siteStatus = new() { Dock = DockStyle.Bottom, Height = 38, ForeColor = Color.DimGray };
        private TabSiteEntry? _siteArtist;
        private FileSystemWatcher? _downloads;
        private DateTime _expectDownloadUntil = DateTime.MinValue;

        // Other charts (FeedForge, Ignition), browsed in your web browser
        private readonly TextBox _chartSearch = new() { Width = 260, PlaceholderText = "Artist or song" };
        private readonly Label _songChartsLabel = new()
        {
            Dock = DockStyle.Top, Height = 30, Padding = new Padding(2, 10, 0, 0), ForeColor = Color.DimGray,
        };
        private readonly Dictionary<ChartSite, Button> _songChartButtons = new();
        // Under the song list: shows as soon as a song is highlighted
        // Step 3: which of the song's charts YARG uses, when it has more than one
        private readonly ComboBox _chartChoice = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Panel _chartChoicePanel = new() { Dock = DockStyle.Top, Height = 64, Visible = false, Padding = new Padding(0, 8, 0, 0) };
        private bool _fillingChoices;
        private readonly Button _findChartsForSong = new() { Dock = DockStyle.Bottom, Height = 34, Visible = false };

        // Shared
        // Step 2's pages, switched by the buttons above them. Guitar Pro: 0 = the tab, 1 = finding one on GProTab.
        // Other charts: 2 = the chart (the same page as 0), 3 = finding one on FeedForge or Ignition.
        private readonly Panel[] _pages = new Panel[4];
        private readonly Button[] _pageButtons = new Button[4];
        private readonly Button _openButton = new() { Text = "Open tab…", AutoSize = true };
        private bool _otherMode;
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
            Text = "Guitar Pro Linker — Guitar Pro tabs and other charts as Real Guitar charts for YARG";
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
            _songKind.Items.AddRange(SongKinds);
            _songKind.SelectedItem = SongKinds.Contains(_settings.SongKind) ? _settings.SongKind : SongKinds[0];
            var filterRow = new Panel { Dock = DockStyle.Top, Height = 26 };
            filterRow.Controls.Add(_songFilter);
            filterRow.Controls.Add(_songKind);
            _findChartsForSong.Click += (_, _) => ShowPage(3);
            _songList.SelectedIndexChanged += (_, _) =>
            {
                UpdateSongChartButtons();
                RefreshChartChoices();
            };
            songGroup.Controls.Add(_songList);
            songGroup.Controls.Add(filterRow);
            songGroup.Controls.Add(_findChartsForSong);

            // Right, tab 1: the Guitar Pro file
            _openButton.Click += (_, _) => BrowseTab();
            var tabButtons = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(0, 4, 0, 0) };
            tabButtons.Controls.Add(_openButton);
            tabButtons.Controls.Add(new Label
            {
                AutoSize = true, Padding = new Padding(6, 6, 0, 0), ForeColor = Color.DimGray,
                Text = "Choose which track plays which part. Drum tracks are used to line a tab up with the song.",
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

            // Right, page 4: other charts on FeedForge and Ignition (in the browser)
            var chartPage = BuildChartPage();

            // Step 2: a Guitar Pro section and an Other Charts section, each with its two pages
            _pages[0] = tabPage;
            _pages[1] = siteTab;
            _pages[2] = tabPage;
            _pages[3] = chartPage;
            _pageButtons[0] = PageButton("Guitar Pro tab", 0);
            _pageButtons[1] = PageButton("Find tabs (GProTab)", 1);
            _pageButtons[2] = PageButton("Other chart", 2);
            _pageButtons[3] = PageButton("Find charts", 3);
            var gpRow = SectionRow("Guitar Pro", _pageButtons[1], _pageButtons[0]);
            var otherRow = SectionRow("Other charts", _pageButtons[3], _pageButtons[2]);
            var pageHost = new Panel { Dock = DockStyle.Fill };
            pageHost.Controls.Add(tabPage);
            pageHost.Controls.Add(siteTab);
            pageHost.Controls.Add(chartPage);
            var tabGroup = new GroupBox { Text = "2. Get the chart", Dock = DockStyle.Fill, Padding = new Padding(6) };
            tabGroup.Controls.Add(pageHost);
            tabGroup.Controls.Add(otherRow);
            tabGroup.Controls.Add(gpRow);
            ShowPage(0);

            var split = new SplitContainer { Dock = DockStyle.Fill };
            split.Panel1.Controls.Add(songGroup);
            split.Panel2.Controls.Add(tabGroup);

            // Step 3, to the right of step 2
            _create.FlatAppearance.BorderColor = AccentDark;
            _create.FlatAppearance.MouseOverBackColor = AccentDark;
            var createGroup = new GroupBox { Text = "3. Create", Dock = DockStyle.Right, Width = 230, Padding = new Padding(8) };
            _chartChoicePanel.Controls.Add(_chartChoice);
            _chartChoicePanel.Controls.Add(new Label
            {
                Dock = DockStyle.Top, Height = 24, Text = "Linked chart (what YARG uses):",
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            });
            _chartChoice.SelectedIndexChanged += (_, _) => UseChosenChart();
            createGroup.Controls.Add(_chartChoicePanel);
            createGroup.Controls.Add(new Label
            {
                Dock = DockStyle.Top, Height = 90, ForeColor = Color.DimGray, Padding = new Padding(0, 10, 0, 0),
                Text = "Lines the tab or chart up with the song and saves the Real Guitar chart in the song's folder.",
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

        /// <summary>One section of step 2: its name, then its page buttons.</summary>
        private static FlowLayoutPanel SectionRow(string name, params Button[] buttons)
        {
            var row = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(0, 2, 0, 0), WrapContents = false };
            row.Controls.Add(new Label
            {
                Text = name, Width = 110, Height = 38, TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold), ForeColor = Color.FromArgb(60, 70, 85),
            });
            foreach (var button in buttons)
                row.Controls.Add(button);
            return row;
        }

        /// <summary>Shows one of step 2's pages and highlights its button.</summary>
        private void ShowPage(int index)
        {
            var shown = _pages[index];
            foreach (var page in _pages.Distinct())
                page.Visible = page == shown;
            for (int i = 0; i < _pageButtons.Length; i++)
            {
                bool on = i == index;
                var button = _pageButtons[i];
                button.BackColor = on ? Accent : Idle;
                button.ForeColor = on ? Color.White : Color.FromArgb(25, 35, 50);
                button.FlatAppearance.BorderColor = on ? AccentDark : IdleBorder;
                button.FlatAppearance.MouseOverBackColor = on ? AccentDark : Color.FromArgb(210, 222, 238);
            }

            if (index == 0 || index == 2)
            {
                _otherMode = index == 2;
                _openButton.Text = _otherMode ? "Open chart…" : "Open tab…";
                if (_tab == null && _loaded == null)
                {
                    _tabLabel.Text = _otherMode
                        ? "Drop an other chart here, or click Open chart…"
                        : "Drop a Guitar Pro file here (.gp, .gpx, .gp5, .gp4, .gp3), or click Open tab…";
                }
            }
        }

        private void WireEvents()
        {
            _songFilter.TextChanged += (_, _) => FillSongList();
            _songKind.SelectedIndexChanged += (_, _) =>
            {
                _settings.SongKind = _songKind.SelectedItem as string ?? SongKinds[0];
                FillSongList();
            };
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
                    // A .sng or CON song from the list: pick it rather than reading it as a tab
                    var packed = _songs.FirstOrDefault(s => s.Kind != SongKind.Folder &&
                        string.Equals(s.SourceFile, path, StringComparison.OrdinalIgnoreCase));
                    if (packed != null)
                        SelectSongFolder(packed.Path);
                    else if (File.Exists(path) || ArrangementLinking.CanRead(path))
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
                .Where(s => s.HasChart)
                .OrderBy(s => s.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
                .ToList());
            _settings.SongsFolder = folder;
            _settings.Save();
            FillSongList();
            int sng = _songs.Count(s => s.Kind == SongKind.Sng);
            int con = _songs.Count(s => s.Kind == SongKind.Con);
            Log(sng + con == 0 ? $"{_songs.Count} songs." :
                $"{_songs.Count} songs ({sng} .sng files, {con} from Rock Band CON packages).");
        }

        private void FillSongList()
        {
            string filter = GProTabClient.Normalize(_songFilter.Text);
            var words = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string? selected = SelectedSong()?.Path;
            string kindFilter = _songKind.SelectedItem as string ?? SongKinds[0];

            _songList.BeginUpdate();
            _songList.Items.Clear();
            foreach (var song in _songs)
            {
                string text = GProTabClient.Normalize(song.Artist + " " + song.Title);
                if (words.Any(w => !text.Contains(w)))
                    continue;
                string kind = LinkKind(song.Path);
                if (kindFilter != SongKinds[0] && (kindFilter == SongKinds[3] ? kind.Length > 0 : kind != kindFilter))
                    continue;
                var item = new ListViewItem(new[] { song.Artist, song.Title, kind }) { Tag = song };
                _songList.Items.Add(item);
                if (song.Path == selected)
                    item.Selected = true;
            }
            _songList.EndUpdate();
        }

        /// <summary>"Guitar Pro" or "Other" for the kind of Real Guitar chart a song has; empty if none.</summary>
        private static string LinkKind(string folder)
        {
            string? source = GuitarProLinking.ExistingSource(folder);
            if (source == null) return "";
            if (!source.Equals(GuitarProLinking.ARRANGEMENT_FILE, StringComparison.OrdinalIgnoreCase)) return "Other";
            string? madeFrom = RealGuitarArrangementFile.ReadSource(Path.Combine(folder, GuitarProLinking.ARRANGEMENT_FILE));
            return RealGuitarArrangementFile.IsGuitarProSource(madeFrom) ? "Guitar Pro" : "Other";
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
                song.HasChart = true;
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
                Filter = _otherMode
                    ? "Other charts|*.feedpak;*.psarc;*.zip|All files|*.*"
                    : "Guitar Pro tabs|*.gp;*.gpx;*.gp5;*.gp4;*.gp3|All files|*.*",
                InitialDirectory = Directory.Exists(_settings.DownloadsFolder) ? _settings.DownloadsFolder : "",
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                LoadTab(dialog.FileName);
        }

        private void LoadTab(string path)
        {
            // A zip holding an other chart: take the chart out first
            if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !ArrangementLinking.CanRead(path))
            {
                string? inner = ExtractChart(path);
                if (inner == null) { Log($"{Path.GetFileName(path)} has no chart inside it."); return; }
                path = inner;
            }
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

        /// <summary>An other chart (it has its own timing): its parts go in the same track list.</summary>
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
                ShowPage(2);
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
            if ((_tab == null && _loaded == null) || _tabPath == null) { Log("Open or drop a Guitar Pro tab or other chart first."); return; }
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

            // Keep the chart the song has now, so it can still be chosen afterwards
            ChartChoices.RememberCurrent(song.Path);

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
                if (result.Saved)
                    ChartChoices.RememberCurrent(song.Path);
                UpdateSongRow(song); // just this row, so the list keeps its scroll position
                RefreshChartChoices();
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

        /// <summary>Shows the "Linked chart" choice when the picked song has more than one chart.</summary>
        private void RefreshChartChoices()
        {
            var song = SelectedSong();
            var choices = song == null ? new List<ChartChoices.Choice>() : ChartChoices.List(song.Path);
            _fillingChoices = true;
            _chartChoice.Items.Clear();
            foreach (var choice in choices)
            {
                _chartChoice.Items.Add(new ChoiceItem(choice));
                if (choice.InUse)
                    _chartChoice.SelectedIndex = _chartChoice.Items.Count - 1;
            }
            _fillingChoices = false;
            _chartChoicePanel.Visible = choices.Count > 1;
        }

        private void UseChosenChart()
        {
            if (_fillingChoices || _busy) return;
            var song = SelectedSong();
            if (song == null || _chartChoice.SelectedItem is not ChoiceItem item || item.Choice.InUse) return;
            try
            {
                ChartChoices.Use(song.Path, item.Choice);
                Log($"{song.Artist} — {song.Title} now uses its {item.Choice.Label}. Restart YARG (or rescan) to play it.");
            }
            catch (Exception ex)
            {
                Log($"Couldn't switch charts: {ex.Message}");
            }
            UpdateSongRow(song);
            RefreshChartChoices();
        }

        private sealed class ChoiceItem
        {
            public readonly ChartChoices.Choice Choice;
            public ChoiceItem(ChartChoices.Choice choice) => Choice = choice;
            public override string ToString() => Choice.Label;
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
                !(GuitarProFile.HasGuitarProExtension(path) || path.EndsWith(".feedpak", StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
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

        // ------------------------------------------------------------------------------------------------
        // Other charts (FeedForge, Ignition): browsed in your web browser

        private Panel BuildChartPage()
        {
            var intro = new Label
            {
                Dock = DockStyle.Top, Height = 64, Padding = new Padding(2, 4, 2, 0), ForeColor = Color.FromArgb(40, 50, 65),
                Font = new Font("Segoe UI", 10f),
                Text = "Other charts are downloaded in your web browser: sign in on the site and download the chart. " +
                       "The Linker opens it by itself when it lands in your Downloads folder, or drop it here.",
            };

            // Big, obvious buttons for each site
            var browseRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
            foreach (var site in ChartSite.All)
            {
                var button = BigButton($"Browse {site.Name}");
                button.Click += (_, _) => Browse(site.Home);
                browseRow.Controls.Add(button);
            }

            // The highlighted song, on each site
            _songChartsLabel.Text = "Highlight a song on the left to look for it on each site.";
            var songRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62, Padding = new Padding(0, 4, 0, 0), WrapContents = false };
            foreach (var site in ChartSite.All)
            {
                var button = BigButton(string.Empty);
                button.Visible = false;
                button.Click += (_, _) =>
                {
                    var song = SelectedSong();
                    if (song != null) Browse(site.SearchUrl(song.Title));
                };
                _songChartButtons[site] = button;
                songRow.Controls.Add(button);
            }

            // Or any search
            var go = new Button { Text = "Search both sites", AutoSize = true };
            go.Click += (_, _) => SearchBothSites(_chartSearch.Text);
            _chartSearch.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SearchBothSites(_chartSearch.Text); }
            };
            var searchRow = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(0, 8, 0, 0) };
            searchRow.Controls.Add(_chartSearch);
            searchRow.Controls.Add(go);

            var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
            panel.Controls.Add(searchRow);
            panel.Controls.Add(songRow);
            panel.Controls.Add(_songChartsLabel);
            panel.Controls.Add(browseRow);
            panel.Controls.Add(intro);
            UpdateSongChartButtons();
            return panel;
        }

        private static Button BigButton(string text)
        {
            var button = new Button
            {
                Text = text, AutoSize = true, MinimumSize = new Size(220, 50), Padding = new Padding(14, 4, 14, 4),
                Margin = new Padding(0, 0, 12, 0), FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
                Font = new Font("Segoe UI", 11f, FontStyle.Bold), Cursor = Cursors.Hand,
            };
            button.FlatAppearance.BorderColor = AccentDark;
            button.FlatAppearance.MouseOverBackColor = AccentDark;
            return button;
        }

        /// <summary>Shows the "find this song" buttons as soon as a song is highlighted.</summary>
        private void UpdateSongChartButtons()
        {
            var song = SelectedSong();
            _findChartsForSong.Visible = song != null;
            if (song != null)
                _findChartsForSong.Text = $"Find charts for “{song.Title}”";
            _songChartsLabel.Text = song == null
                ? "Highlight a song on the left to look for it on each site."
                : $"{song.Artist} — {song.Title}:";
            foreach (var pair in _songChartButtons)
            {
                pair.Value.Visible = song != null;
                if (song != null)
                    pair.Value.Text = $"Find “{song.Title}” on {pair.Key.Name}";
            }
        }

        private void SearchBothSites(string query)
        {
            query = query.Trim();
            if (query.Length == 0) return;
            foreach (var site in ChartSite.All)
                Browse(site.SearchUrl(query));
        }

        /// <summary>Opens a site in the browser and watches Downloads for the chart for a while.</summary>
        private void Browse(string url)
        {
            _expectDownloadUntil = DateTime.Now.AddMinutes(30);
            OpenInBrowser(url);
            Log($"Opened {new Uri(url).Host} in your browser. A chart you download there opens here by itself.");
        }

        /// <summary>Takes the first chart out of a zip, next to the zip. Null if there isn't one.</summary>
        private string? ExtractChart(string zipPath)
        {
            try
            {
                using var zip = ZipFile.OpenRead(zipPath);
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.Name.EndsWith(".psarc", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.EndsWith(".feedpak", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return null;
                string target = Path.Combine(Path.GetDirectoryName(zipPath) ?? ".", entry.Name);
                if (!File.Exists(target))
                    entry.ExtractToFile(target);
                return target;
            }
            catch (Exception ex)
            {
                Log($"Couldn't open {Path.GetFileName(zipPath)}: {ex.Message}");
                return null;
            }
        }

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
