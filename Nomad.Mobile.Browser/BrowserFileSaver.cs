namespace Nomad.Mobile.Browser;

/// <summary>
/// Saves files sent by an agent by triggering a browser download.
/// </summary>
internal sealed class BrowserFileSaver : IFileSaver
{
    private string? _justDownloaded;

    public string Where => "your browser's Downloads";

    public async Task<string> SaveAsync(string name, string type, Stream content, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var id = BrowserInterop.SaveDownload(name, type, buffer.ToArray());
        _justDownloaded = id;
        return id;
    }

    public bool Open(string saved, string type)
    {
        if (string.Equals(_justDownloaded, saved, StringComparison.Ordinal))
        {
            _justDownloaded = null;
            return true;
        }

        return BrowserInterop.TriggerDownload(saved);
    }
}
