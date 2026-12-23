using CommunityToolkit.Mvvm.ComponentModel;
using Nomad.App.Infrastructure;
using Nomad.Core.Agents;

namespace Nomad.App.ViewModels;

/// <summary>
/// Harness and model choices shared by the work page and its multi-issue session editor.
/// </summary>
public sealed partial class WorkAgentsViewModel : ObservableObject
{
    /// <summary>
    /// Supplies account catalogs and saves page choices independently of new-chat defaults.
    /// </summary>
    private readonly MainViewModel _main;

    /// <summary>
    /// Suppress writes while replacing the list underlying both model selectors.
    /// </summary>
    private bool _filling;

    /// <summary>
    /// The harnesses available to a normal Nomad session.
    /// </summary>
    public IReadOnlyList<AgentBackendInfo> Harnesses => AgentBackends.All;

    /// <summary>
    /// The backend that will actually receive the session.
    /// </summary>
    [ObservableProperty]
    public partial AgentBackendInfo Harness { get; set; }

    /// <summary>
    /// The current backend's model catalog.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<MenuOption> Models { get; private set; } = [];

    /// <summary>
    /// Session model for individual actions and the batch orchestrator.
    /// </summary>
    [ObservableProperty]
    public partial MenuOption? Lead { get; set; }

    /// <summary>
    /// Model the orchestrator should delegate to.
    /// </summary>
    [ObservableProperty]
    public partial MenuOption? Worker { get; set; }

    /// <summary>
    /// Restore the last harness when the page is created.
    /// </summary>
    public WorkAgentsViewModel(MainViewModel main)
    {
        _main = main;
        var id = AgentBackends.Normalize(main.Settings.WorkPageBackend ?? main.Settings.DefaultBackend);
        Harness = Harnesses.First(h => h.Id == id);
    }

    /// <summary>
    /// Update the model lists after a harness change.
    /// </summary>
    partial void OnHarnessChanged(AgentBackendInfo oldValue, AgentBackendInfo newValue)
    {
        if (oldValue is null || newValue is null) return;

        _main.Settings.WorkPageBackend = newValue.Id;
        _main.SaveSettings();
        Refresh();
    }

    /// <summary>
    /// Remember a deliberate selection, ignoring temporary nulls while the catalog changes.
    /// </summary>
    partial void OnLeadChanged(MenuOption? value)
    {
        if (_filling || value is null) return;

        _main.Settings.WorkPageModel = value.Id;
        _main.SaveSettings();
    }

    /// <summary>
    /// Restore the execution choice separately from the orchestrator.
    /// </summary>
    partial void OnWorkerChanged(MenuOption? value)
    {
        if (_filling || value is null) return;

        _main.Settings.WorkPageWorker = value.Id;
        _main.SaveSettings();
    }

    /// <summary>
    /// Display local choices immediately and only apply a later catalog to its own harness.
    /// </summary>
    public void Refresh()
    {
        var backend = Harness.Id;
        FillModels(backend);
        var load = backend switch
        {
            AgentBackends.Codex when CodexCatalog.Models.Count == 0 => _main.LoadCodexCatalogAsync(),
            AgentBackends.OpenCode when OpenCodeCatalog.Models.Count == 0 => _main.LoadOpenCodeCatalogAsync(),
            _ => null,
        };

        if (load is not null) _ = RefreshAfterLoadAsync(load, backend);
    }

    /// <summary>
    /// Keep a newer backend selection intact if the previous catalog loaded slowly.
    /// </summary>
    private async Task RefreshAfterLoadAsync(Task load, string backend)
    {
        await load;
        if (Harness.Id == backend) FillModels(backend);
    }

    /// <summary>
    /// Choose a saved model only if this harness offers it.
    /// </summary>
    private void FillModels(string backend)
    {
        var ids = ModelIds(backend);
        var fallback = _main.DefaultModelFor(backend);
        if (!string.IsNullOrEmpty(fallback) && !ids.Any(id => Same(id, fallback))) ids.Add(fallback);

        _filling = true;
        try
        {
            Models = ids.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => new MenuOption(id, Catalog.ModelName(id))).ToList();
            Lead = Find(_main.Settings.WorkPageModel) ?? Find(fallback) ?? Models.FirstOrDefault();
            Worker = Find(_main.Settings.WorkPageWorker) ?? Lead;
        }
        finally
        {
            _filling = false;
        }
    }

    /// <summary>
    /// Resolve a stored model or harness default against the available choices.
    /// </summary>
    private MenuOption? Find(string? id) => Models.FirstOrDefault(m => Same(m.Id, id));

    /// <summary>
    /// Include the full catalog, keeping starred OpenCode entries first.
    /// </summary>
    private List<string> ModelIds(string backend) => backend switch
    {
        AgentBackends.OpenCode => [.. _main.Settings.OpenCodeFavorites, .. OpenCodeCatalog.Models.Select(m => m.Id)],
        AgentBackends.Codex => [.. CodexCatalog.Models.Select(m => m.Id)],
        AgentBackends.Antigravity => [.. Catalog.AvailableAntigravityModels(_main.Settings.AntigravityModels).Select(m => m.Id)],
        _ => [.. Catalog.Models.Select(m => m.Id)],
    };

    /// <summary>
    /// Claude's model preference can include an extended-context suffix.
    /// </summary>
    private static bool Same(string id, string? other) =>
        other is not null && (string.Equals(id, other, StringComparison.OrdinalIgnoreCase)
            || (other.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) && other.StartsWith(id + "[", StringComparison.OrdinalIgnoreCase)));
}
