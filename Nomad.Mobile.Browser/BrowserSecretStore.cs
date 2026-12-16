using Nomad.Mobile.Hub;

namespace Nomad.Mobile.Browser;

/// <summary>
/// Stores enrollment values in the browser's localStorage under a Nomad prefix.
/// Anyone with access to this browser profile can use the saved session until signed out.
/// </summary>
internal sealed class BrowserSecretStore : ISecretStore
{
    private const string Prefix = "nomad.mobile.";

    public string? Get(string key) => BrowserInterop.StorageGet(Prefix + key);

    public void Set(string key, string value) => BrowserInterop.StorageSet(Prefix + key, value);

    public void Remove(string key) => BrowserInterop.StorageRemove(Prefix + key);
}
