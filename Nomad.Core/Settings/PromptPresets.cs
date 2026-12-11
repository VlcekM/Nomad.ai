using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nomad.Core.Settings;

/// <summary>
/// A saved prompt: its text under a name, and optionally the agent and model it is meant for, which loading it switches to.
/// </summary>
public sealed class PromptPreset
{
    /// <summary>
    /// What the preset is listed as; unique among the saved ones, in any case.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The prompt itself.
    /// </summary>
    public string Text { get; set; } = "";

    /// <summary>
    /// The agent (an <c>AgentBackends</c> id) loading it switches a new chat to; null keeps the chat's.
    /// </summary>
    public string? Backend { get; set; }

    /// <summary>
    /// The model loading it switches to, with <see cref="Backend"/>; null keeps the chat's.
    /// </summary>
    public string? Model { get; set; }

    /// <summary>
    /// <see cref="Model"/>'s name as it was listed when the preset was saved ("Opus 5.5"), to show without the agent's catalog.
    /// </summary>
    public string? ModelName { get; set; }

    /// <summary>
    /// Whether two presets say the same: text, agent and model (the name aside).
    /// </summary>
    public bool SameContent(PromptPreset other) => Text == other.Text && Backend == other.Backend && Model == other.Model;
}

/// <summary>
/// The JSON of saved prompts, the same in <c>prompts.json</c> (beside settings.json) as in an exported file or on the clipboard.
/// </summary>
public sealed class PromptPresetFile
{
    /// <summary>
    /// Marks the JSON as Nomad's saved prompts, and its format's version.
    /// </summary>
    public int NomadPrompts { get; set; } = 1;

    /// <summary>
    /// The prompts, in the order they are listed.
    /// </summary>
    public List<PromptPreset?> Prompts { get; set; } = [];
}

/// <summary>
/// Loads, saves and shares the saved prompts. They live in their own file beside settings.json rather than in it, so a process
/// that rewrites the settings without knowing about them (an older background daemon, say) can't drop them.
/// </summary>
public static class PromptPresetStore
{
    /// <summary>
    /// Where the saved prompts of the settings at <paramref name="settingsPath"/> are kept.
    /// </summary>
    public static string PathFor(string settingsPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "prompts.json");

    /// <summary>
    /// The saved prompts in a file; none when it is missing, unreadable or not saved prompts.
    /// </summary>
    public static List<PromptPreset> Load(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Writes the saved prompts to a file, whole or not at all.
    /// </summary>
    public static void Save(string path, IEnumerable<PromptPreset> presets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, ToJson(presets));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>
    /// The JSON that shares these prompts (a file, the clipboard).
    /// </summary>
    public static string ToJson(IEnumerable<PromptPreset> presets) =>
        JsonSerializer.Serialize(new PromptPresetFile { Prompts = [.. presets] }, PromptPresetJsonContext.Default.PromptPresetFile);

    /// <summary>
    /// The prompts some shared JSON holds: Nomad's format, or a bare list or a single prompt with a name and text. Null when it is
    /// none of those, or holds no prompt with both.
    /// </summary>
    public static List<PromptPreset>? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var usable = Deserialize(document.RootElement)?.Where(IsUsable).ToList();
            return usable is { Count: > 0 } ? usable : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The prompts in one of the shapes <see cref="Parse"/> reads, nulls and all; null for another shape.
    /// </summary>
    private static List<PromptPreset?>? Deserialize(JsonElement root)
    {
        var context = PromptPresetJsonContext.Default;
        return root.ValueKind switch
        {
            JsonValueKind.Array => root.Deserialize(context.ListPromptPreset),
            JsonValueKind.Object when root.TryGetProperty("prompts", out _) => root.Deserialize(context.PromptPresetFile)?.Prompts,
            JsonValueKind.Object => [root.Deserialize(context.PromptPreset)],
            _ => null,
        };
    }

    /// <summary>
    /// Moves a saved prompts file that can't be read out of the way (to "prompts.json.unreadable"), so the next save doesn't
    /// write over what is in it. Returns where it went; null when there is nothing to move, or it can be read.
    /// </summary>
    public static string? SetAsideUnreadable(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0 || Parse(File.ReadAllText(path)) is not null) return null;

            var aside = path + ".unreadable";
            File.Move(path, aside, overwrite: true);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves a prompt among <paramref name="presets"/>: in the place of the one with its name (in any case), else last.
    /// </summary>
    public static void Upsert(List<PromptPreset> presets, PromptPreset preset)
    {
        var index = presets.FindIndex(p => SameName(p, preset.Name));
        if (index >= 0)
        {
            presets[index] = preset;
        }
        else
        {
            presets.Add(preset);
        }
    }

    /// <summary>
    /// Adds imported prompts to <paramref name="presets"/>, losing none on either side: one the list has already (same name,
    /// same content) is skipped, and one whose name is taken by another prompt comes in as "Name (2)". Returns how many came in.
    /// </summary>
    public static int Merge(List<PromptPreset> presets, IEnumerable<PromptPreset> incoming)
    {
        var added = 0;
        foreach (var preset in incoming.Where(IsUsable))
        {
            if (presets.Any(p => SameName(p, preset.Name) && p.SameContent(preset))) continue;

            preset.Name = FreeName(presets, preset.Name.Trim());
            presets.Add(preset);
            added++;
        }

        return added;
    }

    /// <summary>
    /// <paramref name="name"/>, or "name (2)", "name (3)" and so on: the first no prompt in <paramref name="presets"/> has.
    /// </summary>
    public static string FreeName(IReadOnlyList<PromptPreset> presets, string name)
    {
        var candidate = name;
        for (var n = 2; presets.Any(p => SameName(p, candidate)); n++)
        {
            candidate = $"{name} ({n})";
        }

        return candidate;
    }

    /// <summary>
    /// Whether a prompt is listed under <paramref name="name"/>, in any case and ignoring the spaces around it.
    /// </summary>
    public static bool SameName(PromptPreset preset, string name) =>
        string.Equals(preset.Name.Trim(), name.Trim(), StringComparison.CurrentCultureIgnoreCase);

    /// <summary>
    /// Whether a prompt from a file can be listed: it has a name and some text.
    /// </summary>
    private static bool IsUsable([NotNullWhen(true)] PromptPreset? preset) =>
        preset is not null && !string.IsNullOrWhiteSpace(preset.Name) && !string.IsNullOrWhiteSpace(preset.Text);
}

/// <summary>
/// The saved prompts' JSON (source-generated, for NativeAOT).
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PromptPresetFile))]
[JsonSerializable(typeof(List<PromptPreset?>))]
[JsonSerializable(typeof(PromptPreset))]
internal sealed partial class PromptPresetJsonContext : JsonSerializerContext;
