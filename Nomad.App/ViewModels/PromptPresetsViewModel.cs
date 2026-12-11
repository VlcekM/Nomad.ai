using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Nomad.Core.Agents;
using Nomad.Core.Settings;

namespace Nomad.App.ViewModels;

/// <summary>
/// The saved prompts (the composer's + menu › Saved prompts), shared by every chat: saving the composer's text under a name,
/// optionally with its agent and model, loading one back, saving over one, deleting, and sharing them as JSON.
/// </summary>
public sealed partial class PromptPresetsViewModel : ObservableObject
{
    #region List

    /// <summary>
    /// How long a deleted row takes to fold away before it leaves the list (<c>c:Fold</c>'s 200 ms, and a frame).
    /// </summary>
    private static readonly TimeSpan FoldTime = TimeSpan.FromMilliseconds(230);

    /// <summary>
    /// Where the saved prompts are kept (prompts.json beside the settings).
    /// </summary>
    private readonly string _path;

    /// <summary>
    /// The saved prompts as they are written to <see cref="_path"/>.
    /// </summary>
    private readonly List<PromptPreset> _presets;

    /// <summary>
    /// Loads the saved prompts kept beside the settings at <paramref name="settingsPath"/>. A file that can't be read is moved
    /// out of the way first (and said), so saving doesn't write over what is in it.
    /// </summary>
    public PromptPresetsViewModel(string settingsPath)
    {
        _path = PromptPresetStore.PathFor(settingsPath);
        if (PromptPresetStore.SetAsideUnreadable(_path) is { } aside) Problem = $"The saved prompts couldn't be read; the file is kept as {aside}.";

        _presets = PromptPresetStore.Load(_path);
        foreach (var preset in _presets)
        {
            Rows.Add(new PromptPresetRow(preset));
        }
    }

    /// <summary>
    /// The saved prompts' rows, in their order; a deleted one stays while it folds away.
    /// </summary>
    public ObservableCollection<PromptPresetRow> Rows { get; } = [];

    /// <summary>
    /// Whether any prompt is saved (else the menu says how to save one).
    /// </summary>
    public bool HasPresets => _presets.Count > 0;

    /// <summary>
    /// Deletes a saved prompt; its row folds away first.
    /// </summary>
    public void Delete(PromptPresetRow row)
    {
        if (!_presets.Remove(row.Preset)) return;

        Persist();
        row.IsShown = false;
        DispatcherTimer.RunOnce(() => Rows.Remove(row), FoldTime);
        OnListChanged();
    }

    /// <summary>
    /// Puts a prompt in the list in the place of the one with its name, else last (its row unfolding in).
    /// </summary>
    private void Put(PromptPreset preset)
    {
        PromptPresetStore.Upsert(_presets, preset);
        var row = Rows.FirstOrDefault(r => r.IsShown && PromptPresetStore.SameName(r.Preset, preset.Name));
        if (row is not null)
        {
            row.Preset = preset;
        }
        else
        {
            AddRow(preset);
        }

        Persist();
        OnListChanged();
    }

