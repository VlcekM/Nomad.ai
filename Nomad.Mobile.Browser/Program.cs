using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Media;
using Nomad.Mobile;
using Nomad.Mobile.Hub;
using Nomad.Mobile.ViewModels;

[assembly: SupportedOSPlatform("browser")]

namespace Nomad.Mobile.Browser;

internal static class Program
{
    private static async Task Main()
    {
        await BrowserInterop.InitializeAsync();

        var origin = BrowserInterop.GetOrigin();
        AppServices.Store = new BrowserSecretStore();
        AppServices.DefaultDeviceName = "Work browser";
        AppServices.Installer = null;
        AppServices.ReleaseFeed = null;
        AppServices.Files = new BrowserFileSaver();
        AppServices.CopyText = BrowserInterop.CopyTextAsync;

        if (Uri.TryCreate(origin, UriKind.Absolute, out var pageUri)
            && pageUri.Scheme == Uri.UriSchemeHttp
            && pageUri.IsLoopback)
        {
            EnrollLink.PlainHttpAllowed = url => url.IsLoopback;
        }

        await BuildAvaloniaApp()
            .WithInterFont()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = "fonts:Inter#Inter",
                FontFallbacks =
                [
                    new FontFallback
                    {
                        FontFamily = new FontFamily("avares://Nomad.Mobile.Browser/Assets/Fonts#Noto Sans SC"),
                    },
                ],
            })
            .StartBrowserAppAsync("out");

        BrowserInterop.HideLoading();

        // Pre-fill the Connect screen with this page's own origin when serving behind the same origin as the hub.
        if (App.Main?.Connect is { } connect
            && string.IsNullOrWhiteSpace(connect.Address)
            && !string.IsNullOrWhiteSpace(origin))
        {
            connect.Address = origin;
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>();
}
