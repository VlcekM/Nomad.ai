using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Nomad.App.ViewModels;

namespace Nomad.App.Views;

/// <summary>
/// The + menu's Saved prompts: loading one into the composer, saving the composer's text, and sharing them by the clipboard
/// or a file.
/// </summary>
public partial class SessionView
{
    /// <summary>
    /// The file type saved prompts are exported as and imported from.
    /// </summary>
    private static readonly FilePickerFileType PromptPresetFiles = new("Nomad.ai saved prompts") { Patterns = ["*.json"] };

    /// <summary>
    /// What the menu says when there is nothing in the composer to save.
    /// </summary>
    private const string NothingToSave = "Type the prompt in the composer first, then save it here.";

    /// <summary>
    /// Opens the Saved prompts menu beside the + menu.
    /// </summary>
    private void OnPromptsRowClick(object? sender, RoutedEventArgs e) => ShowPromptsMenu();

    /// <summary>
    /// Opens the Saved prompts menu, its rows saying which won't switch this chat's agent and model.
    /// </summary>
    private void ShowPromptsMenu()
    {
        Vm?.PromptPresets.Describe(Vm);
        FlyoutBase.ShowAttachedFlyout(PromptsRow);
    }

    /// <summary>
    /// A saved prompt clicked: it goes into the composer (with its agent and model, if saved with them).
    /// </summary>
    private async void OnPromptPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: PromptPresetRow row }) return;

        HideMenus();
        await vm.PromptPresets.LoadIntoAsync(row, vm);
        FocusComposerSoon();
    }

    /// <summary>
    /// Saves the composer's text over a saved prompt.
    /// </summary>
    private void OnOverwritePromptPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: PromptPresetRow row }) return;

        if (vm.HasComposerText)
        {
            vm.PromptPresets.Overwrite(row, vm);
        }
        else
        {
            vm.PromptPresets.Problem = NothingToSave;
        }
    }

    /// <summary>
    /// Copies a saved prompt, for another Nomad's Paste copied prompts.
    /// </summary>
    private async void OnCopyPromptPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control { DataContext: PromptPresetRow row }) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        await clipboard.SetTextAsync(vm.PromptPresets.Export(row));
        vm.PromptPresets.Problem = $"Copied “{row.Name}”: Paste copied prompts adds it in another Nomad.";
    }

    /// <summary>
    /// Deletes a saved prompt.
    /// </summary>
    private void OnDeletePromptPresetClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && sender is Control { DataContext: PromptPresetRow row }) vm.PromptPresets.Delete(row);
    }

    /// <summary>
    /// Enter in the name field saves.
    /// </summary>
    private void OnPresetNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        e.Handled = true;
        SavePromptPreset();
    }

    /// <summary>
    /// The Save (or Replace) button.
    /// </summary>
    private void OnSavePromptPresetClick(object? sender, RoutedEventArgs e) => SavePromptPreset();

    /// <summary>
    /// Saves the composer's text under the typed name, or says why it can't.
    /// </summary>
    private void SavePromptPreset()
    {
        if (Vm is not { } vm) return;

        if (!vm.HasComposerText)
        {
            vm.PromptPresets.Problem = NothingToSave;
            return;
        }

        vm.PromptPresets.SaveFrom(vm);
    }

    /// <summary>
    /// Turns saving the agent and model with a prompt on or off.
    /// </summary>
    private void OnIncludeAgentClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm) vm.PromptPresets.IncludeAgent = !vm.PromptPresets.IncludeAgent;
    }

    /// <summary>
    /// Adds the prompts on the clipboard (copied from another Nomad's saved prompts).
    /// </summary>
    private async void OnPastePromptPresetsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        var text = await clipboard.TryGetTextAsync() ?? "";
        vm.PromptPresets.Import(text, "The clipboard");
    }

    /// <summary>
    /// Adds the prompts in a file (exported from another Nomad).
    /// </summary>
    private async void OnImportPromptPresetsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;

        HideMenus();
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import saved prompts",
            AllowMultiple = false,
            FileTypeFilter = [PromptPresetFiles, FilePickerFileTypes.All],
        });
        if (files.Count == 0) return;

        try
        {
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            vm.PromptPresets.Import(await reader.ReadToEndAsync(), files[0].Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            vm.PromptPresets.Problem = $"Couldn't read {files[0].Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// Writes every saved prompt to a file, to import in another Nomad.
    /// </summary>
    private async void OnExportPromptPresetsClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this) is not { } top) return;

        HideMenus();
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export saved prompts",
            SuggestedFileName = "prompts.json",
            DefaultExtension = "json",
            FileTypeChoices = [PromptPresetFiles],
            ShowOverwritePrompt = true,
        });
        if (file is null) return;

        try
        {
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);

            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(vm.PromptPresets.Export());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            vm.PromptPresets.Problem = $"Couldn't export to {file.Name}: {ex.Message}";
        }
    }
}
