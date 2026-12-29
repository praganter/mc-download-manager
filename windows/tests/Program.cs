using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using MCDM;

static class Checks
{
    static void Assert(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/MCDownloadManager;component/UI/Styles.xaml") });
        int result = 1;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await Run(args); result = 0; }
            catch (Exception e) { Console.Error.WriteLine(e); }
            finally { app.Shutdown(); }
        });
        app.Run();
        return result;
    }

    static async Task Until(Func<bool> ready, DownloadItem item)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!ready())
        {
            if (DateTime.UtcNow > deadline || item.State == DownloadState.Failed)
                throw new Exception($"{item.State} {item.ErrorMessage}\n{item.Log}");
            await Task.Delay(100);
        }
    }

    static async Task Run(string[] args)
    {
        var root = args[0];
        var source = args[1];
        var url = new Uri(args[2]);
        var magnet = TorrentEngine.Normalize(url)!;
        Assert(magnet.AbsoluteUri == args[2], "magnet normalization");
        Assert(TorrentEngine.Normalize(new Uri("magnet:?xt=urn:btmh:1234")) == null, "v2");
        Assert(TorrentEngine.Normalize(new Uri("magnet:?xt=urn:btih:" + new string('b', 32))) != null, "base32");
        Assert(TorrentEngine.Progress("[#001a 150B/200B(75%) CN:1 DL:20B]") == (150, 200, 20), "progress");
        Assert(TorrentEngine.Progress("[METADATA] [#abc 1B/3B(33%) DL:2B]") == null, "metadata progress");
        var payload = Path.Combine(root, "downloads");
        Directory.CreateDirectory(payload);
        var original = TorrentMetadata.Read(source);
        Assert(TorrentMetadata.Parse(original).Count == 2, "file list");
        foreach (var invalid in new [] {"../xx.bin", "CON.a.bin", @"ab\cd.bin", "abc:d.bin", "first.bi."})
        {
            var bytes = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(original).Replace("first.bin", invalid));
            try { TorrentMetadata.Parse(bytes); throw new Exception("accepted invalid name " + invalid); }
            catch (InvalidDataException) { }
        }

        var settings = new AppSettings { DownloadDirectory = payload, AutoStart = false, WatchClipboard = false,
            ShowDetailOnStart = false, NotifyOnComplete = false, OrganizeByCategory = false, CheckForUpdates = false };
        using (var port = new TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            port.Start();
            settings.ServerPort = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
        }
        var store = new DownloadStore(settings, root);
        var server = new ServerController(store, settings);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{settings.ServerPort}/") };
        http.DefaultRequestHeaders.Add("X-MCDM-Extension", "opera");
        http.DefaultRequestHeaders.Add("X-MCDM-Extension-Version", BrowserIntegration.BundledVersion);
        var response = await http.PostAsync("site", new StringContent("""{"host":"www.Example.org","browserOnly":true}""", Encoding.UTF8, "application/json"));
        Assert(response.IsSuccessStatusCode && settings.BrowserOnlySites.SequenceEqual(["example.org"]), "site rule");
        using var ping = JsonDocument.Parse(await http.GetStringAsync("ping"));
        Assert(ping.RootElement.GetProperty("extensionVersion").GetString() == "1.4.1" &&
               server.IsExtensionConnected("opera"), "extension version");
        server.Stop();

        var ordinary = store.Add(new NewDownloadRequest(new Uri(new Uri(args[3]), "/range")));
        var held = store.Add(new NewDownloadRequest(new Uri(new Uri(args[3]), "/range")));
        var details = new DetailWindow(store);
        details.Track(ordinary);
        details.Track(held);
        details.Measure(new Size(710, 610));
        details.Arrange(new Rect(0, 0, 710, 610));
        details.Dismiss(held.Id);
        store.Resume(ordinary.Id);
        await Until(() => ordinary.IsFinished, ordinary);
        Assert(ordinary.FileName == "plain.bin" && ordinary.ReceivedBytes == 8388608 && !ordinary.SupportsRanges, "range fallback");
        Assert(held.State == DownloadState.Queued && held.WaitingForStart, "auto-start off");
        store.Remove(held.Id);
        Console.WriteLine("PASS: parser, multi-download detail view, queue, browser rules, HTTP fallback");

        if (!args.Contains("--torrent"))
        {
            details.Close();
            store.Shutdown();
            return;
        }

        var metadata = Path.Combine(root, "metadata");
        Directory.CreateDirectory(metadata);
        await TorrentEngine.Run(magnet.AbsoluteUri, metadata, null, Console.WriteLine, CancellationToken.None, localTest: true);
        var fetched = Directory.GetFiles(metadata, "*.torrent").Single();
        Assert(TorrentMetadata.Parse(TorrentMetadata.Read(fetched)).SequenceEqual(TorrentMetadata.Parse(original)), "metadata");
        Console.WriteLine("PASS: metadata via local magnet");

        var item = store.ImportTorrent(source, showSelection: false);
        File.Delete(source);
        details.Track(item);
        details.Measure(new Size(710, 610));
        details.Arrange(new Rect(0, 0, 710, 610));
        details.Close();
        store.SelectFiles(item, [2]);
        await Until(() => item.ReceivedBytes > 0, item);
        Assert(!item.IsFinished, "missed pause");
        store.Pause(item.Id);
        store.Shutdown();
        await Task.Delay(1000);
        var restored = new DownloadStore(settings, root);
        var resumed = restored.Items.Single(i => i.Id == item.Id);
        Assert(resumed.State == DownloadState.Paused && resumed.SelectedTorrentFiles!.SequenceEqual([2]), "restored selection");
        restored.Resume(item.Id);
        await Until(() => resumed.IsFinished, resumed);
        var output = Path.Combine(resumed.FinalPath!, "sample");
        Assert(!File.Exists(Path.Combine(output, "first.bin")), "unselected file");
        Assert(File.ReadAllBytes(Path.Combine(output, "second.bin")).SequenceEqual(
            File.ReadAllBytes(Path.Combine(root, "seed", "sample", "second.bin"))), "payload");
        restored.Shutdown();
        Console.WriteLine("PASS: selective transfer, pause, persistence, restart, byte-for-byte verification");
    }
}
