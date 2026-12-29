using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MCDM;

public static partial class TorrentEngine
{
    static IEnumerable<(string Key, string Value)> Fields(Uri url)
    {
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2) yield return (Uri.UnescapeDataString(parts[0]).ToLowerInvariant(), Uri.UnescapeDataString(parts[1]));
        }
    }

    public static Uri? Normalize(Uri url)
    {
        if (!url.IsAbsoluteUri || !url.OriginalString.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return null;
        var fields = Fields(url).ToArray();
        var topic = fields.FirstOrDefault(f => f.Key == "xt" &&
            Regex.IsMatch(f.Value, @"\Aurn:btih:(?:[a-f0-9]{40}|[a-z2-7]{32})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Value;
        if (topic == null) return null;
        var hash = topic[9..];
        var tail = string.Concat(fields.Where(f => f.Key is "tr" or "dn").Select(f => "&" + f.Key + "=" + Uri.EscapeDataString(f.Value)));
        return Uri.TryCreate("magnet:?xt=urn:btih:" + (hash.Length == 40 ? hash.ToLowerInvariant() : hash.ToUpperInvariant()) + tail,
            UriKind.Absolute, out var result) ? result : null;
    }

    public static bool Accepts(Uri url) => url.IsAbsoluteUri &&
        ((url.Scheme is "http" or "https" && url.Host.Length != 0) || Normalize(url) != null);
    public static string DisplayName(Uri url) => Fields(url).FirstOrDefault(f => f.Key == "dn").Value ?? "Torrent";
    public static string Folder(DownloadItem item) => Path.Combine(item.Directory, $"Torrent-{item.Id}");
    public static string MetadataDir(DownloadItem item) => Path.Combine(Folder(item), ".metadata");

    public static void CheckFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(L.T("Invalid torrent folder."));
    }

    public static void ReadFiles(DownloadItem item, byte[] bytes)
    {
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        if (item.MetadataDigest != null && item.MetadataDigest != digest)
            throw new InvalidDataException(L.T("Torrent metadata changed. Import it again."));
        var files = TorrentMetadata.Parse(bytes);
        item.MetadataDigest = digest;
        item.TorrentFiles = files;
        if (item.SelectedTorrentFiles is not { } selection) return;
        if (selection.Length == 0 || selection.Any(n => n < 1 || n > files.Count) || selection.Distinct().Count() != selection.Length)
            throw new InvalidDataException(L.T("Select at least one torrent file."));
        // Check existing path components before allowing aria2 to resume on disk.
        foreach (var file in files)
        {
            var path = Folder(item);
            foreach (var part in file.Path.Split('/'))
            {
                path = Path.Combine(path, part);
                if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException(L.T("Invalid torrent folder."));
            }
        }
    }

    [GeneratedRegex(@"\[#[a-fA-F0-9]+\s+(\d+)B?/(\d+)B?\([^)]*\).*?\bDL:(\d+)B?")]
    private static partial Regex ProgressLine();

    public static (long Received, long Total, long Speed)? Progress(string line)
    {
        var m = ProgressLine().Match(line);
        if (line.Contains("[METADATA]") || !m.Success || !long.TryParse(m.Groups[1].Value, out long got) ||
            !long.TryParse(m.Groups[2].Value, out long total) || total <= 0 || !long.TryParse(m.Groups[3].Value, out long speed)) return null;
        return (Math.Min(got, total), total, speed);
    }

    public static async Task Run(string input, string folder, int[]? selected, Action<string> report,
                                CancellationToken token, bool localTest = false)
    {
        bool metadata = selected == null;
        var exe = Path.Combine(VideoDownloader.ToolsDirectory, "aria2c.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException(L.T("aria2c.exe is missing from Tools."));
        var start = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            WorkingDirectory = folder
        };
        start.Environment["LC_ALL"] = "C";
        string flag = metadata ? "true" : "false";
        string[] args = ["--no-conf=true", "--no-netrc=true", "--stop-with-process=" + Environment.ProcessId,
            "--dir=" + folder, "--seed-time=0", "--check-integrity=true", "--auto-save-interval=1",
            "--enable-color=false", "--human-readable=false", "--summary-interval=1", "--show-console-readout=true",
            "--console-log-level=notice", "--download-result=full", "--bt-save-metadata=" + flag, "--bt-metadata-only=" + flag,
            "--allow-overwrite=false", "--auto-file-renaming=false", "--listen-port=49152-65535",
            "--dht-listen-port=49152-65535", "--dht-file-path=" + Path.Combine(folder, ".dht.dat"),
            "--dht-file-path6=" + Path.Combine(folder, ".dht6.dat")];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (localTest)
        {
            start.ArgumentList.Add("--interface=127.0.0.1");
            start.ArgumentList.Add("--enable-dht=false");
            start.ArgumentList.Add("--enable-dht6=false");
            start.ArgumentList.Add("--enable-peer-exchange=false");
        }
        if (selected != null) start.ArgumentList.Add("--select-file=" + string.Join(',', selected.Order()));
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(input);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("aria2c");
        process.StandardInput.Close();
        using var stop = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
        async Task Drain(StreamReader reader)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (line.Length != 0) report(line.Length > 2048 ? line[..2048] : line);
        }
        await Task.WhenAll(Drain(process.StandardOutput), Drain(process.StandardError), process.WaitForExitAsync()).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new IOException(L.T("Torrent download failed (aria2 exit code %lld).", process.ExitCode));
    }
}

