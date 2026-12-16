using Nomad.Core.Agents;
using Nomad.Core.Antigravity;
using Nomad.Core.Hub;
using Nomad.Core.Runtime;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Tests;

[Collection("AntigravityTitles")]
public class RenameTests
{
    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void ACustomTitleRecordRenamesTheSessionEvenAfterALineWithoutNewline()
    {
        var file = Path.Combine(AppContext.BaseDirectory, $"rename-{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(file, File.ReadAllText(FixturePath("session-titles.jsonl")).TrimEnd('\n', '\r'));
        try
        {
            SessionStore.AppendCustomTitle(file, "11111111-2222-3333-4444-555555555555", "Renamed \"quoted\" title");
            var info = new FileInfo(file);

            var summary = SessionStore.ReadSummary(file, info.Length, info.LastWriteTimeUtc);

            Assert.Equal("Renamed \"quoted\" title", summary?.Title);
            Assert.Equal("Renamed \"quoted\" title", summary?.CustomTitle);
            Assert.All(File.ReadAllLines(file).Where(l => l.Length > 0), l => Assert.NotNull(TranscriptRecord.Parse(l)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// The full name, past the sidebar's length, is what Nomad compares to tell its own rename from another's.
    /// </summary>
    [Fact]
    public void TheNewestCustomTitleIsKeptUnshortenedAndAGeneratedTitleIsNotOne()
    {
        var file = Path.Combine(AppContext.BaseDirectory, $"rename-{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(file, File.ReadAllText(FixturePath("session-titles.jsonl")).Replace("\"custom-title\"", "\"x-custom-title\""));
        try
        {
            var info = new FileInfo(file);
            Assert.Null(SessionStore.ReadSummary(file, info.Length, info.LastWriteTimeUtc)?.CustomTitle);

            var name = "A name long enough that the sidebar shortens it, renamed from the Claude app on a phone";
            SessionStore.AppendCustomTitle(file, "11111111-2222-3333-4444-555555555555", "An older name");
            SessionStore.AppendCustomTitle(file, "11111111-2222-3333-4444-555555555555", name);
            info.Refresh();

            var summary = SessionStore.ReadSummary(file, info.Length, info.LastWriteTimeUtc);

            Assert.Equal(name, summary?.CustomTitle);
            Assert.Equal(SessionTitles.Shorten(name), summary?.Title);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task DaemonMobileHostRenamesAntigravitySessionEvenWhenNotYetInSettingsAndUpdatesTitleImmediately()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nomad-rename-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var prevAgyFolder = AntigravityTitles.DataFolder;
        AntigravityTitles.DataFolder = Path.Combine(tempRoot, "agy-data");
        try
        {
            var settingsPath = Path.Combine(tempRoot, "settings.json");
            var settings = new NomadSettings { LastFolder = tempRoot };
            var store = new SessionStore(projectsRoot: Path.Combine(tempRoot, "projects"));
            await using var host = new SessionHost(store);
            await using var client = new HubClient(new Uri("http://127.0.0.1:1"), "test-secret");
            await using var mobile = new DaemonMobileHost(
                host,
                store,
                client,
                settingsPath,
                () => settings,
                mutate =>
                {
                    mutate(settings);
                    return true;
                },
                () => true);

            var id = Guid.NewGuid().ToString();
            var result = await client.InputRequested!(
                AgentBackends.Antigravity,
                id,
                new ChatInput("rename", Text: "New Gemini Title", Id: "req-1"),
                "Phone");

            Assert.True(result.Ok);
            Assert.Equal("New Gemini Title", AntigravityTitles.Read(id));
            Assert.True(settings.AntigravitySessions.TryGetValue(id, out var saved));
            Assert.Equal("New Gemini Title", saved.Title);
            Assert.Equal("New Gemini Title", saved.CustomTitle);

            var chatSettings = await client.SettingsRequested!(AgentBackends.Antigravity, id);
            Assert.Equal("New Gemini Title", chatSettings.Title);
        }
        finally
        {
            AntigravityTitles.DataFolder = prevAgyFolder;
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DaemonMobileHostRenamesClaudeTranscriptAndInvalidatesCachedTitleImmediately()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nomad-rename-claude-" + Guid.NewGuid().ToString("N"));
        var projDir = Path.Combine(tempRoot, "projects", "test-proj");
        Directory.CreateDirectory(projDir);
        try
        {
            var sessionId = "11111111-2222-3333-4444-555555555555";
            var file = Path.Combine(projDir, sessionId + ".jsonl");
            File.WriteAllText(file, File.ReadAllText(FixturePath("session-titles.jsonl")));

            var settings = new NomadSettings { LastFolder = tempRoot };
            var store = new SessionStore(projectsRoot: Path.Combine(tempRoot, "projects"));
            await using var host = new SessionHost(store);
            await using var client = new HubClient(new Uri("http://127.0.0.1:1"), "test-secret");
            await using var mobile = new DaemonMobileHost(
                host,
                store,
                client,
                Path.Combine(tempRoot, "settings.json"),
                () => settings,
                mutate => { mutate(settings); return true; },
                () => true);

            // Warm the closed-session title cache before renaming.
            var before = await client.SettingsRequested!(AgentBackends.ClaudeCode, sessionId);
            Assert.NotEqual("Fresh Mobile Name", before.Title);

            var result = await client.InputRequested!(
                AgentBackends.ClaudeCode,
                sessionId,
                new ChatInput("rename", Text: "Fresh Mobile Name", Id: "req-2"),
                "Phone");

            Assert.True(result.Ok);

            // Immediate follow-up SettingsOfAsync must see the new name, not the stale 15-second cache.
            var after = await client.SettingsRequested!(AgentBackends.ClaudeCode, sessionId);
            Assert.Equal("Fresh Mobile Name", after.Title);

            // A subsequent rename outside the daemon (e.g. Desktop or /rename) must override the cached phone rename.
            SessionStore.AppendCustomTitle(file, sessionId, "Renamed Outside Later");
            mobile.InvalidateTitles();
            var outside = await client.SettingsRequested!(AgentBackends.ClaudeCode, sessionId);
            Assert.Equal("Renamed Outside Later", outside.Title);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
