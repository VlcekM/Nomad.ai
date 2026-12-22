using Nomad.Core.Antigravity;

namespace Nomad.App.Infrastructure;

/// <summary>
/// Antigravity's models, as the CLI lists them for the signed-in account: loaded from settings at startup and refreshed by probing the CLI.
/// </summary>
public static class AntigravityCatalog
{
    private static Dictionary<string, AntigravityModel> _byId = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>In the CLI's order.</summary>
    public static IReadOnlyList<AntigravityModel> Models { get; private set; } = [];

    public static void Set(IReadOnlyList<AntigravityModel> models)
    {
        Models = models;
        _byId = models
            .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public static AntigravityModel? Find(string? id) => id is not null && _byId.TryGetValue(id, out var m) ? m : null;
}
