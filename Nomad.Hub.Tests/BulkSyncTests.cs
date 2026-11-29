using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Nomad.Core.Hub;
using Nomad.Core.Remote;
using Nomad.Core.Sessions;
using Nomad.Hub.Contracts;

namespace Nomad.Hub.Tests;

/// <summary>
/// Many sessions going up and coming down in a few requests (docs/hub.md §12), and one by one from a hub without the bulk endpoints.
/// </summary>
public sealed class BulkSyncTests : IDisposable
{
    private const int Count = 30;

    private readonly HubFactory _hub = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nomad-bulk-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _hub.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    #region PCs

    private sealed record Pc(string Folder, SessionStore Store, HubSync Sync, CountingHandler Requests, HttpClient Http)
    {
        public string Dir => Path.Combine(Store.ProjectsRoot, RemoteSessionScanner.ProjectDirectoryName(Folder));

        public string Transcript(string id) => Path.Combine(Dir, id + ".jsonl");
    }

    /// <summary>
    /// Counts each PC's requests by method and path; as an older hub, answers the bulk endpoints as that hub would.
    /// </summary>
    private sealed class CountingHandler(HttpMessageHandler inner, bool oldHub) : DelegatingHandler(inner)
    {
        /// <summary>
        /// The requests so far, by method and path shape.
        /// </summary>
        public ConcurrentDictionary<string, int> Counts { get; } = new();

        /// <summary>
        /// How many requests of one kind were sent.
        /// </summary>
        public int this[string request] => Counts.GetValueOrDefault(request);

        /// <summary>
        /// How many requests were sent in all.
        /// </summary>
        public int Total => Counts.Values.Sum();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var name = $"{request.Method} {Shape(path)}";
            Counts.AddOrUpdate(name, 1, (_, n) => n + 1);
            if (oldHub && request.Method == HttpMethod.Post && path is "/api/blobs/missing" or "/api/blobs/fetch" or "/api/blobs/upload")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
            }

