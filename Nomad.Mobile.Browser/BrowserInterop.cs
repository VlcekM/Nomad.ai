using System.Runtime.InteropServices.JavaScript;

namespace Nomad.Mobile.Browser;

internal static partial class BrowserInterop
{
    private const string ModuleName = "nomadBrowser";

    public static Task InitializeAsync() => JSHost.ImportAsync(ModuleName, "../nomad-browser.js");

    [JSImport("getOrigin", ModuleName)]
    public static partial string GetOrigin();

    [JSImport("hideLoading", ModuleName)]
    public static partial void HideLoading();

    [JSImport("storageGet", ModuleName)]
    public static partial string? StorageGet(string key);

    [JSImport("storageSet", ModuleName)]
    public static partial void StorageSet(string key, string value);

    [JSImport("storageRemove", ModuleName)]
    public static partial void StorageRemove(string key);

    [JSImport("saveDownload", ModuleName)]
    public static partial string SaveDownload(string name, string mimeType, byte[] bytes);

    [JSImport("triggerDownload", ModuleName)]
    public static partial bool TriggerDownload(string id);

    [JSImport("copyText", ModuleName)]
    public static partial Task CopyTextAsync(string text);
}
