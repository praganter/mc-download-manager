using System.IO.Pipes;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MCDM;

public static class TorrentLinks
{
    static readonly string PipeName = "MCDownloadManager.Open." + System.Diagnostics.Process.GetCurrentProcess().SessionId;

    public static bool Accepts(string value) => value.Length <= 32767 &&
        ((value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var u)
          && TorrentEngine.Normalize(u) != null)
        || (Path.IsPathFullyQualified(value) && !value.StartsWith('\\') && !value.StartsWith('/') &&
            value.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)));

    public static bool Pick(Window owner)
    {
        var dialog = new OpenFileDialog { Filter = "BitTorrent (*.torrent)|*.torrent", Multiselect = true };
        if (dialog.ShowDialog(owner) != true) return false;
        bool added = false;
        foreach (var path in dialog.FileNames) added |= Open(path);
        return added;
    }

    public static bool Open(string input)
    {
        if (!Accepts(input)) return false;
        try
        {
            if (input.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                App.Store.Add(new NewDownloadRequest(new Uri(input)));
            else App.Store.ImportTorrent(input);
            return true;
        }
        catch (Exception e) { Dialogs.Info(L.T("Could not open torrent"), e.Message, true); return false; }
    }

    public static bool Forward(string value)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            using var writer = new StreamWriter(pipe);
            writer.Write(value);
            return true;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return false; }
    }

    public static async Task Listen(Dispatcher dispatcher)
    {
        while (!dispatcher.HasShutdownStarted)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                using var reader = new StreamReader(pipe);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var buffer = new char[32768];
                int count = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                string input = new(buffer, 0, count);
                if (Accepts(input)) _ = dispatcher.InvokeAsync(() => Open(input));
            }
            catch (OperationCanceledException) { }
            catch (IOException) { await Task.Delay(500).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { return; }
        }
    }

    // Register as an available handler. The user picks defaults in Windows Settings.
    public static void Register()
    {
        try
        {
            const string app = "MC Download Manager";
            const string caps = @"Software\MCDownloadManager\Capabilities";
            var exe = Environment.ProcessPath!;
            using var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications");
            registered.SetValue(app, caps);
            using var info = Registry.CurrentUser.CreateSubKey(caps);
            info.SetValue("ApplicationName", app);
            info.SetValue("ApplicationDescription", "MC Download Manager • BitTorrent");
            foreach (var (id, name, category) in new[] { ("MCDM.Magnet", "magnet", "UrlAssociations"), ("MCDM.Torrent", ".torrent", "FileAssociations") })
            {
                using var prog = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + id);
                prog.SetValue("", app);
                if (name == "magnet") prog.SetValue("URL Protocol", "");
                using var command = prog.CreateSubKey(@"shell\open\command");
                command.SetValue("", $"\"{exe}\" \"%1\"");
                using var associations = info.CreateSubKey(category);
                associations.SetValue(name, id);
            }
            Shell.Open("ms-settings:defaultapps?registeredAppUser=" + Uri.EscapeDataString(app));
        }
        catch (Exception e) { Dialogs.Info("MC Download Manager", e.Message, true); }
    }
}
