namespace Nomad.App.Infrastructure;

public sealed record ModelOption(string Id, string DisplayName, int Shortcut);

public sealed record ModeOption(string Id, string DisplayName, string Description, int Shortcut);

public sealed record EffortOption(string Id, string DisplayName);

/// <summary>The fixed menus of v1: models, permission modes and effort levels.</summary>
public static class Catalog
{
    /// <summary>The latest model of each family Nomad knows of, most capable first: the chips until the CLI lists newer ones.</summary>
    public static readonly IReadOnlyList<ModelOption> BuiltInModels =
    [
        new("claude-fable-5-2", "Fable 5.2", 1),
        new("claude-opus-5-5", "Opus 5.5", 2),
        new("claude-sonnet-5-5", "Sonnet 5.5", 3),
        new("claude-haiku-5-5", "Haiku 5.5", 4),
    ];

    /// <summary>
    /// The latest model of each family, most capable first (the status-row chips and Ctrl+Shift+1…4): <see cref="BuiltInModels"/>,
    /// each moved on to a newer model of its family once the CLI lists one (<see cref="Follow"/>), so a new model needs no Nomad release.
    /// </summary>
    public static IReadOnlyList<ModelOption> Models { get; private set; } = BuiltInModels;

    /// <summary>
    /// Moves each family's chip to the newest plain model of that family among <paramref name="models"/> (the CLI's list, or the one
    /// remembered from it), when that is newer than the built-in one; "claude-opus-5-6" yes, "claude-opus-5-6[1m]" or a dated id no.
    /// True when a chip changed.
    /// </summary>
    public static bool Follow(IEnumerable<Nomad.Core.Settings.KnownModel> models)
    {
        var list = models.ToList();
        var next = BuiltInModels
            .Select(builtIn =>
            {
                var newest = list
                    .Select(m => (Model: m, Version: PlainVersion(m.Id, builtIn.Id)))
                    .Where(c => c.Version is not null && c.Version > PlainVersion(builtIn.Id, builtIn.Id))
                    .OrderByDescending(c => c.Version)
                    .FirstOrDefault();
                return newest.Model is { } m ? builtIn with { Id = m.Id, DisplayName = ModelName(m.Id) } : builtIn;
            })
            .ToList();
        if (next.SequenceEqual(Models)) return false;

        Models = next;
        return true;
    }

