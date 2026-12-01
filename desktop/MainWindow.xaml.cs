using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace YouTubeMusicDownloader.Desktop;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly ObservableCollection<SongRow> songs = [];
    private readonly BackendClient backend = new();
    private readonly Wpf.Ui.SnackbarService notifications = new();
    private ListCollectionView? view;
    private ListCollectionView? downloadView;
    private readonly HashSet<string> downloadSession = [];
    private readonly Dictionary<string, List<SongRow>> songLookup = new();
    private bool showingDownloads;
    private JsonElement? snapshot;
    private bool busy;
    private readonly HashSet<string> pending = [];
    private int pendingTotal;
    private bool cookiesValid;
    private bool cookiesManuallyChosen;
    private bool updatingSelection;
    private string? sortProperty;
    private ListSortDirection sortDirection = ListSortDirection.Ascending;
    private DataGridColumn? resizingColumn;
    private Point resizeStart;
    private double resizeWidth;
    private Dictionary<DataGridColumn, double>? resizeBaseline;
    private CancellationTokenSource? metadataCancellation;
    private SongRow? draggedSong;
    private Point rowDragStart;
    private bool loadingOrder;
    private bool sidebarExpanded = true;
    private CancellationTokenSource? previewCancellation;
    private string? completedDownloadFolder;
    private string? legacyPlaylistPath;
    private List<SongRow>? selectionSweepRows;
    private Dictionary<SongRow, bool>? selectionSweepOriginal;
    private int selectionSweepAnchor;
    private bool selectionSweepValue;
    private readonly DispatcherTimer selectionScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(70) };

    public MainWindow()
    {
        Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(
            Color.FromRgb(255, 0, 0), Color.FromRgb(255, 0, 0),
            Color.FromRgb(204, 0, 0), Color.FromRgb(255, 82, 82));
        InitializeComponent();
        notifications.SetSnackbarPresenter(Notifications);
        UrlInput.TextChanged += (_, _) => UrlInput.ClearValue(Control.BorderBrushProperty);
        PreviewKeyDown += (_, e) => {
            if (e.Key == Key.Escape && selectionSweepRows != null) {
                EndSelectionSweep();
                e.Handled = true;
            }
            if (e.Key == Key.Escape && ThumbnailPreview.Visibility == Visibility.Visible) {
                CloseThumbnailPreview();
                e.Handled = true;
            }
        };
        view = new ListCollectionView(songs) { Filter = MatchesFilter };
        downloadView = new ListCollectionView(songs) { Filter = item => downloadSession.Contains(((SongRow)item).VideoId) && MatchesFilter(item) };
        Tag = true;
        SongGrid.ItemsSource = view;
        SongGrid.PreviewMouseLeftButtonDown += BeginSelectionSweep;
        SongGrid.PreviewMouseMove += ContinueSelectionSweep;
        SongGrid.PreviewMouseLeftButtonUp += (_, e) => {
            if (selectionSweepRows == null) return;
            EndSelectionSweep();
            e.Handled = true;
        };
        SongGrid.LostMouseCapture += (_, _) => EndSelectionSweep();
        selectionScrollTimer.Tick += (_, _) => ScrollSelectionSweep();
        SongGrid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(ResizeColumn), true);
        SongGrid.PreviewMouseLeftButtonDown += BeginColumnResize;
        SongGrid.PreviewMouseMove += ContinueColumnResize;
        SongGrid.PreviewMouseLeftButtonUp += EndColumnResize;
        SongGrid.PreviewMouseLeftButtonDown += BeginRowDrag;
        SongGrid.PreviewMouseMove += ContinueRowDrag;
        SongGrid.AllowDrop = true;
        SongGrid.DragOver += RowDragOver;
        SongGrid.Drop += DropRow;
        SetSort("Position", ListSortDirection.Ascending);
        FolderInput.Text = BackendClient.ApplicationFolder;
        CheckCookies();
        notifier = new DownloadNotifier(this);
        Closed += (_, _) => notifier.Dispose();
        VersionText.Text = "Version " + AppUpdates.CurrentLabel;
        ShowPreviousUpdateError();
        // Only installed portable builds check on their own; source runs and tests stay offline.
        // A newer release is required: old builds carry an old yt-dlp that YouTube soon breaks.
        if (AppUpdates.InstallFolder != null) Loaded += async (_, _) => await CheckForUpdatesAsync(userRequested: false);
    }
    private readonly DownloadNotifier notifier;
    private UpdateRelease? availableUpdate;
    private bool updating;
    private void ShowPreviousUpdateError()
    {
        string? folder = AppUpdates.InstallFolder;
        string log = folder == null ? "" : Path.Combine(folder, "update-error.log");
        if (folder == null || !File.Exists(log)) return;
        try { StatusText.Text = File.ReadAllText(log).Trim() + " You can update again from the sidebar."; File.Delete(log); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (availableUpdate != null && AppUpdates.IsNewer(availableUpdate)) await InstallUpdateAsync(availableUpdate);
        else await CheckForUpdatesAsync(userRequested: true);
    }
    private async Task CheckForUpdatesAsync(bool userRequested)
    {
        if (updating) return;
        updating = true;
        // The check runs in the background: the window stays usable and can be closed while it waits.
        UpdateButton.IsEnabled = false;
        UpdateButton.Content = "Checking…";
        UpdateRelease? install = null;
        try {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            availableUpdate = await AppUpdates.FetchLatestAsync(timeout.Token);
            if (availableUpdate != null && AppUpdates.IsNewer(availableUpdate)) {
                UpdateButton.Content = $"Update to {availableUpdate.Label}";
                UpdateButton.Appearance = Wpf.Ui.Controls.ControlAppearance.Primary;
                VersionText.Text = $"Version {AppUpdates.CurrentLabel} · {availableUpdate.Label} available";
                install = availableUpdate;
            } else {
                UpdateButton.Content = "Check for updates";
                if (userRequested) notifications.Show("You're up to date", $"{AppUpdates.CurrentLabel} is the latest version.",
                    Wpf.Ui.Controls.ControlAppearance.Secondary, null, TimeSpan.FromSeconds(4));
            }
        } catch (Exception error) when (error is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException) {
            UpdateButton.Content = "Check for updates";
            if (userRequested) notifications.Show("Could not check for updates", error.Message,
                Wpf.Ui.Controls.ControlAppearance.Danger, null, TimeSpan.FromSeconds(6));
        } finally {
            updating = false;
            UpdateButton.IsEnabled = true;
        }
        if (install == null) return;
        // A scan or download started while the check ran: require the update as soon as it finishes.
        if (!userRequested && busy) deferredRequiredUpdate = install;
        else await InstallUpdateAsync(install, required: !userRequested);
    }
    private UpdateRelease? deferredRequiredUpdate;
    private void ShowDeferredRequiredUpdate()
    {
        if (deferredRequiredUpdate is not { } release || busy || updating) return;
        deferredRequiredUpdate = null;
        Dispatcher.BeginInvoke(new Action(async () => await InstallUpdateAsync(release, required: true)));
    }
    /// <summary>Installs <paramref name="release"/>. When <paramref name="required"/>, the only alternative is quitting the app.</summary>
    private async Task InstallUpdateAsync(UpdateRelease release, bool required = false)
    {
        string? folder = AppUpdates.InstallFolder;
        if (folder == null) { AppUpdates.OpenReleasePage(release.PageUrl); return; }
        if (busy && required) { deferredRequiredUpdate = release; return; }
        if (busy) {
            await new Wpf.Ui.Controls.MessageBox { Owner = this, Title = "Update after this finishes",
                Content = $"{release.Label} will be installed once the current scan or download finishes. Select Update again then.",
                CloseButtonText = "OK" }.ShowDialogAsync();
            return;
        }
        var confirm = required
            ? new Wpf.Ui.Controls.MessageBox {
                Owner = this, Title = "Update required",
                Content = $"{release.Label} is available and must be installed before you can keep using the app " +
                    $"(you have {AppUpdates.CurrentLabel}). Older versions use an older yt-dlp, which stops working when YouTube changes.\n\n" +
                    "The app downloads the update (about 150 MB), checks it, swaps it in and reopens. Your cookies.txt and playlist folders are kept.",
                PrimaryButtonText = "Update and restart", CloseButtonText = "Quit"
            }
            : new Wpf.Ui.Controls.MessageBox {
                Owner = this, Title = $"Install {release.Label}?",
                Content = $"The app downloads {release.Label} (about 150 MB), checks it, closes, swaps in the new version and reopens.\n\nYour cookies.txt and playlist folders are kept.",
                PrimaryButtonText = "Update and restart", CloseButtonText = "Not now"
            };
        if (await confirm.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) {
            if (required) Application.Current.Shutdown();
            return;
        }
        if (busy) return;
        string? failure = null;
        updating = true;
        SetBusy(true);
        UpdateButton.IsEnabled = false;
        try {
            var progress = new Progress<double>(percent => {
                UpdateButton.Content = $"Downloading {percent:0}%";
                Progress.Value = percent;
            });
            StatusText.Text = $"Downloading {release.Label}…";
            string package = await AppUpdates.PrepareAsync(release, folder, progress);
            StatusText.Text = $"Installing {release.Label}. The app will reopen in a moment…";
            AppUpdates.StartInstaller(package, folder);
            busy = false;
            Application.Current.Shutdown();
        } catch (Exception error) {
            try { Directory.Delete(Path.Combine(folder, AppUpdates.StagingFolderName), recursive: true); } catch (Exception) { }
            failure = error.Message;
            StatusText.Text = "Update failed: " + error.Message;
            UpdateButton.Content = $"Update to {release.Label}";
        } finally {
            updating = false;
            UpdateButton.IsEnabled = true;
            if (busy) SetBusy(false);
        }
        if (failure == null) return;
        if (required) {
            var retry = await new Wpf.Ui.Controls.MessageBox { Owner = this, Title = "Update failed",
                Content = failure + "\n\nNothing was changed. This version can't be used until it is updated. " +
                    "You can try again, or download the release from GitHub and unzip it over this folder.",
                PrimaryButtonText = "Try again", SecondaryButtonText = "Open GitHub", CloseButtonText = "Quit" }.ShowDialogAsync();
            if (retry == Wpf.Ui.Controls.MessageBoxResult.Primary) { await InstallUpdateAsync(release, required: true); return; }
            if (retry == Wpf.Ui.Controls.MessageBoxResult.Secondary) AppUpdates.OpenReleasePage(release.PageUrl);
            Application.Current.Shutdown();
            return;
        }
        if (await new Wpf.Ui.Controls.MessageBox { Owner = this, Title = "Update failed",
                Content = failure + "\n\nNothing was changed. You can also download the release from GitHub.",
                PrimaryButtonText = "Open GitHub", CloseButtonText = "Close" }.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary)
            AppUpdates.OpenReleasePage(release.PageUrl);
    }

    private bool MatchesFilter(object item)
    {
        var song = (SongRow)item;
        string search = SearchInput.Text.Trim();
        string filter = (StatusFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All songs";
        bool missing = song.Status is "Missing" or "Not selected";
        return (filter == "All songs" || (filter == "Not in selected playlist folder" ? missing : song.Status == filter)) &&
            (search.Length == 0 || string.Join(" ", song.Title, song.Artist, song.Album).Contains(search, StringComparison.CurrentCultureIgnoreCase));
    }
    private ListCollectionView? ActiveView => showingDownloads ? downloadView : view;
    private void Filter_Changed(object sender, RoutedEventArgs e) { view?.Refresh(); downloadView?.Refresh(); UpdateCounts(); }
    private void Playlists_Click(object sender, RoutedEventArgs e) => ShowPage(false);
    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = sidebarExpanded = !sidebarExpanded;
        double width = Sidebar.ActualWidth, opacity = SidebarContent.Opacity, offset = SidebarContentOffset.X;
        double targetWidth = show ? 190 : 74;
        double targetOpacity = show ? 1 : 0;
        double targetOffset = show ? 0 : -16;
        Sidebar.Width = targetWidth;
        SidebarContent.Opacity = targetOpacity;
        SidebarContentOffset.X = targetOffset;
        SidebarContent.IsHitTestVisible = show;
        SidebarContent.IsEnabled = show;
        var duration = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 240 : 0);
        DoubleAnimation Slide(double from, double to) => new(from, to, duration) {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }, FillBehavior = FillBehavior.Stop
        };
        Sidebar.BeginAnimation(WidthProperty, Slide(width, targetWidth));
        SidebarContent.BeginAnimation(OpacityProperty, Slide(opacity, targetOpacity));
        SidebarContentOffset.BeginAnimation(TranslateTransform.XProperty, Slide(offset, targetOffset));
        string label = show ? "Hide sidebar" : "Show sidebar";
        SidebarToggle.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(SidebarToggle, label);
    }
    private void Downloads_Click(object sender, RoutedEventArgs e) => ShowPage(true);
    private void ShowPage(bool downloads)
    {
        EndSelectionSweep();
        showingDownloads = downloads;
        SongGrid.ItemsSource = ActiveView;
        SongGrid.Columns[0].Visibility = downloads ? Visibility.Collapsed : Visibility.Visible;
        // Keep progress visible in a narrow Downloads view; metadata remains in Playlists.
        foreach (var column in SongGrid.Columns.Where(column => column.SortMemberPath is "Album" or "Duration"))
            column.Visibility = downloads ? Visibility.Collapsed : Visibility.Visible;
        SetupSection.Visibility = downloads ? Visibility.Collapsed : Visibility.Visible;
        CustomOrderToggle.Visibility = downloads ? Visibility.Collapsed : Visibility.Visible;
        DownloadButton.Visibility = downloads ? Visibility.Collapsed : Visibility.Visible;
        BackToPlaylistButton.Visibility = downloads ? Visibility.Visible : Visibility.Collapsed;
        ActivityPanel.Visibility = downloads ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = downloads ? "CURRENT PLAYLIST · DOWNLOADS" : "Playlist";
        PlaylistNav.Appearance = downloads ? Wpf.Ui.Controls.ControlAppearance.Secondary : Wpf.Ui.Controls.ControlAppearance.Primary;
        DownloadsNav.Appearance = downloads ? Wpf.Ui.Controls.ControlAppearance.Primary : Wpf.Ui.Controls.ControlAppearance.Secondary;
        if (downloads && sortProperty is "Album" or "Duration") SetSort("Position", ListSortDirection.Ascending);
        if (ActiveView != null) ActiveView.CustomSort = new SongComparer(CustomOrderToggle.IsChecked == true && !downloads ? "CustomPosition" : sortProperty ?? "Position", sortDirection);
        UpdateCounts();
    }
    private void UpdateCounts()
    {
        if (Counts == null || view == null) return;
        var session = songs.Where(s => downloadSession.Contains(s.VideoId)).ToList();
        int completed = session.Count(s => s.Status == "Downloaded"), failed = session.Count(s => s.Status == "Failed");
        Counts.Text = showingDownloads
            ? $"{session.Count} in this download  ·  {completed} downloaded  ·  {failed} failed  ·  {ActiveView?.Cast<SongRow>().Count()} shown"
            : $"{songs.Count} songs  ·  {songs.Count(s => s.Status == "Downloaded")} downloaded  ·  {view.Cast<SongRow>().Count()} shown";
        int selectedCount = songs.Count(s => s.IsSelected);
        bool allSelected = songs.Count > 0 && selectedCount == songs.Count;
        HeaderSelectionButton.Content = allSelected ? "✓" : selectedCount > 0 ? "−" : "+";
        HeaderSelectionButton.ToolTip = allSelected ? "Deselect all songs (including hidden songs)" : "Select all songs (including hidden songs)";
        System.Windows.Automation.AutomationProperties.SetName(HeaderSelectionButton, allSelected ? "Deselect all songs" : "Select all songs");
        HeaderSelectionButton.IsEnabled = !busy && songs.Count > 0;
        SelectionText.Text = showingDownloads ? $"{completed} of {session.Count} downloaded · {failed} failed" : $"{selectedCount} of {songs.Count} songs selected";
        SelectionHint.Text = CustomOrderToggle.IsChecked == true
            ? "Drag songs to arrange them. Download selected saves the complete order to the M3U8."
            : "Unchecked songs are not downloaded. The M3U8 keeps the complete YouTube playlist order.";
        DownloadBadge.Text = session.Count == 0 ? "No active downloads" : busy ? $"{pending.Count} remaining" : $"{completed} downloaded · {failed} failed";
        bool noMatches = (showingDownloads ? session.Count : songs.Count) > 0 && ActiveView?.IsEmpty == true;
        EmptyState.Visibility = ActiveView?.IsEmpty == true ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = noMatches ? "No songs match your filters" : showingDownloads ? "No downloads yet" : "Your next listening session starts here";
        EmptyHint.Text = noMatches ? "Try another search or choose All songs." : showingDownloads ? "Choose songs in Playlists and start a download." : "Add a playlist URL and choose a folder to begin.";
        RetryButton.IsEnabled = !busy && cookiesValid && songs.Any(s => s.Status == "Failed");
    }
    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose a music parent folder or an existing playlist folder" };
        if (picker.ShowDialog(this) == true) { FolderInput.Text = picker.FolderName; InvalidateScan(); CheckCookies(); }
    }
    private void Cookies_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Choose exported YouTube cookies.txt", Filter = "Cookie files (*.txt)|*.txt|All files|*.*" };
        if (picker.ShowDialog(this) != true) return;
        CookiesInput.Text = picker.FileName;
        cookiesManuallyChosen = true;
        if (CheckCookies()) CookieFiles.Remember(CookiesInput.Text);
    }
    private async void VerifyCookies_Click(object sender, RoutedEventArgs e)
    {
        bool valid = CheckCookies();
        StatusText.Text = $"Cookie check {(valid ? "passed" : "failed")} at {DateTime.Now:T}. {CookieStatus.Text}";
        if (valid)
        {
            notifications.Show("Cookie file verified", "Format and local expiry checks passed.",
                Wpf.Ui.Controls.ControlAppearance.Secondary, null, TimeSpan.FromSeconds(4));
            return;
        }
        var resultDialog = new Wpf.Ui.Controls.MessageBox
        {
            Owner = this,
            Title = "Cookie file needs attention",
            Content = CookieStatus.Text + "\n\nChoose Add cookies.txt to select a fresh export from YouTube.",
            CloseButtonText = "OK"
        };
        await resultDialog.ShowDialogAsync();
    }
    private bool CheckCookies()
    {
        CookieCheck result;
        if (cookiesManuallyChosen) result = CookieFiles.Validate(CookiesInput.Text);
        else {
            string? target = snapshot?.GetProperty("folder").GetString();
            result = CookieFiles.Discover(new[] { BackendClient.ApplicationFolder, AppContext.BaseDirectory, BackendClient.Root, FolderInput.Text, target ?? "" }, CookieFiles.RememberedPath());
        }
        CookiesInput.Text = result.Path;
        cookiesValid = result.IsValid;
        CookieStatus.Text = (result.IsValid && !cookiesManuallyChosen ? "Auto-detected · " : "") + result.Message;
        CookieStatus.Foreground = new System.Windows.Media.SolidColorBrush(result.IsValid
            ? System.Windows.Media.Color.FromRgb(229,229,229) : System.Windows.Media.Color.FromRgb(255,146,146));
        DownloadButton.IsEnabled = !busy && snapshot.HasValue && cookiesValid;
        RetryButton.IsEnabled = !busy && cookiesValid && songs.Any(s => s.Status == "Failed");
        return cookiesValid;
    }
    private void M3u_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "M3U8 playlists (*.m3u8)|*.m3u8" };
        if (picker.ShowDialog(this) != true) return;
        string manifestPath = Path.Combine(Path.GetDirectoryName(picker.FileName)!, "playlist_manifest.json");
        if (!File.Exists(manifestPath)) {
            legacyPlaylistPath = picker.FileName;
            InvalidateScan();
            StatusText.Text = "Old playlist filenames selected. Paste its YouTube URL and scan to keep matching filenames. Audio on your phone stays untouched.";
            return;
        }
        legacyPlaylistPath = null;
        try {
            string folder = Path.GetDirectoryName(picker.FileName)!;
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "playlist_manifest.json")));
            string id = doc.RootElement.GetProperty("playlist_id").GetString() ?? throw new IOException("Missing playlist ID.");
            UrlInput.Text = "https://music.youtube.com/playlist?list=" + Uri.EscapeDataString(id);
            FolderInput.Text = folder;
            InvalidateScan();
            CheckCookies();
            StatusText.Text = "Existing playlist loaded. Select Scan playlist to check YouTube for new songs.";
        } catch (Exception) {
            StatusText.Text = "This M3U8 needs its companion playlist_manifest.json to identify the YouTube playlist. Paste its URL and choose its music folder.";
        }
    }
    private void InvalidateScan() { snapshot = null; DownloadButton.IsEnabled = false; }
    private async Task ShowFetchErrorAsync(string message, bool invalidUrl = false)
    {
        StatusText.Text = "Fetch error · " + message;
        if (invalidUrl) {
            SetupSection.IsExpanded = true;
            UrlInput.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 82, 82));
            UrlInput.Focus();
        }
        var warning = new Wpf.Ui.Controls.MessageBox {
            Owner = this, Title = invalidUrl ? "Invalid music URL" : "Could not fetch playlist or song",
            Content = new TextBlock {
                Text = message, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 440
            }, CloseButtonText = "OK"
        };
        await warning.ShowDialogAsync();
    }
    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (!MusicUrl.TryValidate(UrlInput.Text, out string url, out string error)) {
            InvalidateScan();
            await ShowFetchErrorAsync(error, invalidUrl: true);
            return;
        }
        UrlInput.Text = url;
        UrlInput.ClearValue(Control.BorderBrushProperty);
        if (!Directory.Exists(FolderInput.Text)) {
            await ShowFetchErrorAsync("Choose an existing music folder before scanning.");
            return;
        }
        InvalidateScan();
        metadataCancellation?.Cancel();
        SetBusy(true);
        StatusText.Text = "Scanning YouTube… 0 songs detected · 0 unavailable items";
        Progress.IsIndeterminate = true;
        Activity.Clear();
        string? fetchError = null;
        try {
            await backend.RunAsync(new { action = "scan", url, folder = FolderInput.Text, legacyPlaylist = legacyPlaylistPath }, element => {
                if (element.GetProperty("type").GetString() == "error") fetchError = element.GetProperty("message").GetString();
                else if (element.GetProperty("type").GetString() == "scan" &&
                    element.GetProperty("snapshot").GetProperty("rows").GetArrayLength() == 0)
                    fetchError = "No playable songs were found. The playlist may be empty, private, deleted, or unavailable. Check that the link opens in YouTube Music.";
                else HandleEvent(element);
            }, Log);
        } catch (Exception ex) { fetchError = ex.Message; }
        finally { SetBusy(false); Progress.IsIndeterminate = false; }
        if (fetchError != null) {
            Log(fetchError);
            await ShowFetchErrorAsync(fetchError + "\n\nCheck your internet connection and make sure the playlist or song is accessible. You can copy a fresh link using Share on YouTube Music, then try again.");
            return;
        }
        if (snapshot.HasValue) _ = FetchMetadataAsync();
    }
    private void HandleEvent(JsonElement element)
    {
        switch (element.GetProperty("type").GetString()) {
            case "scan_progress":
                int detected = element.GetProperty("detected").GetInt32();
                int unavailable = element.GetProperty("unavailable").GetInt32();
                string checking = element.TryGetProperty("checked", out var checkedFiles)
                    ? $" · Checking local files {checkedFiles.GetInt32():N0}/{element.GetProperty("total").GetInt32():N0}" : "";
                StatusText.Text = $"Scanning… {detected:N0} songs detected · {unavailable:N0} unavailable items{checking}";
                break;
            case "scan":
                legacyPlaylistPath = null;
                completedDownloadFolder = null;
                OpenDownloadFolderButton.Visibility = Visibility.Collapsed;
                snapshot = element.GetProperty("snapshot").Clone();
                CheckCookies();
                foreach (var song in songs) song.PropertyChanged -= SongChanged;
                songs.Clear();
                songLookup.Clear();
                downloadSession.Clear();
                foreach (var item in snapshot.Value.GetProperty("rows").EnumerateArray()) {
                    var song = item.Deserialize<SongRow>(BackendClient.JsonOptions)!;
                    song.YouTubePosition = song.Position;
                    song.CustomPosition = song.Position;
                    song.PropertyChanged += SongChanged;
                    songs.Add(song);
                    if (!songLookup.TryGetValue(song.VideoId, out var matchingRows)) songLookup[song.VideoId] = matchingRows = [];
                    matchingRows.Add(song);
                }
                PlaylistTitle.Text = snapshot.Value.GetProperty("title").GetString();
                loadingOrder = true;
                bool custom = snapshot.Value.TryGetProperty("customOrder", out var savedOrder) && savedOrder.GetArrayLength() > 0;
                if (custom) {
                    var ranks = savedOrder.EnumerateArray().Select((id, index) => (Id: id.GetString()!, Rank: index + 1)).ToDictionary(x => x.Id, x => x.Rank);
                    foreach (var song in songs) song.CustomPosition = ranks.GetValueOrDefault(song.VideoId, ranks.Count + song.YouTubePosition);
                }
                CustomOrderToggle.IsChecked = custom;
                loadingOrder = false;
                ApplyCustomOrder();
                SetupSection.IsExpanded = false;
                ShowPage(false);
                SetSort(custom ? "CustomPosition" : "Position", ListSortDirection.Ascending);
                string note = snapshot.Value.GetProperty("single").GetBoolean() ? " This song will be inserted at position 1." : "";
                StatusText.Text = $"Scan complete. {snapshot.Value.GetProperty("skipped").GetArrayLength()} unavailable items skipped. Choose the songs to download.{note}";
                Progress.Value = 0;
                UpdateCounts();
                if (songs.Any(song => song.Status == "Downloaded"))
                    ShowCompletedDownloadFolder(snapshot.Value.GetProperty("folder").GetString()!);
                break;
            case "track_progress":
                if (songLookup.TryGetValue(element.GetProperty("videoId").GetString()!, out var progressing))
                    foreach (var song in progressing) song.ApplyProgress(element);
                break;
            case "track_error":
                string failedId = element.GetProperty("videoId").GetString()!;
                string failure = element.GetProperty("error").GetString()!;
                if (songLookup.TryGetValue(failedId, out var failedRows))
                    foreach (var song in failedRows) song.ApplyError(failure);
                Log("Download failed: " + failure);
                break;
            case "tracks":
                updatingSelection = true;
                try {
                    foreach (var update in element.GetProperty("updates").EnumerateArray()) {
                        string updateId = update.GetProperty("videoId").GetString()!;
                        if (songLookup.TryGetValue(updateId, out var updatedRows))
                            foreach (var song in updatedRows) song.Apply(update);
                        string updatedStatus = update.GetProperty("status").GetString()!;
                        if (updatedStatus is "Downloaded" or "Failed" or "Not selected") pending.Remove(updateId);
                    }
                } finally { updatingSelection = false; }
                view?.Refresh(); downloadView?.Refresh(); UpdateCounts();
                break;
            case "track":
                var id = element.GetProperty("videoId").GetString()!;
                updatingSelection = true;
                try {
                    if (songLookup.TryGetValue(id, out var matching)) foreach (var song in matching) song.Apply(element);
                } finally { updatingSelection = false; }
                string status = element.GetProperty("status").GetString()!;
                if (status is "Downloaded" or "Failed" or "Not selected") pending.Remove(id);
                Progress.Value = pendingTotal == 0 ? 100 : 100d * (pendingTotal - pending.Count) / pendingTotal;
                view?.Refresh();
                downloadView?.Refresh();
                UpdateCounts();
                break;
            case "done":
                Progress.Value = 100;
                StatusText.Text = element.GetProperty("message").GetString();
                view?.Refresh(); downloadView?.Refresh(); UpdateCounts();
                break;
            case "error":
                StatusText.Text = element.GetProperty("message").GetString();
                Log(StatusText.Text ?? "Download error");
                break;
            case "log": StatusText.Text = element.GetProperty("message").GetString(); break;
        }
    }
    private void SongChanged(object? sender, PropertyChangedEventArgs e) {
        if (!updatingSelection && (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(SongRow.IsSelected))) UpdateCounts();
    }
    private void Log(string text)
    {
        // Keep long sessions responsive without growing an unbounded log.
        if (Activity.Text.Length > 18000) Activity.Text = Activity.Text[^12000..];
        Activity.AppendText(text + Environment.NewLine);
        Activity.ScrollToEnd();
    }
    private void SetBusy(bool value)
    {
        if (value) EndSelectionSweep();
        busy = value;
        Tag = !value;
        Inputs.IsEnabled = !value;
        SetupSection.IsEnabled = !value;
        CustomOrderToggle.IsEnabled = !value;
        HeaderSelectionButton.IsEnabled = !value && songs.Count > 0;
        DownloadButton.IsEnabled = !value && snapshot.HasValue && cookiesValid;
        RetryButton.IsEnabled = !value && cookiesValid && songs.Any(s => s.Status == "Failed");
        OpenDownloadFolderButton.IsEnabled = !value && completedDownloadFolder != null && Directory.Exists(completedDownloadFolder);
        if (!value) ShowDeferredRequiredUpdate();
    }
    private void ShowCompletedDownloadFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        completedDownloadFolder = Path.GetFullPath(folder);
        OpenDownloadFolderButton.ToolTip = completedDownloadFolder;
        OpenDownloadFolderButton.Visibility = Visibility.Visible;
        OpenDownloadFolderButton.IsEnabled = !busy;
    }
    private void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (busy || completedDownloadFolder == null) return;
        if (!Directory.Exists(completedDownloadFolder)) {
            OpenDownloadFolderButton.IsEnabled = false;
            StatusText.Text = "The download folder has been moved or deleted.";
            return;
        }
        try {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(completedDownloadFolder);
            Process.Start(start)?.Dispose();
        } catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) {
            StatusText.Text = "Could not open the download folder: " + error.Message;
        }
    }
    private async void Download_Click(object sender, RoutedEventArgs e) => await DownloadAsync();
    private async Task DownloadAsync()
    {
        if (busy || snapshot == null) return;
        if (UrlInput.Text.Trim() != snapshot.Value.GetProperty("url").GetString()) {
            InvalidateScan(); StatusText.Text = "The URL changed. Scan the playlist again before downloading."; return;
        }
        if (!CheckCookies()) { StatusText.Text = CookieStatus.Text; return; }
        metadataCancellation?.Cancel();
        string cookies = CookiesInput.Text;
        string downloadFolder = snapshot.Value.GetProperty("folder").GetString()!;
        OpenDownloadFolderButton.Visibility = Visibility.Collapsed;
        string[] selected = songs.Where(song => song.IsSelected).Select(song => song.VideoId).Distinct().ToArray();
        downloadSession.Clear();
        foreach (string id in selected) downloadSession.Add(id);
        SetBusy(true);
        pending.Clear();
        foreach (var song in songs.Where(s => s.IsSelected && s.Status != "Downloaded")) pending.Add(song.VideoId);
        pendingTotal = pending.Count;
        var attempted = pending.ToHashSet();
        foreach (var song in songs.Where(s => pending.Contains(s.VideoId))) song.Status = "Queued";
        SearchInput.Clear();
        StatusFilter.SelectedIndex = 0;
        ShowPage(true);
        Progress.Value = 0;
        StatusText.Text = selected.Length == 0 ? "Saving the complete playlist order…" : "Downloading selected songs and updating the playlist…";
        try {
            string[]? customOrder = CustomOrderToggle.IsChecked == true
                ? songs.OrderBy(song => song.CustomPosition).Select(song => song.VideoId).ToArray() : null;
            await backend.RunAsync(new { action = "download", snapshot = snapshot.Value, selected, cookies, customOrder, includeMissing = true }, HandleEvent, Log);
        } catch (Exception ex) { StatusText.Text = ex.Message; }
        finally {
            SetBusy(false); view?.Refresh(); downloadView?.Refresh(); UpdateCounts();
            ShowCompletedDownloadFolder(downloadFolder);
            var finished = songs.Where(s => attempted.Contains(s.VideoId)).DistinctBy(s => s.VideoId).ToList();
            int downloaded = finished.Count(s => s.Status == "Downloaded"), failed = finished.Count(s => s.Status == "Failed");
            string playlist = snapshot?.GetProperty("title").GetString() ?? "Playlist";
            notifier.Notify(failed > 0 ? $"{playlist}: finished with failures" : $"{playlist}: download complete",
                DownloadNotifier.Summary(downloaded, failed));
        }
    }
    private void SetSelection(bool selected)
    {
        if (busy) return;
        updatingSelection = true;
        try { foreach (var song in songs) song.IsSelected = selected; }
        finally { updatingSelection = false; UpdateCounts(); }
    }
    private void HeaderSelection_Click(object sender, RoutedEventArgs e)
    {
        if (!busy && songs.Count > 0) SetSelection(!songs.All(song => song.IsSelected));
    }
    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        foreach (var song in songs) song.IsSelected = song.Status == "Failed";
        await DownloadAsync();
    }
    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var direction = sortProperty == e.Column.SortMemberPath && sortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        SetSort(e.Column.SortMemberPath, direction);
    }
    private async Task FetchMetadataAsync()
    {
        metadataCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        metadataCancellation = cancellation;
        var currentSnapshot = snapshot!.Value;
        try {
            await new BackendClient().RunAsync(new { action = "metadata", snapshot = currentSnapshot, cookies = cookiesValid ? CookiesInput.Text : null }, element => {
                if (cancellation.IsCancellationRequested || element.GetProperty("type").GetString() != "metadata") return;
                string? id = element.GetProperty("videoId").GetString();
                if (id != null && songLookup.TryGetValue(id, out var matching))
                    foreach (var song in matching) song.ApplyMetadata(element);
            }, _ => { }, cancellation.Token);
            // Re-sort/filter once: all rows arrive together, and refreshing per row froze the window.
            if (!cancellation.IsCancellationRequested) { view?.Refresh(); downloadView?.Refresh(); }
        } catch (OperationCanceledException) { }
        catch (Exception) {
            if (!cancellation.IsCancellationRequested)
                foreach (var song in songs) { song.MetadataFailed = true; song.MetadataChecked = true; }
        } finally {
            if (metadataCancellation == cancellation) metadataCancellation = null;
            cancellation.Dispose();
        }
    }
    private void CustomOrder_Changed(object sender, RoutedEventArgs e)
    {
        if (loadingOrder || view == null) return;
        if (CustomOrderToggle.IsChecked == true) {
            int rank = 1;
            // Start from the current display, keeping filtered-out songs in the arrangement.
            var visible = view.Cast<SongRow>().ToList();
            foreach (var song in visible.Concat(songs.Except(visible))) song.CustomPosition = rank++;
        }
        ApplyCustomOrder();
        SetSort(CustomOrderToggle.IsChecked == true ? "CustomPosition" : "Position", ListSortDirection.Ascending);
        UpdateCounts();
    }
    private void ApplyCustomOrder()
    {
        bool custom = CustomOrderToggle.IsChecked == true;
        SongGrid.CanUserSortColumns = !custom;
        int rank = 1;
        foreach (var song in songs.OrderBy(s => s.CustomPosition)) song.Position = custom ? rank++ : song.YouTubePosition;
    }
    private static T? ParentOf<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source != null) {
            if (source is T result) return result;
            source = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }
    private async void Thumbnail_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SongRow song) return;
        PreviewTitle.Text = song.Title + " · " + song.Artist;
        previewCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        previewCancellation = cancellation;
        PreviewImage.Source = null;
        PreviewMessage.Text = "Loading...";
        PreviewMessage.Visibility = Visibility.Visible;
        ThumbnailPreview.Visibility = Visibility.Visible;
        try {
            var image = await PreviewImages.LoadAsync(song, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            PreviewImage.Source = image;
            if (image != null) PreviewMessage.Visibility = Visibility.Collapsed;
            else PreviewMessage.Text = "Could not load this thumbnail. Close and click it to try again.";
        } catch (OperationCanceledException) { }
        catch (Exception) {
            PreviewMessage.Text = "Could not load this thumbnail. Close and click it to try again.";
        } finally {
            if (previewCancellation == cancellation) previewCancellation = null;
        }
    }
    private void CloseThumbnailPreview()
    {
        previewCancellation?.Cancel();
        ThumbnailPreview.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
    }
    private void ClosePreview_Click(object sender, RoutedEventArgs e) => CloseThumbnailPreview();
    private void PreviewBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender)) CloseThumbnailPreview();
    }
    private void BeginSelectionSweep(object sender, MouseButtonEventArgs e)
    {
        if (busy || showingDownloads || e.Handled || ParentOf<CheckBox>(e.OriginalSource as DependencyObject) == null) return;
        if (ParentOf<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is not SongRow song) return;
        StartSelectionSweep(song);
        Mouse.Capture(SongGrid, CaptureMode.SubTree);
        selectionScrollTimer.Start();
        e.Handled = true;
    }
    private void StartSelectionSweep(SongRow song)
    {
        if (busy || showingDownloads || view == null) return;
        selectionSweepRows = view.Cast<SongRow>().ToList();
        selectionSweepAnchor = selectionSweepRows.IndexOf(song);
        if (selectionSweepAnchor < 0) { EndSelectionSweep(); return; }
        selectionSweepOriginal = selectionSweepRows.ToDictionary(row => row, row => row.IsSelected);
        selectionSweepValue = !song.IsSelected;
        ApplySelectionSweep(song);
    }
    private void ApplySelectionSweep(SongRow target)
    {
        if (selectionSweepRows == null || selectionSweepOriginal == null || busy) return;
        int end = selectionSweepRows.IndexOf(target);
        if (end < 0) return;
        int first = Math.Min(selectionSweepAnchor, end), last = Math.Max(selectionSweepAnchor, end);
        updatingSelection = true;
        try {
            for (int index = 0; index < selectionSweepRows.Count; index++) {
                var row = selectionSweepRows[index];
                bool value = index >= first && index <= last ? selectionSweepValue : selectionSweepOriginal[row];
                if (row.IsSelected != value) row.IsSelected = value;
            }
        } finally { updatingSelection = false; UpdateCounts(); }
    }
    private void ContinueSelectionSweep(object sender, MouseEventArgs e)
    {
        if (selectionSweepRows == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndSelectionSweep(); return; }
        SelectSweepAtPointer();
        e.Handled = true;
    }
    private void SelectSweepAtPointer()
    {
        var point = Mouse.GetPosition(SongGrid);
        point.X = Math.Clamp(point.X, 1, Math.Max(1, SongGrid.ActualWidth - 18));
        point.Y = Math.Clamp(point.Y, 48, Math.Max(48, SongGrid.ActualHeight - 20));
        if (ParentOf<DataGridRow>(SongGrid.InputHitTest(point) as DependencyObject)?.Item is SongRow song)
            ApplySelectionSweep(song);
    }
    private void ScrollSelectionSweep()
    {
        if (selectionSweepRows == null || busy || showingDownloads || Mouse.LeftButton != MouseButtonState.Pressed) {
            EndSelectionSweep(); return;
        }
        var point = Mouse.GetPosition(SongGrid);
        if (SongGrid.Template.FindName("DG_ScrollViewer", SongGrid) is ScrollViewer scroll) {
            if (point.Y < 62) scroll.LineUp();
            else if (point.Y > SongGrid.ActualHeight - 32) scroll.LineDown();
        }
        SelectSweepAtPointer();
    }
    private void EndSelectionSweep()
    {
        selectionScrollTimer.Stop();
        if (selectionSweepRows == null) return;
        selectionSweepRows = null;
        selectionSweepOriginal = null;
        if (Mouse.Captured == SongGrid) Mouse.Capture(null);
    }
    private void BeginRowDrag(object sender, MouseButtonEventArgs e)
    {
        draggedSong = null;
        if (busy || showingDownloads || CustomOrderToggle.IsChecked != true || e.Handled) return;
        var source = e.OriginalSource as DependencyObject;
        if (ParentOf<ButtonBase>(source) != null || ParentOf<Thumb>(source) != null) return;
        draggedSong = ParentOf<DataGridRow>(source)?.Item as SongRow;
        rowDragStart = e.GetPosition(SongGrid);
    }
    private void ContinueRowDrag(object sender, MouseEventArgs e)
    {
        if (draggedSong == null || busy || showingDownloads || e.LeftButton != MouseButtonState.Pressed) return;
        var point = e.GetPosition(SongGrid);
        if (Math.Abs(point.X - rowDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - rowDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var song = draggedSong;
        draggedSong = null;
        DragDrop.DoDragDrop(SongGrid, new DataObject("PlaylistSong", song.VideoId), DragDropEffects.Move);
    }
    private void RowDragOver(object sender, DragEventArgs e)
    {
        bool allowed = !busy && !showingDownloads && CustomOrderToggle.IsChecked == true && e.Data.GetDataPresent("PlaylistSong");
        e.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (!allowed || view == null) return;
        var visible = view.Cast<SongRow>().ToList();
        var row = ParentOf<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is not SongRow target) return;
        int index = visible.IndexOf(target);
        double y = e.GetPosition(SongGrid).Y;
        if (y < 85 && index > 0) SongGrid.ScrollIntoView(visible[index - 1]);
        else if (y > SongGrid.ActualHeight - 60 && index + 1 < visible.Count) SongGrid.ScrollIntoView(visible[index + 1]);
    }
    private void DropRow(object sender, DragEventArgs e)
    {
        if (busy || showingDownloads || CustomOrderToggle.IsChecked != true || !e.Data.GetDataPresent("PlaylistSong")) return;
        var source = songs.FirstOrDefault(s => s.VideoId == e.Data.GetData("PlaylistSong") as string);
        var row = ParentOf<DataGridRow>(e.OriginalSource as DependencyObject);
        var target = row?.Item as SongRow;
        if (source == null || target == null || source == target) return;
        var ordered = songs.OrderBy(s => s.CustomPosition).ToList();
        ordered.Remove(source);
        int index = ordered.IndexOf(target);
        if (e.GetPosition(row!).Y >= row!.ActualHeight / 2) index++;
        ordered.Insert(index, source);
        for (int i = 0; i < ordered.Count; i++) ordered[i].CustomPosition = i + 1;
        ApplyCustomOrder();
        SetSort("CustomPosition", ListSortDirection.Ascending);
        SongGrid.SelectedItem = source;
        e.Handled = true;
    }
    private void ResizeColumn(object sender, DragDeltaEventArgs e)
    {
        if (e.OriginalSource is not Thumb thumb || thumb.TemplatedParent is not DataGridColumnHeader header || header.Column == null) return;
        var column = header.Column;
        if (thumb.Name == "PART_LeftHeaderGripper")
            column = SongGrid.Columns.FirstOrDefault(c => c.DisplayIndex == column.DisplayIndex - 1);
        if (column == null || !column.CanUserResize) return;
        if (resizingColumn == null) ResizeColumnTo(column, column.ActualWidth + e.HorizontalChange, ColumnWidths());
        e.Handled = true;
    }
    private void BeginColumnResize(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        while (source != null && source is not DataGridColumnHeader) source = VisualTreeHelper.GetParent(source);
        if (source is not DataGridColumnHeader header || header.Column == null) return;
        double x = e.GetPosition(header).X;
        DataGridColumn? column = x >= header.ActualWidth - 6 ? header.Column : x <= 6
            ? SongGrid.Columns.FirstOrDefault(c => c.DisplayIndex == header.Column.DisplayIndex - 1) : null;
        var clickedButton = ParentOf<ButtonBase>(e.OriginalSource as DependencyObject);
        if (e.ClickCount == 2 && (clickedButton == null || ReferenceEquals(clickedButton, header))) {
            AutoFitColumn(column ?? header.Column);
            e.Handled = true;
            return;
        }
        if (column == null || !column.CanUserResize) return;
        resizingColumn = column;
        resizeStart = e.GetPosition(SongGrid);
        resizeWidth = column.ActualWidth;
        resizeBaseline = ColumnWidths();
        Mouse.Capture(SongGrid, CaptureMode.SubTree);
        e.Handled = true;
    }
    private void ContinueColumnResize(object sender, MouseEventArgs e)
    {
        if (resizingColumn == null || e.LeftButton != MouseButtonState.Pressed) return;
        ResizeColumnTo(resizingColumn, resizeWidth + e.GetPosition(SongGrid).X - resizeStart.X, resizeBaseline!);
        e.Handled = true;
    }
    private void EndColumnResize(object sender, MouseButtonEventArgs e)
    {
        if (resizingColumn == null) return;
        resizingColumn = null;
        resizeBaseline = null;
        Mouse.Capture(null);
        e.Handled = true;
    }
    private Dictionary<DataGridColumn, double> ColumnWidths() => SongGrid.Columns
        .Where(column => column.Visibility == Visibility.Visible).ToDictionary(column => column, column => column.ActualWidth);
    private void ResizeColumnTo(DataGridColumn column, double requested, Dictionary<DataGridColumn, double> baseline)
    {
        if (!double.IsFinite(requested) || !baseline.ContainsKey(column)) return;
        double width = Math.Clamp(requested, column.MinWidth, column.MaxWidth);
        double remaining = width - baseline[column];
        foreach (var item in baseline) item.Key.Width = new DataGridLength(item.Value);
        column.Width = new DataGridLength(width);
        var right = baseline.Keys.Where(other => other.DisplayIndex > column.DisplayIndex && other.CanUserResize)
            .OrderBy(other => other.DisplayIndex).ToList();
        foreach (var other in right) {
            if (remaining <= 0) break;
            double shrink = Math.Min(remaining, Math.Max(0, baseline[other] - other.MinWidth));
            other.Width = new DataGridLength(baseline[other] - shrink);
            remaining -= shrink;
        }
        if (remaining < 0 && right.Count > 0)
            right[0].Width = new DataGridLength(baseline[right[0]] - remaining);
        // Once the columns on the right reach minimum width, extra width scrolls horizontally.
    }
    private void AutoFitColumn(DataGridColumn column)
    {
        if (!column.CanUserResize) return;
        var font = new Typeface(SongGrid.FontFamily, SongGrid.FontStyle, SongGrid.FontWeight, SongGrid.FontStretch);
        double pixelsPerDip = VisualTreeHelper.GetDpi(SongGrid).PixelsPerDip;
        double Measure(string text) => new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, font, SongGrid.FontSize, Brushes.White, pixelsPerDip).WidthIncludingTrailingWhitespace;
        double width = column.Header is string header ? Measure(header) + 44 : 44;
        if (column is DataGridTextColumn textColumn && textColumn.Binding is Binding binding) {
            var property = typeof(SongRow).GetProperty(binding.Path.Path);
            var rows = showingDownloads ? songs.Where(song => downloadSession.Contains(song.VideoId)) : songs;
            foreach (string text in rows.Select(song => property?.GetValue(song)?.ToString() ?? "").Distinct())
                width = Math.Max(width, Measure(text) + 30);
        }
        ResizeColumnTo(column, width, ColumnWidths());
    }
    private void SetSort(string property, ListSortDirection direction)
    {
        if (ActiveView == null) return;
        sortProperty = property;
        sortDirection = direction;
        ActiveView.CustomSort = new SongComparer(property, direction);
        foreach (var column in SongGrid.Columns)
            column.SortDirection = column.SortMemberPath == (property == "CustomPosition" ? "Position" : property) ? direction : null;
    }
    private void ResetSort_Click(object sender, RoutedEventArgs e) => SetSort("Position", ListSortDirection.Ascending);
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        EndSelectionSweep();
        if (!busy) metadataCancellation?.Cancel();
        if (!busy) return;
        e.Cancel = true;
        StatusText.Text = "Please wait for the current scan or download to finish before closing.";
    }
}
