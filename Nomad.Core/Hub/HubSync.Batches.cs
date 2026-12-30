using System.Diagnostics;
using Nomad.Core.Sessions;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// The bulk half of <see cref="HubSync"/>: sessions go up and come down many to a request (docs/hub.md §12) instead of a few
/// requests each, which made a sync of many sessions slow. A hub without the bulk endpoints gets the requests one by one.
/// </summary>
public sealed partial class HubSync
{
    #region Push

    /// <summary>
    /// The most sessions prepared, uploaded and committed together. Opaque backends export to temporary files, so not too many.
    /// </summary>
    private const int PushBatch = 50;

    /// <summary>
    /// The most bytes of blobs one upload request carries; a bigger blob goes alone.
    /// </summary>
    private const long UploadBytes = 32L * 1024 * 1024;

    /// <summary>
    /// The most hashes one request names (the hub takes up to 2000).
    /// </summary>
    private const int HashBatch = 1000;

    /// <summary>
    /// Uploads the sessions that changed here, <see cref="PushBatch"/> at a time.
    /// </summary>
    private async Task PushManyAsync(List<(ISessionFiles Backend, LocalSession Local, SyncedSession? Known)> pending, CancellationToken ct)
    {
        if (pending.Count == 0) return;
        var checkpoint = Stopwatch.StartNew();
        var batches = pending.OrderBy(p => Priority(p.Local.SessionId)).ThenByDescending(p => p.Local.LastActivityUtc).Chunk(PushBatch);
        Task sending = Task.CompletedTask;
        try
        {
            var done = 0;
            foreach (var batch in batches)
            {
                // Only independent file reads overlap the preceding upload. Database exports stay serial.
                var parallel = batch.All(p => p.Backend is ClaudeCodeFiles or CodexFiles);
                if (!parallel) await sending.ConfigureAwait(false);
                var prepared = new PreparedPush?[batch.Length];
                var handedOff = false;
                try
                {
                    var timer = Stopwatch.StartNew();
                    await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length), new ParallelOptions
                    {
                        CancellationToken = ct,
                        MaxDegreeOfParallelism = parallel ? 3 : 1,
                    }, async (i, token) =>
                    {
                        var (backend, local, known) = batch[i];
                        try
                        {
                            prepared[i] = await PrepareAsync(backend, local, known, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                        {
                            Status?.Invoke($"Couldn't upload {local.Title}: {ex.Message}");
                        }
                    }).ConfigureAwait(false);
                    Trace.WriteLine($"Hub prepare {batch.Length}: {timer.ElapsedMilliseconds} ms");
                    await sending.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    var ready = new List<PreparedPush>();
                    for (var i = 0; i < prepared.Length; i++)
                    {
                        if (prepared[i] is not { } push) continue;
                        if (_isBusy(push.Backend.Backend, push.Local.SessionId))
                        {
                            prepared[i] = null;
                            push.Backend.Release(push.Payload);
                            continue;
                        }

                        ready.Add(push);
                    }
                    handedOff = true;
                    sending = SendBatchAsync(ready, done, pending.Count, checkpoint, ct);
                    done += batch.Length;
                }
                finally
                {
                    if (!handedOff)
                        foreach (var p in prepared.OfType<PreparedPush>()) p.Backend.Release(p.Payload);
                }
            }
        }
        finally
        {
            try { await sending.ConfigureAwait(false); }
            finally { Save(); }
        }

        ReportProgress(true, "Uploading", pending.Count, pending.Count);
    }

    private async Task SendBatchAsync(List<PreparedPush> prepared, int done, int total, Stopwatch checkpoint, CancellationToken ct)
    {
        try
        {
            foreach (var push in prepared)
            {
                _activeSessionKey = Key(push.Backend.Backend, push.Local.SessionId);
                ReportProgress(true, "Uploading", done++, total, push.Local.Title);
                SessionSynced?.Invoke(push.Backend.Backend, push.Local.SessionId);
            }

            var timer = Stopwatch.StartNew();
            await PostUsageAsync([.. prepared.SelectMany(p => p.FreshUsage)], ct).ConfigureAwait(false);
            var usage = timer.ElapsedMilliseconds;
            var changed = prepared.Where(p => !RememberIfUnchanged(p)).ToList();
            await UploadManyAsync(changed, ct).ConfigureAwait(false);
            var uploaded = timer.ElapsedMilliseconds;
            await CommitManyAsync(changed, ct).ConfigureAwait(false);
            Trace.WriteLine($"Hub usage {usage} ms, upload {uploaded - usage} ms, commit {timer.ElapsedMilliseconds - uploaded} ms");
            Checkpoint(checkpoint);
        }
        finally
        {
            _activeSessionKey = null;
            foreach (var push in prepared)
            {
                push.Backend.Release(push.Payload);
                SessionSynced?.Invoke(push.Backend.Backend, push.Local.SessionId);
            }
        }
    }