    /// <summary>
    /// Adds a row that unfolds in once it is laid out.
    /// </summary>
    private void AddRow(PromptPreset preset)
    {
        var row = new PromptPresetRow(preset) { IsShown = false };
        Rows.Add(row);
        Dispatcher.UIThread.Post(() => row.IsShown = true, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Writes the list to <see cref="_path"/>; a failure is said in the menu, and the list stays as it is here.
    /// </summary>
    private void Persist()
    {
        try
        {
            PromptPresetStore.Save(_path, _presets);
            Problem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Problem = $"Couldn't save the prompts: {ex.Message}";
        }
    }

    /// <summary>
    /// The list changed: what depends on it follows.
    /// </summary>
    private void OnListChanged()
    {
        OnPropertyChanged(nameof(HasPresets));
        OnPropertyChanged(nameof(SaveLabel));
    }

    #endregion

    #region Saving

    /// <summary>
    /// The name the composer's text is saved under (the menu's field).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveLabel), nameof(CanSave))]
    public partial string NewName { get; set; } = "";

    /// <summary>
    /// Whether saving keeps the chat's agent and model with the text, so loading it switches to them.
    /// </summary>
    [ObservableProperty]
    public partial bool IncludeAgent { get; set; }

    /// <summary>
    /// What saving went wrong with, or what an import did; shown under the list until the next action.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? Problem { get; set; }

    /// <summary>
    /// Whether <see cref="Problem"/> has something to say.
    /// </summary>
    public bool HasProblem => Problem is not null;

    /// <summary>
    /// "Replace" when a prompt is saved under the name already, else "Save".
    /// </summary>
    public string SaveLabel => _presets.Any(p => PromptPresetStore.SameName(p, NewName)) ? "Replace" : "Save";

    /// <summary>
    /// Whether a name is typed to save under.
    /// </summary>
    public bool CanSave => !string.IsNullOrWhiteSpace(NewName);

    /// <summary>
    /// Saves a chat's composer text under <see cref="NewName"/> (with its agent and model when <see cref="IncludeAgent"/>), over a
    /// prompt saved under that name. Returns whether it was saved: there is a name and some text.
    /// </summary>
    public bool SaveFrom(SessionViewModel session)
    {
        if (!CanSave || string.IsNullOrWhiteSpace(session.ComposerText)) return false;

        Put(PresetFrom(session, NewName.Trim(), IncludeAgent));
        NewName = "";
        return true;
    }

    /// <summary>
    /// Saves a chat's composer text over a saved prompt, keeping its name, and its agent and model if it had them (the chat's now).
    /// </summary>
    public void Overwrite(PromptPresetRow row, SessionViewModel session)
    {
        if (string.IsNullOrWhiteSpace(session.ComposerText)) return;

        Put(PresetFrom(session, row.Preset.Name, row.Preset.Backend is not null));
    }

    /// <summary>
    /// A preset of a chat's composer text, under a name, with the chat's agent and model or without.
    /// </summary>
    private static PromptPreset PresetFrom(SessionViewModel session, string name, bool withAgent) => new()
    {
        Name = name,
        Text = session.ComposerText,
        Backend = withAgent ? session.Backend : null,
        Model = withAgent && !string.IsNullOrEmpty(session.Model) ? session.Model : null,
        ModelName = withAgent && !string.IsNullOrEmpty(session.Model) ? session.ModelName : null,
    };

    #endregion

    #region Loading

    /// <summary>
    /// Puts a saved prompt in a chat's composer (after what is typed there, so nothing is lost). One saved with an agent and model
    /// switches a new chat to them; a chat past its first prompt keeps its agent, and takes the model only if the agent is the same.
    /// </summary>
    public async Task LoadIntoAsync(PromptPresetRow row, SessionViewModel session)
    {
        var preset = row.Preset;
        session.ComposerText = string.IsNullOrWhiteSpace(session.ComposerText)
            ? preset.Text
            : session.ComposerText.TrimEnd() + "\n\n" + preset.Text;

        // An agent this Nomad doesn't have (from a newer one, shared), or one a chat past its first prompt can't switch to: the
        // text only.
        if (preset.Backend is not { } backend || !AgentBackends.All.Any(b => b.Id == backend)) return;
        if (session.Backend != backend && !session.IsNew) return;

        // A new chat takes them as they are, not as the next chats' defaults (as picking them in the menus makes them); a chat
        // with a conversation switches its model as the menu does, asking first when that rereads the conversation.
        // A model the agent doesn't list on this PC (OpenCode connected to other providers, say) leaves the chat's.
        if (session.IsNew) session.Backend = backend;

        if (preset.Model is not { Length: > 0 } model || !session.KnowsModel(model)) return;

        if (session.IsNew)
        {
            session.Model = model;
        }
        else
        {
            await session.SelectModelAsync(model);
        }
    }

    /// <summary>
    /// Notes on each row whether loading it in <paramref name="session"/> switches to its agent and model, and why not (the menu
    /// is about to open there).
    /// </summary>
    public void Describe(SessionViewModel session)
    {
        foreach (var row in Rows)
        {
            row.NotHere = WhyNotHere(row.Preset, session);
        }
    }

    /// <summary>
    /// Why loading a preset in a chat puts in only its text, though it was saved with an agent and model; null when it switches.
    /// </summary>
    private static string? WhyNotHere(PromptPreset preset, SessionViewModel session)
    {
        if (preset.Backend is not { } backend) return null;

        if (!AgentBackends.All.Any(b => b.Id == backend)) return $"This Nomad has no agent \"{backend}\": only the text goes in.";

        var agent = AgentBackends.Name(backend);
        if (session.Backend != backend && !session.IsNew)
        {
            return $"This chat runs on {session.BackendName}, so only the text goes in; in a new chat it switches to {agent}.";
        }

        var knowsModel = preset.Model is not { Length: > 0 } model || session.Backend != backend || session.KnowsModel(model);
        return knowsModel ? null : $"{agent} doesn't list {preset.ModelName ?? preset.Model} on this PC: the chat keeps its model.";
    }

    #endregion

    #region Sharing

    /// <summary>
    /// The JSON that shares one saved prompt, or all of them.
    /// </summary>
    public string Export(PromptPresetRow? row = null) => PromptPresetStore.ToJson(row is null ? _presets : [row.Preset]);

    /// <summary>
    /// Adds the prompts in shared JSON (a file, the clipboard), keeping every saved one: the same prompt again is skipped, and one
    /// whose name is taken comes in renamed. Says what happened under the list; returns how many came in.
    /// </summary>
    public int Import(string json, string from)
    {
        if (PromptPresetStore.Parse(json) is not { } incoming)
        {
            Problem = $"{from} has no saved prompts in it.";
            return 0;
        }

        var before = _presets.Count;
        var added = PromptPresetStore.Merge(_presets, incoming);
        foreach (var preset in _presets.Skip(before))
        {
            AddRow(preset);
        }

        Persist();
        OnListChanged();
        Problem ??= added switch
        {
            0 => $"The prompts in {from} are saved already.",
            1 => $"Added 1 prompt from {from}.",
            _ => $"Added {added} prompts from {from}.",
        };
        return added;
    }

    #endregion
}

/// <summary>
/// A saved prompt's row in the menu: its name, its text's first line, and the agent and model it switches to.
/// </summary>
public sealed partial class PromptPresetRow(PromptPreset preset) : ObservableObject
{
    /// <summary>
    /// The saved prompt; replaced when it is saved over.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Preview), nameof(AgentLine), nameof(HasAgent))]
    public partial PromptPreset Preset { get; set; } = preset;

    /// <summary>
    /// Whether the row is in the list (it unfolds as it is added, and folds away as it is deleted).
    /// </summary>
    [ObservableProperty]
    public partial bool IsShown { get; set; } = true;

    /// <summary>
    /// The prompt's name.
    /// </summary>
    public string Name => Preset.Name;

    /// <summary>
    /// The text's first line that has something on it.
    /// </summary>
    public string Preview => Preset.Text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    /// <summary>
    /// "Codex · GPT-6 Luna": what loading it switches to; empty when it keeps the chat's.
    /// </summary>
    public string AgentLine => Preset.Backend is not { } backend
        ? ""
        : string.Join(" · ", new[] { AgentBackends.Name(backend), Preset.ModelName ?? Preset.Model }.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>
    /// Whether loading it switches the agent and model.
    /// </summary>
    public bool HasAgent => Preset.Backend is not null;

    /// <summary>
    /// Why loading it in the chat whose menu is open puts in only the text (its agent line dims, saying so); null when it switches.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppliesHere), nameof(AgentTip))]
    public partial string? NotHere { get; set; }

    /// <summary>
    /// Whether loading it in the chat whose menu is open switches to its agent and model.
    /// </summary>
    public bool AppliesHere => NotHere is null;

    /// <summary>
    /// The agent line's tooltip: what loading it does here.
    /// </summary>
    public string AgentTip => NotHere ?? "Loading it switches a new chat to this agent and model";
}
