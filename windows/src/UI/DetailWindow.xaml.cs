using System.ComponentModel;
using System.Windows;

namespace MCDM;

/// Per-download window (IDM style): status, segment bar and connection table. Turns into a "completed" view at the end.
public partial class DetailWindow : Window
{
    public const double FullHeight = 610, CompactHeight = 385, CompletedHeight = 340;
    readonly DownloadStore store;
    readonly System.Collections.ObjectModel.ObservableCollection<DownloadItem> tracked = [];
    readonly Dictionary<Guid, int[]> pendingSelections = [];
    DownloadItem? item;
    Guid id => item!.Id;
    bool showDetails = true;
    public sealed record ConnRow(int Index, string Received, string Start, string Info);

    public DetailWindow(DownloadStore store)
    {
        this.store = store;
        InitializeComponent();
        Picker.ItemsSource = tracked;
        store.Items.CollectionChanged += OnListChanged;
        Closed += (_, _) =>
        {
            store.Items.CollectionChanged -= OnListChanged;
            if (item != null) item.PropertyChanged -= OnItemChanged;
        };
    }

    public void Track(DownloadItem next)
    {
        if (!tracked.Contains(next)) tracked.Add(next);
        Picker.SelectedItem = next;
    }

    public void Dismiss(Guid key)
    {
        if (tracked.FirstOrDefault(i => i.Id == key) is not { } removed) return;
        tracked.Remove(removed);
        pendingSelections.Remove(key);
        if (tracked.Count == 0) Close();
        else if (Picker.SelectedItem == null) Picker.SelectedIndex = 0;
    }

    void Picked(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (item != null)
        {
            item.PropertyChanged -= OnItemChanged;
            if (item.ChoosingFiles) pendingSelections[id] = SelectedIds();
        }
        item = Picker.SelectedItem as DownloadItem;
        if (item == null) return;
        item.PropertyChanged += OnItemChanged;
        Bar.Item = item;
        if (item.ChoosingFiles) Files.ItemsSource = null;
        Render();
    }