    private void Checkpoint(Stopwatch timer)
    {
        if (timer.Elapsed < TimeSpan.FromSeconds(3)) return;
        Save();
        timer.Restart();
    }

    /// <summary>
    /// Uploads the blobs of these sessions the hub lacks, in a few requests. What doesn't land is uploaded whole by the commit's
    /// missing-blobs answer, session by session; a hub without bulk endpoints gets them session by session at once.
    /// </summary>
    private async Task UploadManyAsync(List<PreparedPush> changed, CancellationToken ct)
    {
        var wanted = WantedBlobs(changed);
        if (wanted.Count == 0) return;

        var asked = wanted.Keys.Concat(wanted.Values.Select(w => w.Before?.Hash).OfType<string>()).Distinct().ToList();
        if (await MissingAsync(asked, ct).ConfigureAwait(false) is not { } missing)
        {
            await UploadEachAsync(changed, ct).ConfigureAwait(false);
            return;
        }

        var uploads = new List<BlobUpload>();
        foreach (var (hash, blob) in wanted.Where(w => missing.Contains(w.Key)))
        {
            uploads.Add(await PlanUploadAsync(hash, blob, missing, ct).ConfigureAwait(false));
        }

        await SendUploadsAsync(uploads, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A blob to upload: its file, its size, and the version of that file the hub had from this PC before (null if none).
    /// </summary>
    private sealed record WantedBlob(string FullPath, long Length, SessionFileDto? Before);

    /// <summary>
    /// The blobs of these sessions the hub may lack (not the ones it had from this PC last time), by hash.
    /// </summary>
    private static Dictionary<string, WantedBlob> WantedBlobs(List<PreparedPush> changed)
    {
        var wanted = new Dictionary<string, WantedBlob>(StringComparer.Ordinal);
        foreach (var push in changed)
        {
            var previous = push.Known?.Files ?? [];
            for (var i = 0; i < push.Files.Count; i++)
            {
                var file = push.Files[i];
                if (previous.Any(p => p.Hash == file.Hash)) continue;

                wanted.TryAdd(file.Hash, new WantedBlob(push.Payload[i].FullPath, file.Length, previous.FirstOrDefault(p => p.Path == file.Path)));
            }
        }

        return wanted;
    }

    /// <summary>
    /// Which of these blobs the hub lacks, asked <see cref="HashBatch"/> at a time; null from a hub without bulk endpoints.
    /// </summary>
    private async Task<HashSet<string>?> MissingAsync(List<string> hashes, CancellationToken ct)
    {
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in hashes.Chunk(HashBatch))
        {
            if (await _client.MissingBlobsAsync(batch, ct).ConfigureAwait(false) is not { } some) return null;

            missing.UnionWith(some);
        }

        return missing;
    }

    /// <summary>
    /// A file that only grew since the hub had it from this PC sends only its new bytes, on top of that blob, if the hub still has it.
    /// </summary>
    private static async Task<BlobUpload> PlanUploadAsync(string hash, WantedBlob blob, HashSet<string> missing, CancellationToken ct)
    {
        if (blob.Before is { } before && before.Length < blob.Length && !missing.Contains(before.Hash)
            && (await HashAsync(blob.FullPath, before.Length, ct).ConfigureAwait(false)).Hash == before.Hash)
        {
            return new BlobUpload(new UploadFrame(hash, before.Hash, before.Length, blob.Length - before.Length), blob.FullPath, before.Length);
        }

        return new BlobUpload(new UploadFrame(hash, null, 0, blob.Length), blob.FullPath, 0);
    }

    /// <summary>
    /// Sends the uploads in requests of up to <see cref="UploadBytes"/>. A request that fails is left to the commits' missing-blobs
    /// answer, so one unreadable file doesn't hold up the others.
    /// </summary>
    private async Task SendUploadsAsync(List<BlobUpload> uploads, CancellationToken ct)
    {
        foreach (var request in Batches(uploads, HashBatch, UploadBytes, u => u.Frame.Length))
        {
            try
            {
                await _client.UploadBlobsAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                Status?.Invoke("Couldn't upload some sessions at once; trying them one by one: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Uploads each session's blobs on its own (a hub without bulk endpoints).
    /// </summary>
    private async Task UploadEachAsync(List<PreparedPush> changed, CancellationToken ct)
    {
        foreach (var push in changed)
        {
            try
            {
                await UploadAsync(push.Payload, push.Files, push.Known?.Files ?? [], ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status?.Invoke($"Couldn't upload {push.Local.Title}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Commits these sessions in one request; each refused one (or all, from a hub without bulk endpoints) goes through the
    /// one-by-one commit, which uploads what is missing and settles a conflict.
    /// </summary>
    private async Task CommitManyAsync(List<PreparedPush> changed, CancellationToken ct)
    {
        if (changed.Count == 0) return;

        var items = changed.Select(p => new SessionCommitItem(p.Backend.Backend, p.Local.SessionId, CommitFor(p))).ToList();
        var results = await _client.CommitManyAsync(items, ct).ConfigureAwait(false);

        // The accepted ones are noted first: settling a refused one may throw, and they are on the hub already.
        var refused = new List<PreparedPush>();
        for (var i = 0; i < changed.Count; i++)
        {
            var push = changed[i];
            if (results?[i].Session is not { } committed)
            {
                refused.Add(push);
                continue;
            }

            Remember(push.Backend.Backend, push.Local.SessionId, new SyncedSession(committed.Version, push.Local.Stamp, push.Files, push.UsageSent));
        }

        foreach (var push in refused)
        {
            await CommitEachAsync(push, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits one session on its own; one that can't be read is skipped and said.
    /// </summary>
    private async Task CommitEachAsync(PreparedPush push, CancellationToken ct)
    {
        try
        {
            await CommitOneAsync(push, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status?.Invoke($"Couldn't upload {push.Local.Title}: {ex.Message}");
        }
    }

    #endregion

    #region Pull

    /// <summary>
    /// The most sessions fetched together.
    /// </summary>
    private const int PullBatch = 50;

    /// <summary>
    /// The most bytes of blobs one fetch request brings; a bigger blob comes on its own.
    /// </summary>
    private const long FetchBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Brings these sessions from the hub, <see cref="PullBatch"/> at a time, each batch's blobs in one request first.
    /// Returns whether any archived session stubs were recorded or updated.
    /// </summary>
    private async Task<bool> ApplyManyAsync(IReadOnlyList<SessionDto> remotes, CancellationToken ct)
    {
        var done = 0;
        var stubsChanged = false;
        var checkpoint = Stopwatch.StartNew();
        var ordered = remotes.OrderBy(r => Priority(r.SessionId)).ThenByDescending(r => r.LastActivityUtc).ToArray();
        foreach (var batch in Batches(ordered, PullBatch, FetchBytes, BytesToFetch))
        {
            using var prefetched = await PrefetchAsync(batch, ct).ConfigureAwait(false);
            foreach (var remote in batch)
            {
                ct.ThrowIfCancellationRequested();
                var isArchivedStub = !remote.Deleted && remote.Version > 0 && IsSessionArchived(remote.SessionId);
                if (!isArchivedStub)
                {
                    _activeSessionKey = Key(remote.Backend, remote.SessionId);
                    ReportProgress(true, "Downloading", done, remotes.Count, remote.Title);
                }

                done++;
                var wrote = await ApplyAsync(remote, Fetch.Normal, ct, prefetched).ConfigureAwait(false);
                _activeSessionKey = null;
                if (isArchivedStub) stubsChanged = true;
                if (!wrote) continue;

                SessionSynced?.Invoke(remote.Backend, remote.SessionId);

                // A first sync is long: what it fetched stays fetched if Nomad closes meanwhile.
                Checkpoint(checkpoint);
            }
        }

        if (remotes.Count > 0) ReportProgress(true, "Downloading", remotes.Count, remotes.Count);
        return stubsChanged;
    }

    /// <summary>
    /// The bytes a session's fetch would download (none when it would be skipped).
    /// </summary>
    private long BytesToFetch(SessionDto remote) => Check(remote, Fetch.Normal) == Verdict.Fetch ? remote.Files.Sum(f => f.Length) : 0;

    /// <summary>
    /// Downloads in one request the blobs of these sessions that would be fetched (each up to <see cref="FetchBytes"/>). What
    /// doesn't come (a hub without bulk endpoints, a dropped connection) is downloaded one by one after.
    /// </summary>
    private async Task<BlobCache> PrefetchAsync(List<SessionDto> batch, CancellationToken ct)
    {
        var cache = new BlobCache();
        var fetch = batch.Where(r => Check(r, Fetch.Normal) == Verdict.Fetch).ToList();
        var prefixes = new Dictionary<string, (string Path, long Length)>();
        if (_client.CompressedSync)
        {
            foreach (var remote in fetch)
            {
                var backend = _backends[remote.Backend];
                if (backend.Opaque || remote.Files.FirstOrDefault() is not { } main
                    || Known(remote.Backend, remote.SessionId)?.Files.FirstOrDefault() is not { Length: > 0 } previous
                    || previous.Path != main.Path || previous.Length >= main.Length
                    || backend.MainFile(remote.SessionId) is not { } path) continue;
                prefixes[main.Hash] = (path, previous.Length);
            }
        }

        var hashes = fetch.SelectMany(r => r.Files)
            .Where(f => f.Length <= FetchBytes || prefixes.ContainsKey(f.Hash))
            .Select(f => f.Hash)
            .Distinct()
            .ToList();
        try
        {
            foreach (var request in hashes.Chunk(HashBatch))
            {
                var offsets = request.Where(prefixes.ContainsKey).ToDictionary(h => h, h => prefixes[h].Length);
                if (!await _client.FetchBlobsAsync(request, async (hash, stream, token) =>
                {
                    if (!prefixes.TryGetValue(hash, out var prefix))
                    {
                        await cache.AddAsync(hash, stream, token).ConfigureAwait(false);
                        return;
                    }

                    try
                    {
                        await cache.AddAsync(hash, stream, token, prefix).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        // Only this transcript needs a full fetch. Keep reading the remaining frames.
                    }
                }, ct, offsets.Count == 0 ? null : offsets).ConfigureAwait(false)) break;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            Status?.Invoke("Couldn't fetch some sessions at once; fetching them one by one: " + ex.Message);
        }
        catch
        {
            cache.Dispose();
            throw;
        }

        return cache;
    }

    #endregion

    #region Batching

    /// <summary>
    /// Splits items into runs of at most <paramref name="count"/> items and <paramref name="bytes"/> bytes; an item bigger than
    /// that goes alone.
    /// </summary>
    private static IEnumerable<List<T>> Batches<T>(IReadOnlyList<T> items, int count, long bytes, Func<T, long> size)
    {
        var batch = new List<T>();
        long total = 0;
        foreach (var item in items)
        {
            var length = size(item);
            if (batch.Count > 0 && (batch.Count == count || total + length > bytes))
            {
                yield return batch;
                batch = [];
                total = 0;
            }

            batch.Add(item);
            total += length;
        }

        if (batch.Count > 0) yield return batch;
    }

    #endregion
}

/// <summary>
/// Downloaded blobs in temporary files, by hash, deleted when it is disposed.
/// </summary>
internal sealed class BlobCache : IDisposable
{
    /// <summary>
    /// Each blob's temporary file.
    /// </summary>
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    /// <summary>
    /// The temporary file of a blob, null when it isn't here.
    /// </summary>
    public string? PathOf(string hash) => _files.GetValueOrDefault(hash);

    /// <summary>
    /// Saves a blob's content to a temporary file; returns its path. Kept only once all of it is saved, so a download cut short
    /// is never taken for the blob.
    /// </summary>
    public async Task<string> AddAsync(string hash, Stream content, CancellationToken ct, (string Path, long Length)? prefix = null)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"nomad-hub-{Guid.NewGuid():N}");
        try
        {
            await using (var target = File.Create(temp))
            {
                if (prefix is { } local)
                {
                    await using var source = new FileStream(local.Path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
                    await new LimitedStream(source, local.Length).CopyToAsync(target, ct).ConfigureAwait(false);
                }

                await content.CopyToAsync(target, ct).ConfigureAwait(false);
                if (prefix is not null)
                {
                    target.Position = 0;
                    var digest = await System.Security.Cryptography.SHA256.HashDataAsync(target, ct).ConfigureAwait(false);
                    if (Convert.ToHexStringLower(digest) != hash)
                        throw new InvalidDataException("Transcript prefix changed.");
                }
            }

            _files[hash] = temp;
            return temp;
        }
        catch
        {
            Delete(temp);
            throw;
        }
    }

    /// <summary>
    /// Deletes every blob's temporary file.
    /// </summary>
    public void Dispose()
    {
        foreach (var file in _files.Values)
        {
            Delete(file);
        }

        _files.Clear();
    }

    /// <summary>
    /// Deletes a temporary file, if it can.
    /// </summary>
    private static void Delete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in the temp folder: the system cleans it.
        }
    }
}
