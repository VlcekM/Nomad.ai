using Nomad.Core.Settings;

namespace Nomad.Core.Tests;

public class PromptPresetTests
{
    [Fact]
    public void SavedPromptsAreWrittenAndReadBackWithTheirAgentAndModel()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, $"prompts-{Guid.NewGuid():N}");
        try
        {
            var path = PromptPresetStore.PathFor(Path.Combine(folder, "settings.json"));
            PromptPresetStore.Save(path, [
                new PromptPreset { Name = "Review", Text = "Review this diff.", Backend = "codex", Model = "gpt-6-luna" },
                new PromptPreset { Name = "Plain", Text = "Explain it." },
            ]);

            var loaded = PromptPresetStore.Load(path);

            Assert.Equal(Path.Combine(folder, "prompts.json"), path);
            Assert.Equal(["Review", "Plain"], loaded.Select(p => p.Name));
            Assert.Equal(("codex", "gpt-6-luna"), (loaded[0].Backend, loaded[0].Model));
            Assert.Null(loaded[1].Backend);
            Assert.DoesNotContain("\"backend\": null", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AMissingOrBrokenFileHasNoPrompts()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, $"prompts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "prompts.json");
            Assert.Empty(PromptPresetStore.Load(path));

            File.WriteAllText(path, "{ not json");
            Assert.Empty(PromptPresetStore.Load(path));

            // Kept out of the way of the next save.
            Assert.Equal(path + ".unreadable", PromptPresetStore.SetAsideUnreadable(path));
            Assert.False(File.Exists(path));
            Assert.Equal("{ not json", File.ReadAllText(path + ".unreadable"));
            Assert.Null(PromptPresetStore.SetAsideUnreadable(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void SharedJsonIsReadInEachShapeAndJunkIsNot()
    {
        var shared = PromptPresetStore.ToJson([new PromptPreset { Name = "A", Text = "Do a." }]);

        Assert.Equal("A", Assert.Single(PromptPresetStore.Parse(shared)!).Name);
        Assert.Equal("B", Assert.Single(PromptPresetStore.Parse("""[{"name":"B","text":"Do b."}]""")!).Name);
        Assert.Equal("C", Assert.Single(PromptPresetStore.Parse("""{"Name":"C","Text":"Do c."}""")!).Name);
        Assert.Null(PromptPresetStore.Parse("""{"name":"No text"}"""));
        Assert.Null(PromptPresetStore.Parse("""{"dark":{"Accent":"#fff"}}"""));
        Assert.Null(PromptPresetStore.Parse("hello"));
        Assert.Null(PromptPresetStore.Parse("42"));
        Assert.Null(PromptPresetStore.Parse("[null]"));
        Assert.Null(PromptPresetStore.Parse("""{"prompts":[null]}"""));
        Assert.Equal("D", Assert.Single(PromptPresetStore.Parse("""{"prompts":[null,{"name":"D","text":"Do d."}]}""")!).Name);
    }

    [Fact]
    public void SavingUnderATakenNameReplacesThatPromptInPlace()
    {
        var presets = new List<PromptPreset>
        {
            new() { Name = "First", Text = "1" },
            new() { Name = "Review", Text = "old" },
            new() { Name = "Last", Text = "3" },
        };

        PromptPresetStore.Upsert(presets, new PromptPreset { Name = "review ", Text = "new" });
        PromptPresetStore.Upsert(presets, new PromptPreset { Name = "Another", Text = "4" });

        Assert.Equal(["First", "review ", "Last", "Another"], presets.Select(p => p.Name));
        Assert.Equal("new", presets[1].Text);
    }

    [Fact]
    public void ImportingSkipsWhatIsThereAndRenamesWhatClashes()
    {
        var presets = new List<PromptPreset>
        {
            new() { Name = "Review", Text = "Review this." },
            new() { Name = "Plan", Text = "Plan it." },
            new() { Name = "Plan (2)", Text = "Plan it better." },
        };

        var added = PromptPresetStore.Merge(presets, [
            new PromptPreset { Name = "Review", Text = "Review this." },
            new PromptPreset { Name = "plan", Text = "Plan something else." },
            new PromptPreset { Name = "New", Text = "Something new." },
        ]);

        Assert.Equal(2, added);
        Assert.Equal(["Review", "Plan", "Plan (2)", "plan (3)", "New"], presets.Select(p => p.Name));
    }
}