public sealed partial class DownloadStore
{
    readonly Dictionary<Guid, CancellationTokenSource> torrents = [];

    public DownloadItem ImportTorrent(string path, bool showSelection = true)
    {
        var bytes = TorrentMetadata.Read(path);
        var item = new DownloadItem
        {
            Kind = DownloadKind.Torrent, Url = new Uri(Path.GetFullPath(path)), Directory = Settings.DownloadDirectory,
            FileName = Path.GetFileNameWithoutExtension(path), State = DownloadState.Paused
        };
        TorrentEngine.ReadFiles(item, bytes);
        TorrentEngine.CheckFolder(TorrentEngine.Folder(item));
        TorrentEngine.CheckFolder(TorrentEngine.MetadataDir(item));
        File.WriteAllBytes(Path.Combine(TorrentEngine.MetadataDir(item), "import.torrent"), bytes);
        Items.Insert(0, item);
        ScheduleSave();
        if (showSelection) DetailWindows.Show(item.Id, this);
        return item;
    }

    public void SelectFiles(DownloadItem item, int[] selected)
    {
        if (!item.ChoosingFiles || selected.Length == 0 || !Items.Contains(item)) return;
        item.SelectedTorrentFiles = selected;
        item.TotalBytes = selected.Sum(i => item.TorrentFiles![i - 1].Length);
        Resume(item.Id);
    }

    async void StartTorrent(DownloadItem item)
    {
        var id = item.Id;
        using var cancel = new CancellationTokenSource();
        torrents.Add(id, cancel);
        var folder = TorrentEngine.Folder(item);
        var meta = TorrentEngine.MetadataDir(item);
        item.State = DownloadState.Probing;
        item.Stage = L.T("Fetching torrent metadata…");
        item.Speed = 0;
        item.Changed();
        // All store and window updates stay on the WPF dispatcher.
        void Report(string line) => OnUi(() =>
        {
            if (cancel.IsCancellationRequested || torrents.GetValueOrDefault(id) != cancel) return;
            string log = item.Log + line + "\n";
            item.Log = log.Length > 6000 ? log[^6000..] : log;
            if (TorrentEngine.Progress(line) is { } p && item.State == DownloadState.Downloading)
            {
                item.ReceivedBytes = p.Received;
                item.TotalBytes = p.Total;
                item.Speed = p.Speed;
            }
            item.Changed();
        });
        try
        {
            await Task.Yield();
            cancel.Token.ThrowIfCancellationRequested();
            TorrentEngine.CheckFolder(folder);
            TorrentEngine.CheckFolder(meta);
            if (item.TorrentFiles == null)
            {
                var magnet = TorrentEngine.Normalize(item.Url) ?? throw new InvalidDataException(L.T("Invalid magnet link."));
                await TorrentEngine.Run(magnet.AbsoluteUri, meta, null, Report, cancel.Token);
            }
            cancel.Token.ThrowIfCancellationRequested();
            var paths = Directory.GetFiles(meta, "*.torrent");
            if (paths.Length != 1) throw new InvalidDataException(L.T("Torrent metadata could not be read."));
            TorrentEngine.ReadFiles(item, TorrentMetadata.Read(paths[0]));
            if (item.SelectedTorrentFiles == null)
            {
                item.State = DownloadState.Paused;
                item.Changed();
                DetailWindows.Show(id, this);
                return;
            }
            item.State = DownloadState.Downloading;
            item.Stage = "BitTorrent";
            item.Changed();
            await TorrentEngine.Run(paths[0], folder, item.SelectedTorrentFiles, Report, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            long total = 0;
            foreach (int n in item.SelectedTorrentFiles)
            {
                var file = item.TorrentFiles![n - 1];
                var path = Path.Combine(folder, file.Path);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Length)
                    throw new IOException(L.T("Incomplete torrent file: %@", file.Path));
                MarkOfTheWeb(path, item.Url, null);
                total += file.Length;
            }
            item.ReceivedBytes = item.TotalBytes = total;
            item.Speed = 0;
            item.FinalPath = folder;
            item.CompletedAt = DateTime.Now;
            item.State = DownloadState.Completed;
            item.Changed();
            NotifyCompleted(item);
            DetailWindows.DidComplete(id, Settings.AutoCloseDetail);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            item.State = DownloadState.Failed;
            item.ErrorMessage = ex.Message;
            item.Speed = 0;
            item.Changed();
        }
        finally
        {
            torrents.Remove(id);
            ScheduleSave();
            PumpQueue();
        }
    }
}
