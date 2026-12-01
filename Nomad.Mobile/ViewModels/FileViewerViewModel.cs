using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nomad.Core.Files;

namespace Nomad.Mobile.ViewModels;

/// <summary>
/// Built-in viewer overlay for a file the agent sent: shows images, Markdown, and plain text directly from memory without
/// saving to Downloads first, with a separate Download button when the user wants a copy on disk.
/// </summary>
public sealed partial class FileViewerViewModel : ObservableObject
{
    private readonly ChatViewModel _chat;
    private CancellationTokenSource? _statusClear;

    public FileViewerViewModel(ChatViewModel chat, SentFileViewModel file)
    {
        _chat = chat;
        File = file;
        Kind = file.PreviewKind;
        File.Disposing += OnFileDisposing;
    }

    public SentFileViewModel File { get; }

    public FilePreviewKind Kind { get; }

    public string Name => File.Name;

    public string Subtitle => Kind switch
    {
        FilePreviewKind.Markdown => "Markdown",
        FilePreviewKind.Image => File.OriginalSize is { } orig ? $"{orig.Width} × {orig.Height}"
            : Image is { } img ? $"{img.PixelSize.Width} × {img.PixelSize.Height}"
            : "Image",
        FilePreviewKind.Text => Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "Text",
        _ => "File",
    };

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMarkdown), nameof(CanCopy))]
    public partial string? MarkdownText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsText), nameof(CanCopy))]
    public partial string? PlainText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImage), nameof(Subtitle))]
    public partial Bitmap? Image { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand))]
    public partial bool IsDownloading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial bool StatusIsProblem { get; set; }

    public bool IsMarkdown => MarkdownText is not null;

    public bool IsText => PlainText is not null;

    public bool IsImage => Image is not null;

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    public bool HasStatus => !string.IsNullOrEmpty(Status);

    public bool CanCopy => IsMarkdown || IsText;

    public string CopyText => MarkdownText ?? PlainText ?? "";

    public async Task LoadAsync()
    {
        ErrorText = null;
        if (Kind == FilePreviewKind.Image)
        {
            if (File.Picture is { } cached)
            {
                Image = cached;
                return;
            }

            IsLoading = true;
            try
            {
                var (picture, error) = await _chat.FetchPictureForViewerAsync(File);
                if (picture is not null)
                {
                    Image = picture;
                }
                else
                {
                    ErrorText = error ?? "Couldn't load this image for preview. Use Download to save a copy.";
                }
            }
            finally
            {
                IsLoading = false;
            }

            return;
        }

        if (Kind is FilePreviewKind.Markdown or FilePreviewKind.Text)
        {
            if (File.CachedText is { } cached)
            {
                ApplyText(cached);
                return;
            }

            IsLoading = true;
            try
            {
                var (text, error) = await _chat.FetchTextForViewerAsync(File);
                if (text is not null)
                {
                    File.CachedText = text;
                    ApplyText(text);
                }
                else
                {
                    ErrorText = error ?? "Couldn't preview this file. Use Download to save a copy.";
                }
            }
            finally
            {
                IsLoading = false;
            }
        }
    }

    private void ApplyText(string text)
    {
        if (Kind == FilePreviewKind.Markdown)
        {
            MarkdownText = text;
        }
        else
        {
            PlainText = text;
        }
    }

    public void ShowCopied() => ShowStatus("Copied to clipboard.", problem: false);

    public void ShowStatus(string text, bool problem)
    {
        _statusClear?.Cancel();
        Status = text;
        StatusIsProblem = problem;
        var clear = _statusClear = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(problem ? 10 : 4), clear.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                AppServices.Post(() =>
                {
                    if (ReferenceEquals(_statusClear, clear))
                    {
                        Status = null;
                    }
                });
            }
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    private void Close()
    {
        Detach();
        _chat.CloseFileViewer();
    }

    /// <summary>Unsubscribes from the file and clears any reference to its bitmap before the viewer closes.</summary>
    internal void Detach()
    {
        _statusClear?.Cancel();
        File.Disposing -= OnFileDisposing;
        Image = null;
    }

    private void OnFileDisposing()
    {
        Detach();
        if (ReferenceEquals(_chat.FileViewer, this))
        {
            _chat.CloseFileViewer();
        }
    }

    private bool CanDownload => !IsDownloading;

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAsync()
    {
        IsDownloading = true;
        try
        {
            var (message, problem) = await _chat.DownloadSentFileAsync(File);
            ShowStatus(message, problem);
        }
        finally
        {
            IsDownloading = false;
        }
    }
}