    void OnListChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var old in tracked.Where(x => !store.Items.Contains(x)).ToArray()) Dismiss(old.Id);
    }

    int[] SelectedIds() => Files.SelectedItems.Cast<TorrentFile>().Select(f => f.Id).Order().ToArray();

    void FileSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateSelectionTotal();

    void UpdateSelectionTotal()
    {
        StartFiles.IsEnabled = Files.SelectedItems.Count > 0;
        SelectedTotal.Text = L.T("%lld selected • %@", Files.SelectedItems.Count,
            Fmt.Size(Files.SelectedItems.Cast<TorrentFile>().Sum(f => f.Length)));
    }

    void StartFiles_Click(object sender, RoutedEventArgs e)
    {
        if (item != null) store.SelectFiles(item, SelectedIds());
    }

    void CancelSelection_Click(object sender, RoutedEventArgs e)
    {
        if (item != null) store.Remove(id);
    }

    void SelectAll_Click(object sender, RoutedEventArgs e) => Files.SelectAll();
    void Clear_Click(object sender, RoutedEventArgs e) => Files.UnselectAll();

    void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (item == null) return;
        var target = item;
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = target.Directory };
        if (dialog.ShowDialog(this) == true) store.SetDirectory(target, dialog.FolderName);
    }

    void OnItemChanged(object? sender, PropertyChangedEventArgs e) => Render();

    void Render()
    {
        if (item is not { } it) return;
        bool done = it.State == DownloadState.Completed;
        bool select = it.ChoosingFiles && it.State == DownloadState.Paused;
        Title = (it.TotalBytes > 0 && !done ? $"{(int)(it.Progress * 100)}% · " : "") + it.FileName;
        ActivePanel.Visibility = done || select ? Visibility.Collapsed : Visibility.Visible;
        CompletedPanel.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
        SelectionPanel.Visibility = select ? Visibility.Visible : Visibility.Collapsed;
        var targetHeight = done ? CompletedHeight : it.WaitingForStart && it.State == DownloadState.Queued ? CompactHeight : select || showDetails ? FullHeight : CompactHeight;
        if (targetHeight != lastHeight)
        {
            lastHeight = targetHeight;
            Height = Math.Min(SystemParameters.WorkArea.Height, targetHeight);
        }
        if (select)
        {
            if (Files.ItemsSource == it.TorrentFiles) return;
            Files.ItemsSource = it.TorrentFiles;
            if (pendingSelections.TryGetValue(id, out var ids))
            {
                foreach (int index in ids) Files.SelectedItems.Add(it.TorrentFiles![index - 1]);
                UpdateSelectionTotal();
            }
            else Files.SelectAll();
        }
        else if (done) RenderCompleted(it);
        else RenderActive(it);
    }
    double lastHeight;

    void RenderActive(DownloadItem it)
    {
        UrlText.Text = it.Url.AbsoluteUri;
        StatusText.Text = it.State switch
        {
            DownloadState.Probing when it.Kind == DownloadKind.Torrent => it.Stage,
            DownloadState.Queued when it.WaitingForStart => L.T("Not started"),
            DownloadState.Downloading when it.Kind == DownloadKind.Video => it.Stage.Length == 0 ? L.T("Downloading with yt-dlp…") : it.Stage,
            DownloadState.Downloading => L.T("Receiving data…"),
            DownloadState.Failed => it.ErrorMessage ?? L.T("Error"),
            _ => it.State.Label(),
        };
        StatusText.Foreground = it.State == DownloadState.Failed ? (System.Windows.Media.Brush)FindResource("Bad") : Foreground;
        SizeText.Text = it.TotalBytes > 0 ? Fmt.Size(it.TotalBytes) : L.T("Unknown");
        DownloadedText.Text = it.TotalBytes > 0 ? $"{Fmt.Size(it.ReceivedBytes)}  ({(int)(it.Progress * 100)}%)" : Fmt.Size(it.ReceivedBytes);
        RateText.Text = it.State == DownloadState.Downloading ? Fmt.Speed(it.Speed) : "—";
        EtaText.Text = it.Eta is double eta ? Fmt.Duration(eta) : "—";
        ResumeText.Text = it.Kind == DownloadKind.Torrent ? "BitTorrent" : it.Kind == DownloadKind.Video ? "yt-dlp"
            : it.SupportsRanges ? L.T("Yes")
            : it.State is DownloadState.Queued or DownloadState.Probing ? "?" : L.T("No");
        SaveToText.Text = it.FinalPath ?? store.DestinationPath(it);
        Progress.Value = it.TotalBytes > 0 ? it.Progress : 0;

        DetailsButton.Content = showDetails ? L.T("<< Hide Details") : L.T("Show Details >>");
        bool waiting = it.State == DownloadState.Queued && it.WaitingForStart;
        bool running = it.State.IsActive() || (it.State == DownloadState.Queued && !waiting);
        ChangeFolder.Visibility = waiting && it.Kind != DownloadKind.Torrent && it.ReceivedBytes == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailsButton.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        PrimaryButton.Content = waiting ? L.T("Start Download") : running ? L.T("Pause") : L.T("Resume");
        PrimaryButton.IsDefault = !running;
        SecondButton.Content = running ? L.T("Cancel") : L.T("Remove from List");

        DetailsPanel.Visibility = showDetails && !waiting ? Visibility.Visible : Visibility.Collapsed;
        bool video = it.Kind != DownloadKind.File;
        Connections.Visibility = Bar.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        LogBox.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        DetailsCaption.Text = it.Kind == DownloadKind.Torrent ? "BitTorrent · aria2" : video ? L.T("yt-dlp output") : L.T("Start positions and download progress by connections");
        if (video)
        {
            var log = it.Log.Length == 0 ? L.T("Waiting…") : it.Log;
            if (LogBox.Text != log)
            {
                LogBox.Text = log;
                LogBox.ScrollToEnd();
            }
        }
        else
        {
            var rows = ConnectionRows(it);
            if (Connections.ItemsSource is not List<ConnRow> old || !old.SequenceEqual(rows)) Connections.ItemsSource = rows;
        }
    }

    static List<ConnRow> ConnectionRows(DownloadItem it)
    {
        if (it.Segments.Count == 0)
        {
            if (it.State == DownloadState.Queued) return [];
            var info = it.State switch
            {
                DownloadState.Probing => L.T("Sending GET…"),
                DownloadState.Downloading => L.T("Receiving data… (single stream)"),
                DownloadState.Paused => L.T("Paused"),
                _ => it.State.Label(),
            };
            return [new ConnRow(1, Fmt.Size(it.ReceivedBytes), Fmt.Size(0), info)];
        }
        return it.Segments.Select((s, i) => new ConnRow(i + 1, Fmt.Size(s.Received), Fmt.Size(s.Start),
            s.IsDone ? L.T("Completed")
            : it.State == DownloadState.Downloading ? (s.Received == 0 ? L.T("Sending GET…") : L.T("Receiving data…"))
            : it.State == DownloadState.Paused ? L.T("Paused")
            : it.State.Label())).ToList();
    }

    void RenderCompleted(DownloadItem it)
    {
        DoneName.Text = it.FileName;
        DoneSize.Text = Fmt.Size(it.TotalBytes);
        DoneLocation.Text = it.Kind == DownloadKind.Torrent ? store.DestinationDirectory(it) : it.FinalPath != null ? Path.GetDirectoryName(it.FinalPath) : store.DestinationDirectory(it);
        DoneUrl.Text = it.Url.AbsoluteUri;
        DoneAt.Text = it.CompletedAt?.ToString("g") ?? "";
    }

    void Details_Click(object sender, RoutedEventArgs e)
    {
        showDetails = !showDetails;
        Height = showDetails ? FullHeight : CompactHeight;
        Render();
    }

    void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (item == null) return;
        if (item.State.IsActive() || item.State == DownloadState.Queued && !item.WaitingForStart) store.Pause(id); else store.Resume(id);
    }

    void Second_Click(object sender, RoutedEventArgs e)
    {
        if (item == null) return;
        if (item.State.IsActive() || item.State == DownloadState.Queued && !item.WaitingForStart) store.Cancel(id);
        else store.Remove(id);
    }

    void Close_Click(object sender, RoutedEventArgs e) => Dismiss(id);
    void Reveal_Click(object sender, RoutedEventArgs e) { if (item != null) store.RevealInExplorer(item); }
    void Open_Click(object sender, RoutedEventArgs e) { if (item != null) { store.Open(item); Dismiss(id); } }
}

/// Only downloads the user has opened appear in the switcher.
public static class DetailWindows
{
    static DetailWindow? window;

    public static void Show(Guid id, DownloadStore store)
    {
        if (store.Items.FirstOrDefault(i => i.Id == id) is not { } item) return;
        if (window == null)
        {
            window = new DetailWindow(store);
            window.Closed += (_, _) => window = null;
        }
        var w = window;
        w.Track(item);
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        if (!w.IsVisible) w.Show();
        w.Activate();
    }

    public static void DidComplete(Guid id, bool autoClose)
    {
        if (autoClose) window?.Dismiss(id);
    }
}
