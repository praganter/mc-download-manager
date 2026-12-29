namespace MCDM;

public sealed partial class DownloadStore
{
    readonly Dictionary<string, DateTime> passThrough = [];
    readonly Queue<DownloadItem> pendingBrowserPrompts = [];
    bool prompting;

    public string[] BypassHosts
    {
        get
        {
            var now = DateTime.UtcNow;
            foreach (var entry in passThrough.Where(p => p.Value <= now).ToArray()) passThrough.Remove(entry.Key);
            return passThrough.Keys.ToArray();
        }
    }

    static Uri? Referrer(DownloadItem item) =>
        Uri.TryCreate(item.Headers.GetValueOrDefault("Referer"), UriKind.Absolute, out var u)
        && u.Scheme is "http" or "https" ? u : null;

    void OfferBrowser(DownloadItem item)
    {
        pendingBrowserPrompts.Enqueue(item);
        if (prompting) return;
        prompting = true;
        OnUi(() =>
        {
            try
            {
                while (pendingBrowserPrompts.TryDequeue(out var failed))
                {
                    if (!Items.Contains(failed) || failed.State != DownloadState.Failed) continue;
                    var host = Referrer(failed)?.Host ?? failed.Url.Host;
                    var result = Dialogs.Ask(L.T("Download in the browser instead?"),
                        $"{failed.FileName}\n{failed.ErrorMessage}",
                        [L.T("Download in Browser"), L.T("Retry Here"), L.T("Close")],
                        L.T("Always leave downloads from %@ to the browser", host));
                    if (result.Checked) Settings.SetBrowserOnly(host, true);
                    if (!Items.Contains(failed) || failed.State != DownloadState.Failed) continue;
                    if (result.Button == 0) HandOff(failed);
                    if (result.Button == 1) Resume(failed.Id);
                }
            }
            finally { prompting = false; }
        });
    }

    public void HandOff(DownloadItem item)
    {
        if (item.Kind != DownloadKind.File || item.Url.Scheme is not ("http" or "https")) return;
        var page = Referrer(item);
        foreach (var host in new[] { page?.Host, item.Url.Host })
            if (AppSettings.SiteKey(host) is string key) passThrough[key] = DateTime.UtcNow.AddMinutes(3);
        var target = item.LastHttpStatus is 401 or 403 or 404 or 410 ? page ?? item.Url : item.Url;
        BrowserIntegration.OpenDownload(item.SourceBrowser, target);
    }
}