    /// <summary>
    /// The version of <paramref name="id"/> when it is a plain model of <paramref name="familyOf"/>'s family ("5.6" of "claude-opus-5-6"
    /// for "claude-opus-5-5"); null for another family, a "[1m]" variant or a dated id.
    /// </summary>
    private static Version? PlainVersion(string id, string familyOf)
    {
        var family = System.Text.RegularExpressions.Regex.Match(familyOf, @"^claude-([a-z]+)-", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!family.Success) return null;

        var match = System.Text.RegularExpressions.Regex.Match(id, $@"^claude-{family.Groups[1].Value}-(\d+)(?:-(\d{{1,2}}))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return null;

        return new Version(int.Parse(match.Groups[1].Value), match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0);
    }

    /// <summary>
    /// The CLI's models besides <see cref="BuiltInModels"/> (so the ones <see cref="Follow"/> moves the chips to are kept too), by family as the four are ordered, the newest of each first. Its
    /// aliases ("opus", "fable"…) by the full id of the model they name, since some name one it lists no other way.
    /// </summary>
    public static List<Nomad.Core.Settings.KnownModel> OtherModels(IEnumerable<Nomad.Core.Protocol.ModelInfo> models) =>
    [
        .. models
            .Select(Known)
            .OfType<Nomad.Core.Settings.KnownModel>()
            .Where(m => !BuiltInModels.Any(c => string.Equals(c.Id, m.Id, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(FamilyRank)
            .ThenByDescending(m => Version.TryParse(VersionPart(m.Name), out var v) ? v : new Version()),
    ];

    /// <summary>
    /// A CLI model by its full id: "claude-opus-4-8" as it is, the alias "fable" named "Fable 5.1" as "claude-fable-5-1"
    /// (the CLI's own naming); null for "default" and for an alias whose name has no version.
    /// </summary>
    private static Nomad.Core.Settings.KnownModel? Known(Nomad.Core.Protocol.ModelInfo model)
    {
        if (model.Value is not { } id) return null;

        var name = model.DisplayName ?? ModelName(id);
        if (id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)) return new() { Id = id, Name = name };

        var parts = name.Split(' ');
        var versioned = parts.Length == 2 && Models.Any(m => m.DisplayName.StartsWith(parts[0] + " ", StringComparison.OrdinalIgnoreCase))
            && parts[1].Split('.').All(p => p.Length > 0 && p.All(char.IsDigit));
        if (!versioned) return null;

        var fullId = $"claude-{parts[0].ToLowerInvariant()}-{parts[1].Replace('.', '-')}";
        return new() { Id = fullId, Name = name };
    }

    /// <summary>
    /// Where a model's family ("Opus" of "Opus 4.8") sits among the four, or after them all.
    /// </summary>
    private static int FamilyRank(Nomad.Core.Settings.KnownModel model)
    {
        var family = model.Name.Split(' ')[0];
        var index = Models.ToList().FindIndex(m => m.DisplayName.StartsWith(family + " ", StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : Models.Count;
    }

    /// <summary>
    /// "4.8" of "Opus 4.8", "5.0" of "Fable 5" (Version needs a minor).
    /// </summary>
    private static string VersionPart(string name)
    {
        var parts = name.Split(' ');
        if (parts.Length < 2) return "";

        return parts[1].Contains('.') ? parts[1] : parts[1] + ".0";
    }

    public static readonly IReadOnlyList<ModeOption> Modes =
    [
        new("auto", "Auto", "Claude handles permission decisions", 1),
        new("default", "Manual", "Always ask before making changes", 2),
        new("acceptEdits", "Accept edits", "Automatically accept all file edits", 3),
        new("plan", "Plan", "Create a plan before making changes", 4),
        new("bypassPermissions", "Bypass permissions", "Skip all permission prompts", 5),
    ];

    /// <summary>
    /// Descriptions for the permission modes supported by Antigravity.
    /// </summary>
    public static string? AntigravityModeDescription(string mode) => mode switch
    {
        "default" => "Ask before edits and commands",
        "acceptEdits" => "Approve file edits in the workspace",
        "auto" => "Approve edits and safe commands",
        "plan" => "Plan before writing code",
        "bypassPermissions" => "Skip all Antigravity permission prompts",
        _ => null,
    };

    public static readonly IReadOnlyList<EffortOption> Efforts =
    [
        new("", "Default"),
        new("low", "Low"),
        new("medium", "Medium"),
        new("high", "High"),
        new("xhigh", "Extra high"),
        new("max", "Max"),
    ];

    /// <summary>
    /// The Gemini models shown for Antigravity before the CLI reports its list.
    /// </summary>
    public static readonly IReadOnlyList<ModelOption> AntigravityModels =
    [
        new(Nomad.Core.Antigravity.AntigravityBackend.DefaultModel, "Gemini 4 Neon", 1),
        new("gemini-4-carbon", "Gemini 4 Carbon", 2),
        new("gemini-helium", "Gemini Helium", 3),
        new("gemini-4-hydrogen", "Gemini 4 Hydrogen", 4),
    ];

    /// <summary>
    /// The Antigravity models offered in menus and chips: the CLI's advertised list (in its order, with its names) when
    /// available, else the built-in list with subscription-gated Carbon hidden until confirmed.
    /// </summary>
    public static IReadOnlyList<ModelOption> AvailableAntigravityModels(IReadOnlyCollection<string>? advertised)
    {
        List<ModelOption> list;
        if (advertised is { Count: > 0 })
        {
            list = advertised
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => new ModelOption(id, AntigravityCatalog.Find(id)?.Name ?? ModelName(id), 0))
                .ToList();
        }
        else
        {
            list = AntigravityModels.Where(model => model.Id != "gemini-4-carbon").ToList();
        }

        if (list.Count == 0) list = [AntigravityModels[0]];
        return [.. list.Select((model, index) => model with { Shortcut = index + 1 })];
    }

    /// <summary>
    /// The thinking levels for an Antigravity model: from the CLI's probe when known, else inferred from the model id.
    /// </summary>
    public static IReadOnlyList<EffortOption> AntigravityEfforts(string model)
    {
        var efforts = AntigravityCatalog.Find(model)?.Efforts ?? InferAntigravityEfforts(model);
        return [Efforts[0], .. efforts.Select(e => new EffortOption(e, EffortName(e)))];
    }

    /// <summary>
    /// Fallback Antigravity thinking levels before the CLI probe has reported per-model efforts.
    /// </summary>
    public static IReadOnlyList<string> InferAntigravityEfforts(string model)
    {
        if (model.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)) return [];

        if (model.Contains("carbon", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            return ["low", "medium", "high"];
        }

        return ["low", "medium", "high", "xhigh"];
    }

    public static string ModelName(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return "Default model";
        }

        if (!id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) && AntigravityCatalog.Find(id) is { } probed)
        {
            return probed.Name;
        }

        if (AntigravityModels.FirstOrDefault(model => string.Equals(model.Id, id, StringComparison.OrdinalIgnoreCase)) is { } antigravity)
        {
            return antigravity.DisplayName;
        }

        // OpenCode's "provider/model": its name in OpenCode's catalogue, else the model part.
        if (Nomad.Core.OpenCode.OpenCodeClient.SplitModel(id) is var (_, model))
        {
            return OpenCodeCatalog.Find(id)?.Name ?? model;
        }

        // Codex's: its name in Codex's catalogue, else "GPT-6.1-Sol" from "gpt-6.1-sol".
        if (CodexCatalog.IsCodexModel(id))
        {
            return CodexCatalog.Find(id)?.Name ?? (id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
                ? "GPT" + string.Join("-", id[3..].Split('-').Select(p => p.Length > 0 && char.IsLetter(p[0]) ? Format.Capitalize(p) : p))
                : id);
        }

        foreach (var m in Models)
        {
            if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return m.DisplayName;
            }
        }

        // e.g. "claude-opus-5-5[1m]" or dated ids: match by prefix.
        foreach (var m in Models)
        {
            if (id.StartsWith(m.Id, StringComparison.OrdinalIgnoreCase))
            {
                return m.DisplayName;
            }
        }

        if (id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
        {
            return string.Join(" ", id.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(Format.Capitalize));
        }

        // Other ids ("claude-haiku-4-5-20251001", "claude-fable-5") and the aliases an Agent call names ("sonnet"):
        // "Haiku 4.5", "Fable 5", "Sonnet". A minor version has one or two digits; more are a date.
        var named = System.Text.RegularExpressions.Regex.Match(id, @"^(?:claude-)?([a-z]+)(?:-(\d+)(?:-(\d{1,2})(?!\d))?)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (named.Success)
        {
            var family = Format.Capitalize(named.Groups[1].Value.ToLowerInvariant());
            var version = named.Groups[3].Success ? $"{named.Groups[2].Value}.{named.Groups[3].Value}" : named.Groups[2].Value;
            return version.Length > 0 ? $"{family} {version}" : family;
        }

        return id;
    }

    /// <summary>Context window used for the status-row ring (Opus 5.5: 500k as in the original's panel).</summary>
    public static int ContextWindow(string? model) => model switch
    {
        null => 200_000,
        _ when OpenCodeCatalog.Find(model) is { ContextWindow: > 0 } m => m.ContextWindow,
        _ when Nomad.Core.Codex.CodexServer.ContextWindows.TryGetValue(model, out var window) => (int)window,
        _ when CodexCatalog.IsCodexModel(model) => 272_000,
        _ when model.Contains("[1m]", StringComparison.OrdinalIgnoreCase) => 1_000_000,
        _ when model.StartsWith("claude-opus-5", StringComparison.OrdinalIgnoreCase) => 500_000,
        // Antigravity compacts a Gemini chat by itself at about this size, so the ring is full where that happens.
        _ when model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) => 512_000,
        _ => 200_000,
    };

    /// <summary>What a mode does in an OpenCode session, where it differs from Claude Code's wording.</summary>
    public static string? OpenCodeModeDescription(string id) => id switch
    {
        "default" => "Ask before edits, commands and web fetches",
        "acceptEdits" => "Edit files without asking; ask before commands",
        "plan" => "Plans without editing (OpenCode's plan agent)",
        "bypassPermissions" => "Allow everything without asking",
        _ => null,
    };

    /// <summary>What a mode does in a Codex session (its approval policy and sandbox, CodexBackend.Policy).</summary>
    public static string? CodexModeDescription(string id) => id switch
    {
        "auto" => "Codex's reviewer decides what it asks for",
        "default" => "Read freely; ask before any change",
        "acceptEdits" => "Edits and commands in the folder without asking",
        "plan" => "Plans without editing (Codex's plan mode)",
        "bypassPermissions" => "Run anything, unsandboxed, without asking",
        _ => null,
    };

    public static string ModeName(string? id)
    {
        foreach (var m in Modes)
        {
            if (m.Id == id)
            {
                return m.DisplayName;
            }
        }

        return id switch
        {
            "dontAsk" => "Don't ask",
            null or "" => "Manual",
            _ => id,
        };
    }

    public static string EffortName(string? id)
    {
        foreach (var e in Efforts)
        {
            if (e.Id == (id ?? ""))
            {
                return e.DisplayName;
            }
        }

        // OpenCode's other variant names ("none", "minimal", "thinking"…).
        return Format.Capitalize(id ?? "");
    }
}
