using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Nomad.Hub.Contracts;
using Nomad.Hub.Data;
using Nomad.Hub.Services;

namespace Nomad.Hub;

public static class Sessions
{
    public static readonly string[] Backends = ["claude-code", "codex", "opencode", "antigravity"];

    public static async Task<Session> FindOrCreateAsync(HubDb db, string backend, string sessionId)
    {
        var session = db.Sessions.Local.FirstOrDefault(s => s.Backend == backend && s.SessionId == sessionId)
            ?? await db.Sessions.SingleOrDefaultAsync(s => s.Backend == backend && s.SessionId == sessionId);
        if (session is null)
        {
            // A placeholder (version 0, no files): state or a lease can come before the first upload.
            session = new Session { Backend = backend, SessionId = sessionId, UpdatedUtc = DateTime.UtcNow };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
        }

        return session;
    }

    /// <summary>The DTOs of these sessions, with their current version's files and project key.</summary>
    public static async Task<List<SessionDto>> ToDtosAsync(HubDb db, IReadOnlyList<Session> sessions, CancellationToken ct)
    {
        var ids = sessions.Select(s => s.Id).ToList();
        var files = await db.SessionVersions.AsNoTracking()
            .Where(v => ids.Contains(v.SessionPk))
            .Join(db.Sessions, v => v.SessionPk, s => s.Id, (v, s) => new { v, s.Version })
            .Where(x => x.v.Version == x.Version)
            .Select(x => new { x.v.SessionPk, Files = x.v.Files.Select(f => new SessionFileDto(f.Path, f.Hash, f.Length)).ToList() })
            .ToListAsync(ct);
        var filesBySession = files.ToDictionary(f => f.SessionPk, f => (IReadOnlyList<SessionFileDto>)f.Files);

        var projectIds = sessions.Where(s => s.ProjectId is not null).Select(s => s.ProjectId!.Value).Distinct().ToList();
        var keys = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Key, ct);