            if (oldHub && request.Method == HttpMethod.Post && path == "/api/sessions/commit")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return base.SendAsync(request, ct);
        }

        /// <summary>
        /// A path with its hashes and session ids left out, so requests of one kind count together.
        /// </summary>
        private static string Shape(string path) => path.StartsWith("/api/blobs/") && path.Length == "/api/blobs/".Length + 64 ? "/api/blobs/{hash}"
            : path.StartsWith("/api/sessions/claude-code/") ? "/api/sessions/{id}"
            : path;
    }

    private async Task<Pc> PcAsync(string name, bool oldHub = false)
    {
        var folder = Path.Combine(_root, name, "work", "repo");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        File.WriteAllText(Path.Combine(folder, ".git", "config"), "[remote \"origin\"]\n\turl = git@github.com:Me/Repo.git\n");
        var store = new SessionStore(Path.Combine(_root, name, "projects"));
        var http = await _hub.EnrollAsync(name);
        var requests = new CountingHandler(_hub.Server.CreateHandler(), oldHub);
        var client = new HubClient(_hub.Server.BaseAddress, http.DefaultRequestHeaders.Authorization!.Parameter!, requests);
        var sync = new HubSync(client, [new ClaudeCodeFiles(store)], Path.Combine(_root, name, "hub-sync.json"), (_, _) => false);
        return new Pc(folder, store, sync, requests, http);
    }

    private static string Id(int n) => $"00000000-0000-0000-0000-{n:000000000000}";

    private static string Line(string folder, string id, string type, string text, int n)
    {
        var cwd = folder.Replace("\\", "\\\\");
        var at = $"2026-10-30T10:00:{n:00}.000Z";
        return type == "user"
            ? $$$"""{"type":"user","message":{"role":"user","content":"{{{text}}}"},"uuid":"u{{{n}}}","timestamp":"{{{at}}}","cwd":"{{{cwd}}}","sessionId":"{{{id}}}"}"""
            : $$$"""{"type":"assistant","message":{"id":"msg_{{{id}}}_{{{n}}}","model":"claude-opus-5-5","role":"assistant","content":[{"type":"text","text":"{{{text}}}"}],"usage":{"input_tokens":10,"output_tokens":{{{n}}},"cache_read_input_tokens":100,"cache_creation_input_tokens":5}},"uuid":"a{{{n}}}","timestamp":"{{{at}}}","cwd":"{{{cwd}}}","sessionId":"{{{id}}}"}""";
    }

    private static void Append(string file, params string[] lines)
    {
        File.AppendAllLines(file, lines);
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(Random.Shared.Next(1, 1000))); // Stamps must move even within a tick.
    }

    /// <summary>
    /// Writes <see cref="Count"/> sessions on a PC, each a prompt and its answer.
    /// </summary>
    private static void WriteSessions(Pc pc)
    {
        Directory.CreateDirectory(pc.Dir);
        for (var i = 0; i < Count; i++)
        {
            Append(pc.Transcript(Id(i)), Line(pc.Folder, Id(i), "user", $"Task {i}", 1), Line(pc.Folder, Id(i), "assistant", "Done.", 2));
        }
    }

    /// <summary>
    /// Points a PC's folder for the project at its own, as Settings does, so fetched sessions land in it.
    /// </summary>
    private static async Task MapProjectAsync(Pc pc)
    {
        var project = Assert.Single((await pc.Http.GetFromJsonAsync("/api/projects", HubJson.Default.ListProjectDto))!);
        await pc.Http.PutAsJsonAsync($"/api/projects/{project.Id}/folder", new ProjectFolderRequest(pc.Folder), HubJson.Default.ProjectFolderRequest);
    }

    private static void AssertSameSessions(Pc a, Pc b)
    {
        for (var i = 0; i < Count; i++)
        {
            Assert.Equal(File.ReadAllText(a.Transcript(Id(i))), File.ReadAllText(b.Transcript(Id(i))));
        }
    }

    #endregion

    [Fact]
    public async Task ManySessionsTravelInAFewRequests()
    {
        var a = await PcAsync("A");
        var b = await PcAsync("B");
        WriteSessions(a);

        // Up: one request each for which blobs are missing, the blobs, the usage and the commits; one project for them all.
        await a.Sync.SyncNowAsync();
        Assert.Equal((1, 1, 1, 1), (a.Requests["POST /api/blobs/missing"], a.Requests["POST /api/blobs/upload"], a.Requests["POST /api/usage"],
            a.Requests["POST /api/sessions/commit"]));
        Assert.Equal(0, a.Requests["PUT /api/sessions/{id}"] + a.Requests["HEAD /api/blobs/{hash}"] + a.Requests["PUT /api/blobs/{hash}"]);
        Assert.True(a.Requests.Total < 15, $"{a.Requests.Total} requests");
        await MapProjectAsync(b);

        // Down: one request for all the blobs.
        await b.Sync.SyncNowAsync();
        Assert.Equal((1, 0), (b.Requests["POST /api/blobs/fetch"], b.Requests["GET /api/blobs/{hash}"]));
        AssertSameSessions(a, b);

        // Every session goes on at A: the new turns go up as appends, together, and come down together.
        for (var i = 0; i < Count; i++)
        {
            Append(a.Transcript(Id(i)), Line(a.Folder, Id(i), "user", "More", 3));
        }

        await a.Sync.SyncNowAsync();
        await b.Sync.SyncNowAsync();
        Assert.Equal((2, 2, 2), (a.Requests["POST /api/blobs/upload"], a.Requests["POST /api/sessions/commit"], b.Requests["POST /api/blobs/fetch"]));
        AssertSameSessions(a, b);

        var report = (await a.Http.GetFromJsonAsync("/api/usage?from=2026-10-01T00:00:00Z&to=2026-11-01T00:00:00Z", HubJson.Default.UsageReport))!;
        Assert.Equal(Count, report.Rows.Sum(r => r.Calls));
    }

    [Fact]
    public async Task AnOlderHubGetsThemOneByOne()
    {
        var a = await PcAsync("A", oldHub: true);
        var b = await PcAsync("B", oldHub: true);
        WriteSessions(a);

        // Asked once whether it has the bulk endpoints, then not again.
        await a.Sync.SyncNowAsync();
        Assert.Equal((1, 0), (a.Requests["POST /api/blobs/missing"], a.Requests["POST /api/sessions/commit"]));
        Assert.Equal(Count, a.Requests["PUT /api/sessions/{id}"]);
        await MapProjectAsync(b);

        await b.Sync.SyncNowAsync();
        Assert.Equal((1, Count), (b.Requests["POST /api/blobs/fetch"], b.Requests["GET /api/blobs/{hash}"]));
        AssertSameSessions(a, b);
    }

    [Fact]
    public async Task AConflictInABatchIsSettledAloneAndTheRestGoThrough()
    {
        var a = await PcAsync("A");
        var b = await PcAsync("B");
        WriteSessions(a);
        await a.Sync.SyncNowAsync();
        await MapProjectAsync(b);
        await b.Sync.SyncNowAsync();

        // B goes on with the first session first; A goes on with it too, and with all the others.
        Append(b.Transcript(Id(0)), Line(b.Folder, Id(0), "user", "B's own turn", 3));
        await b.Sync.SyncNowAsync();
        for (var i = 0; i < Count; i++)
        {
            Append(a.Transcript(Id(i)), Line(a.Folder, Id(i), "user", "A's own turn", 3));
        }

        // The first is refused in the batch: A's copy is kept as a new session and B's takes its place; the others go up.
        await a.Sync.SyncNowAsync();
        Assert.Equal(File.ReadAllText(b.Transcript(Id(0))), File.ReadAllText(a.Transcript(Id(0))));
        var fork = Directory.GetFiles(a.Dir, "*.jsonl").Single(f => !Path.GetFileNameWithoutExtension(f).StartsWith("00000000-"));
        Assert.Contains("A's own turn", File.ReadAllText(fork));

        await b.Sync.SyncNowAsync();
        for (var i = 1; i < Count; i++)
        {
            Assert.Contains("A's own turn", File.ReadAllText(b.Transcript(Id(i))));
        }
    }

    [Fact]
    public async Task AnUploadKeepsTheGoodFramesAndSaysWhichItDidNot()
    {
        var client = await ClientAsync();
        var good = Hash("good");
        var whole = Hash("whole");
        var files = Path.Combine(_root, "files");
        Directory.CreateDirectory(files);
        var wrong = Write(files, "wrong", "not what the hash says");
        var tail = Write(files, "tail", "le");
        var right = Write(files, "good", "good");

        // Bytes that don't match their hash, a tail on a base the hub doesn't have, then a good one.
        var failed = await client.UploadBlobsAsync([
            new BlobUpload(new UploadFrame(Hash("other"), null, 0, new FileInfo(wrong).Length), wrong, 0),
            new BlobUpload(new UploadFrame(whole, Hash("who"), 3, 2), tail, 0),
            new BlobUpload(new UploadFrame(good, null, 0, 4), right, 0),
        ]);

        Assert.Equal([Hash("other"), whole], failed);
        Assert.Equal([Hash("other"), whole], await client.MissingBlobsAsync([Hash("other"), whole, good]));
    }

    [Fact]
    public async Task AFetchLeavesOutTheBlobsTheHubLacks()
    {
        var client = await ClientAsync();
        var files = Path.Combine(_root, "files");
        Directory.CreateDirectory(files);
        var here = Write(files, "here", "here");
        Assert.Empty((await client.UploadBlobsAsync([new BlobUpload(new UploadFrame(Hash("here"), null, 0, 4), here, 0)]))!);

        var got = new Dictionary<string, string>();
        var supported = await client.FetchBlobsAsync([Hash("gone"), Hash("here")], async (hash, content, ct) =>
        {
            using var reader = new StreamReader(content);
            got[hash] = await reader.ReadToEndAsync(ct);
        });

        Assert.True(supported);
        Assert.Equal(new Dictionary<string, string> { [Hash("here")] = "here" }, got);
    }

    private async Task<HubClient> ClientAsync()
    {
        var http = await _hub.EnrollAsync("A");
        return new HubClient(_hub.Server.BaseAddress, http.DefaultRequestHeaders.Authorization!.Parameter!, _hub.Server.CreateHandler());
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static string Write(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text);
        return path;
    }
}