        return sessions.Select(s => new SessionDto(
            s.Backend, s.SessionId, s.ProjectId, s.ProjectId is { } p ? keys.GetValueOrDefault(p) : null,
            s.Title, s.WorkingDirectory, s.GitBranch, s.LastActivityUtc, s.Size, s.Version,
            filesBySession.GetValueOrDefault(s.Id) ?? [], s.UpdatedBy, s.Seq, s.Deleted,
            s.LeaseExpiresUtc > DateTime.UtcNow ? s.LeaseDevice : null,
            s.LeaseExpiresUtc > DateTime.UtcNow ? s.LeaseExpiresUtc : null)).ToList();
    }

    public static void Map(RouteGroupBuilder api)
    {
        var session = api.MapGroup("/sessions/{backend}/{sessionId}");

        session.MapGet("", async (string backend, string sessionId, HubDb db, CancellationToken ct) =>
        {
            var s = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Backend == backend && x.SessionId == sessionId, ct);
            return s is null ? Results.NotFound() : Results.Ok((await ToDtosAsync(db, [s], ct))[0]);
        });

        session.MapPut("", async (string backend, string sessionId, SessionCommit commit, HttpContext http, HubDb db, ChangeLog changes, BlobStore blobs, CancellationToken ct) =>
        {
            if (!Backends.Contains(backend))
            {
                return Results.BadRequest($"Unknown backend '{backend}'.");
            }

            if (MissingBlobs(commit, blobs) is { Count: > 0 } missing)
            {
                return Results.UnprocessableEntity(new CommitRejection("missing-blobs", null, missing));
            }

            var device = http.User.DeviceId();
            var outcome = await changes.WriteAsync(db, nextSeq => CommitAsync(db, device, backend, sessionId, commit, nextSeq, ct), ct);

            var dto = (await ToDtosAsync(db, [outcome.Session], ct))[0];
            return outcome.Refusal is null ? Results.Ok(dto) : Results.Conflict(new CommitRejection(outcome.Refusal, dto, []));
        });

        api.MapPost("/sessions/commit", CommitBatchAsync);

        session.MapDelete("", async (string backend, string sessionId, HubDb db, ChangeLog changes, CancellationToken ct) =>
        {
            await changes.WriteAsync(db, async nextSeq =>
            {
                var s = await FindOrCreateAsync(db, backend, sessionId);
                s.Deleted = true;
                s.LeaseDevice = null;
                s.LeaseExpiresUtc = null;
                s.UpdatedUtc = DateTime.UtcNow;
                s.Seq = await nextSeq();
                return true;
            }, ct);
            return Results.NoContent();
        });

        session.MapPut("/state/{key}", async (string backend, string sessionId, string key, SessionStateRequest request, HttpContext http, HubDb db, ChangeLog changes, CancellationToken ct) =>
        {
            var applied = await changes.WriteAsync(db, async nextSeq =>
            {
                var s = await FindOrCreateAsync(db, backend, sessionId);
                var state = await db.SessionStates.FindAsync([s.Id, key], ct);
                if (state is not null && state.SetUtc >= request.SetUtc)
                {
                    return false; // An older write: last writer wins.
                }

                if (state is null)
                {
                    state = new SessionState { SessionPk = s.Id, Key = key };
                    db.SessionStates.Add(state);
                }

                state.Value = request.Value;
                state.SetUtc = request.SetUtc;
                state.Device = http.User.DeviceId();
                state.Seq = await nextSeq();
                return true;
            }, ct);
            return applied ? Results.NoContent() : Results.StatusCode(StatusCodes.Status208AlreadyReported);
        });

        session.MapPost("/lease", async (string backend, string sessionId, HttpContext http, HubDb db, ChangeLog changes, CancellationToken ct) =>
        {
            var device = http.User.DeviceId();
            var lost = await Leases.RenewAsync(db, changes, device, [new LeaseKey(backend, sessionId)]);
            var s = await db.Sessions.AsNoTracking().SingleAsync(x => x.Backend == backend && x.SessionId == sessionId, ct);
            var holderName = s.LeaseDevice is { } h ? (await db.Devices.FindAsync([h], ct))?.Name : null;
            return Results.Ok(new LeaseDto(backend, sessionId, lost.Count == 0, s.LeaseDevice, holderName, s.LeaseExpiresUtc));
        });

        session.MapDelete("/lease", async (string backend, string sessionId, HttpContext http, HubDb db, ChangeLog changes, CancellationToken ct) =>
        {
            var device = http.User.DeviceId();
            await changes.WriteAsync(db, async nextSeq =>
            {
                var s = await FindOrCreateAsync(db, backend, sessionId);
                if (s.LeaseDevice == device)
                {
                    s.LeaseDevice = null;
                    s.LeaseExpiresUtc = null;
                    s.Seq = await nextSeq();
                }

                return true;
            }, ct);
            return Results.NoContent();
        });

        session.MapPost("/handoff", async (string backend, string sessionId, HttpContext http, HubDb db, Presence presence,
            IHubContext<NomadHub> hub, CancellationToken ct) =>
        {
            var s = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(x => x.Backend == backend && x.SessionId == sessionId, ct);
            if (s?.LeaseDevice is not { } holder || s.LeaseExpiresUtc <= DateTime.UtcNow)
            {
                return Results.NoContent(); // Nobody holds it: take the lease.
            }

            if (holder == http.User.DeviceId())
            {
                return Results.NoContent();
            }

            if (!presence.IsOnline(holder))
            {
                return Results.Conflict(new LeaseDto(backend, sessionId, false, holder, (await db.Devices.FindAsync([holder], ct))?.Name, s.LeaseExpiresUtc));
            }

            await hub.Clients.Group(NomadHub.DeviceGroup(holder)).SendAsync(HubNames.HandoffRequested,
                new HandoffRequest(backend, sessionId, http.User.DeviceId(), http.User.DeviceName()), ct);
            return Results.Accepted();
        });

        // The sessions another PC runs now (its lease is live), with that PC's name: the sidebar marks them.
        api.MapGet("/leases", async (HttpContext http, HubDb db, CancellationToken ct) =>
        {
            var me = http.User.DeviceId();
            var held = await db.Sessions.AsNoTracking().Where(s => s.LeaseDevice != null && s.LeaseDevice != me).ToListAsync(ct);
            var live = held.Where(s => s.LeaseExpiresUtc > DateTime.UtcNow).ToList(); // Lapsed ones are left behind, not cleared.
            var holders = live.Select(s => s.LeaseDevice!.Value).Distinct().ToList();
            var names = await db.Devices.AsNoTracking().Where(d => holders.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
            return live.Select(s => new LeaseDto(s.Backend, s.SessionId, false, s.LeaseDevice, names.GetValueOrDefault(s.LeaseDevice!.Value), s.LeaseExpiresUtc)).ToList();
        });

        api.MapGet("/changes", async (long? since, HubDb db, CancellationToken ct) =>
        {
            var from = since ?? 0;
            var seq = await ChangeLog.CurrentAsync(db, ct);
            var sessions = await db.Sessions.AsNoTracking().Where(s => s.Seq > from && s.Seq <= seq).OrderBy(s => s.Seq).ToListAsync(ct);
            var states = await db.SessionStates.AsNoTracking()
                .Where(x => x.Seq > from && x.Seq <= seq)
                .Join(db.Sessions, x => x.SessionPk, s => s.Id, (x, s) => new SessionStateDto(s.Backend, s.SessionId, x.Key, x.Value, x.SetUtc, x.Seq))
                .ToListAsync(ct);
            return Results.Ok(new ChangesDto(seq, await ToDtosAsync(db, sessions, ct), states));
        });
    }

    #region Commits

    /// <summary>
    /// The most commits one batch may carry.
    /// </summary>
    private const int MaxBatch = 500;

    /// <summary>
    /// Commits several sessions in one transaction (so the change feed moves, and PCs are told, once); each is accepted or
    /// refused as <c>PUT /api/sessions/{backend}/{id}</c> would.
    /// </summary>
    private static async Task<IResult> CommitBatchAsync(SessionCommitBatch batch, HttpContext http, HubDb db, ChangeLog changes, BlobStore blobs,
        CancellationToken ct)
    {
        if (batch.Items.Count > MaxBatch) return Results.BadRequest($"At most {MaxBatch} commits.");
        if (batch.Items.FirstOrDefault(i => !Backends.Contains(i.Backend)) is { } unknown)
        {
            return Results.BadRequest($"Unknown backend '{unknown.Backend}'.");
        }

        var device = http.User.DeviceId();
        var missing = batch.Items.Select(i => MissingBlobs(i.Commit, blobs)).ToList();
        var outcomes = await changes.WriteAsync(db, nextSeq => CommitAllAsync(db, device, batch.Items, missing, nextSeq, ct), ct);

        var committed = outcomes.Where(o => o is not null).Select(o => o!.Value.Session).DistinctBy(s => s.Id).ToList();
        var dtos = (await ToDtosAsync(db, committed, ct)).ToDictionary(d => (d.Backend, d.SessionId));
        return Results.Ok(outcomes.Select((o, i) => ResultOf(o, missing[i], dtos)).ToList());
    }

    /// <summary>
    /// Commits the items whose blobs are all here, one after another in one transaction; null for the others.
    /// </summary>
    private static async Task<List<(Session Session, string? Refusal)?>> CommitAllAsync(HubDb db, Guid device, IReadOnlyList<SessionCommitItem> items,
        List<List<string>> missing, Func<Task<long>> nextSeq, CancellationToken ct)
    {
        // Resolve all keys in one query and allocate generated IDs in one save before adding versions.
        var keys = items.Where((_, i) => missing[i].Count == 0).Select(i => (i.Backend, i.SessionId)).Distinct().ToArray();
        var ids = keys.Select(k => k.SessionId).ToArray();
        var existing = await db.Sessions.Where(s => ids.Contains(s.SessionId)).ToListAsync(ct);
        var found = existing.Select(s => (s.Backend, s.SessionId)).ToHashSet();
        foreach (var key in keys.Where(k => !found.Contains(k)))
            db.Sessions.Add(new Session { Backend = key.Backend, SessionId = key.SessionId, UpdatedUtc = DateTime.UtcNow });
        if (keys.Any(k => !found.Contains(k))) await db.SaveChangesAsync(ct);

        var projects = items.Select(i => i.Commit.ProjectKey).Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToArray();
        if (projects.Length > 0)
        {
            await db.Projects.Where(p => projects.Contains(p.Key)).LoadAsync(ct);
            var projectIds = db.Projects.Local.Select(p => p.Id).ToArray();
            await db.ProjectFolders.Where(f => f.DeviceId == device && projectIds.Contains(f.ProjectId)).LoadAsync(ct);
        }

        var outcomes = new List<(Session, string?)?>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            outcomes.Add(missing[i].Count > 0 ? null : await CommitAsync(db, device, item.Backend, item.SessionId, item.Commit, nextSeq, ct));
        }

        return outcomes;
    }

    /// <summary>
    /// One item's answer: missing blobs, refused with the hub's version, or the new version.
    /// </summary>
    private static SessionCommitResult ResultOf((Session Session, string? Refusal)? outcome, List<string> missing,
        Dictionary<(string, string), SessionDto> dtos)
    {
        if (outcome is not { } o) return new SessionCommitResult(null, new CommitRejection("missing-blobs", null, missing));

        var dto = dtos[(o.Session.Backend, o.Session.SessionId)];
        return o.Refusal is null ? new SessionCommitResult(dto, null) : new SessionCommitResult(null, new CommitRejection(o.Refusal, dto, []));
    }

    /// <summary>
    /// The blobs of a commit the hub doesn't have (or has with another length).
    /// </summary>
    private static List<string> MissingBlobs(SessionCommit commit, BlobStore blobs) =>
        commit.Files.Where(f => blobs.LengthOf(f.Hash) != f.Length).Select(f => f.Hash).Distinct().ToList();

    /// <summary>
    /// Makes a session's next version from a commit, inside a <see cref="ChangeLog.WriteAsync{T}"/>; or says why not (deleted,
    /// version: the hub has moved on, leased: another PC holds it).
    /// </summary>
    private static async Task<(Session Session, string? Refusal)> CommitAsync(HubDb db, Guid device, string backend, string sessionId,
        SessionCommit commit, Func<Task<long>> nextSeq, CancellationToken ct)
    {
        var s = await FindOrCreateAsync(db, backend, sessionId);
        var now = DateTime.UtcNow;
        string? refusal =
            s.Deleted ? "deleted"
            : s.Version != commit.BaseVersion ? "version"
            : s.LeaseDevice is { } holder && holder != device && s.LeaseExpiresUtc > now ? "leased"
            : null;
        if (refusal is not null) return (s, refusal);

        if (!string.IsNullOrWhiteSpace(commit.ProjectKey))
        {
            s.ProjectId = await ProjectForAsync(db, device, commit, now, ct);
        }

        s.Version++;
        db.SessionVersions.Add(new SessionVersion
        {
            SessionPk = s.Id,
            Version = s.Version,
            Device = device,
            CreatedUtc = now,
            Files = commit.Files.Select(f => new SessionFile { Path = f.Path, Hash = f.Hash, Length = f.Length }).ToList(),
        });

        s.Title = commit.Title;
        s.WorkingDirectory = commit.WorkingDirectory;
        s.GitBranch = commit.GitBranch;
        s.LastActivityUtc = commit.LastActivityUtc;
        s.Size = commit.Files.Sum(f => f.Length);
        s.UpdatedBy = device;
        s.UpdatedUtc = now;
        s.Seq = await nextSeq();
        return (s, null);
    }

    /// <summary>
    /// The project of a commit's key, made if new, with the commit's folder noted as this device's for it if it has none. Looks
    /// among the ones added earlier in the same batch first, which the database doesn't see yet.
    /// </summary>
    private static async Task<Guid> ProjectForAsync(HubDb db, Guid device, SessionCommit commit, DateTime now, CancellationToken ct)
    {
        var key = commit.ProjectKey!;
        var project = db.Projects.Local.FirstOrDefault(p => p.Key == key) ?? await db.Projects.SingleOrDefaultAsync(p => p.Key == key, ct);
        if (project is null)
        {
            project = new Project { Id = Guid.NewGuid(), Key = key, Name = commit.ProjectName ?? key, CreatedUtc = now };
            db.Projects.Add(project);
        }

        if (string.IsNullOrWhiteSpace(commit.WorkingDirectory)) return project.Id;

        // FindAsync looks among the added ones too.
        if (await db.ProjectFolders.FindAsync([project.Id, device], ct) is null)
        {
            db.ProjectFolders.Add(new ProjectFolder { ProjectId = project.Id, DeviceId = device, Path = commit.WorkingDirectory });
        }

        return project.Id;
    }

    #endregion
}
