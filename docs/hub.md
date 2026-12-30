# Nomad Hub — design

Status: phase 1 and the relay (phase 2) built (`Nomad.Hub`, `Nomad.Core/Hub`, Settings › Hub).

Where it differs from the design below:

- **Active sessions fetch eagerly, archived ones stay on the hub**: every non-archived session the hub has is written
  to this PC as soon as it changes, so the sidebar lists it like any local session. Archiving a session uploads its
  latest state to the hub and removes its local copy once confirmed, keeping a lightweight metadata stub so it stays
  listed under Archived. Unarchiving or making it Alive downloads its files back on demand.
- **Handoff is by prompt**: a prompt sent to a session another PC runs and doesn't stream asks that PC to hand it
  over and shows a notice; the other PC ends its process once its turn is over, and the next prompt here runs it.
  There is no Continue here button: a streamed session moves only when its host lets it go (its idle timeout, which
  Settings → General can turn off: then only when its process is ended there).
- **Watching is automatic**: opening a session another PC streams, or prompting it, makes it a viewer ("Live from
  \<device\>" in the transcript); the prompt goes to that PC. When the stream ends the transcript reloads from the
  synced file, as it does between turns; on starting to watch, that session is fetched first. Prompts typed on
  another PC show its name at the top of the bubble.
- **Projects without a git remote** are keyed `folder:<name>` on every PC (not per device), so a folder with
  the same name maps across PCs.
- **State** syncs archived and pinned (diffed from the settings on every save); the rest of the per-session
  state stays local for now. A PC's flags as they were before it connected are sent once, on its first sync.
- **Leases cover Nomad's own processes only**: a session run from a terminal, or started from the phone through a
  `claude remote-control` server, takes no lease and isn't held back from fetches. Nothing is lost (a copy is
  replaced only when it is an earlier state of the hub's, otherwise it becomes a fork), but two PCs can run it.
- **An unreachable hub never holds a prompt up**: taking the lease waits at most 5 s, then the session runs as
  without a hub; before a run, only that session is fetched.
- **OpenCode sessions are listed through OpenCode's server** (`experimental/session`): `opencode session list`
  only shows the project of the folder it runs in.

A small self-hosted server that keeps several workstations' Nomad in step: the same sessions on every PC,
one place for token use from every provider, and (optionally) a session running on one PC driven live from
another. Single user, no tenancy. Nomad works exactly as today without it.

## 1. Scope and phases

| Phase | What | Needs relay |
|---|---|---|
| 1 | Session sync (transcripts and Nomad's per-session state), host leases, usage records | No |
| 2 | Live relay: watch and drive a session another PC is hosting | Yes |

The relay is optional on both ends: the hub has `Hub__RelayEnabled` (default `true`), and each Nomad has
**Stream live sessions** (Settings → Hub, default on). Without it, a session hosted elsewhere
shows its last synced snapshot, read-only, with a **Live on \<device\>** mark and one action, **Continue here**
(a handoff, §5).

Stats are shown in Nomad only. The hub has no web UI; it serves an API.

## 2. Hub stack

- `Nomad.Hub`: ASP.NET Core on .NET 10 (move to 11 when it ships), Minimal APIs (or FastEndpoints), JIT, not AOT,
  published `PublishReadyToRun`, no trimming.
- EF Core with the SQLite provider; normal `dotnet ef migrations add`; `Database.Migrate()` at start, before Kestrel listens.
- Session files are content-addressed blobs on disk (`/data/blobs/ab/cdef…`); the database holds metadata only.
- Wire DTOs in `Nomad.Hub.Contracts`, shared with the app, with source-generated JSON so the app stays NativeAOT.

## 3. Projects and folders

Claude Code files sessions under the encoded working folder (`~/.claude/projects/R--VlcekM-Nomad-ai`), and the
same repository sits in different folders on different PCs. So the hub keys a **project** by something that
does not depend on the path:

1. The git remote `origin` URL, normalised (`github.com/vlcekm/nomad.ai`).
2. Without a remote: the first commit's hash.
3. Not a git folder: the folder's name plus the device it came from; the other PCs map it by hand the first time.

`ProjectFolders` keeps device × project → local path. A session from a project this PC has no folder for is
listed under its project with **Choose folder…**; once a folder is chosen it is remembered for the whole project.
Fetched transcripts are written under the local folder's encoded project directory, so `--resume` finds them where
it always does. Their records still carry the other PC's `cwd` (Nomad reads the first record's), so when it isn't
this PC's folder for the project, the fetch records the local folder in `MovedSessionFolders`, as a folder move
does; the session then shows and resumes there. Scratch ("No folder") sessions map to this PC's scratch folder.

## 4. What syncs

Every session of every project, archived ones included, with no opt-in. The hub keeps sessions forever, archived
or not; they leave it only when deleted in Nomad (which deletes them on every PC).

| Backend | Files | Notes |
|---|---|---|
| Claude Code | `<project>/<session>.jsonl`, `<project>/<session>/subagents/**` (subagent and workflow transcripts) | Rename's `custom-title` records come along in the file |
| Codex | `~/.codex/sessions/YYYY/MM/DD/rollout-*-<id>.jsonl` (and `archived_sessions`), plus the thread's lines in `session_index.jsonl` (its name) | Files only: Codex's `state_5.sqlite` indexes rollouts on its own |
| OpenCode | Sessions live in `opencode.db`, not files | Moved as `opencode export <id>` JSON, applied with `opencode import <file>` |
| Antigravity | `~/.gemini/antigravity-cli/conversations/<id>.db` (SQLite, with its `-wal`), `brain/<id>/**`, `annotations/<id>.pbtxt` (its title in the CLI) | Listed from Nomad's `AntigravitySessions`; Nomad's title travels as `title.txt` |

Checked against Codex CLI 0.163.0 and OpenCode 1.19.5, in throwaway homes (`CODEX_HOME`, `XDG_DATA_HOME`):

- **Codex:** a rollout copied into `sessions/` is listed by `thread/list` and opens with `thread/resume`, whether the
  home is new, already indexed, or the app-server is running when the file arrives. Nothing else has to be written.
  Resume already passes Nomad's folder as `cwd`, so `MovedSessionFolders` maps it like a Claude Code session.
- **OpenCode:** export → import is lossless (only JSON key order differs), and the imported session resumes
  (`opencode run -s <id>` answered on it). The import puts the session in the folder `opencode import` runs in, so
  Nomad runs it in this PC's folder for the project. Importing over an existing copy adds and updates messages by
  id and never removes any: a newer export brings a session up to date, an older one can't roll it back. So a
  Rewind on one PC (which deletes messages) doesn't carry over by import alone; the receiving Nomad has to cut the
  session back itself through OpenCode's server API (not yet checked).
- **Antigravity** (CLI 1.5.14; its home moves only with `USERPROFILE`, not `GEMINI_CLI_HOME`): a chat's database and
  `brain/` folder copied into another home resume as they are, from another folder too (`agy --conversation <id>`), and
  ACP `session/load` replays them without a resume first; the CLI's own index (`conversation_summaries.db`) adds the chat
  on first use, so nothing else is written. A chat travels as a snapshot taken with SQLite's backup API (opened
  read-only, so the chat isn't changed): one file with the `-wal` folded in. The same chat always gives the same bytes,
  whether or not the CLI has folded its log in since (reading a chat does that), so a copy that was only read never counts
  as changed. A fetch deletes this PC's old `-wal` and `-shm` before putting the database in place, so SQLite never replays a
  stale log into it, and never replaces a chat the CLI has open here. Copies of a database can't be merged, and the chat's
  id is written inside it, so one that changed on two PCs can't become a fork as a Claude Code session does: the PC whose
  upload is refused keeps its copy, whole, in `nomad-set-aside/<id>-<time>/` beside the CLI's folders (with Nomad's title
  for it), takes the hub's version, and says where its own went. When only its title or notes changed on top of a version
  the hub has moved past, it takes the hub's version and says the change needs making again. Chat files Nomad doesn't list
  are set aside the same way before a chat from the hub takes their place.

**Nomad's per-session state**, from `NomadSettings`, syncs last-writer-wins per key with a timestamp:
`ArchivedSessions`, `PinnedSessions`, `UnarchivedUtc`, `InterruptedSessions`. `MovedSessionFolders` stays local
(it is per-PC by nature, §3); a move on one PC changes the session's project if the new folder is another project.
**Local only:** window and panel sizes, collapsed groups, recent/pinned folders, fonts, theme, CLI paths, phone
folders, Remote Control bridges.

Never synced: `~/.claude.json`, CLI settings and sign-ins, MCP config, `.codex/auth.json`.

## 5. Hosts and leases

Every session has at most one **host**: the PC whose Nomad runs its CLI process, and the only one that writes
its files. Nothing is ever merged.

- Before starting or resuming a CLI process, Nomad takes the session's **lease** from the hub. The host renews it
  every 30 s over its open connection (free); it lapses after 2 min without renewal (the host crashed, slept or
  went offline). Shorter would drop leases on a Wi-Fi blip; longer would keep a dead PC's sessions locked.
- A host that comes back (from sleep, say) and finds its lease taken over stops its CLI process before it sends
  anything more and becomes a viewer; its unsynced tail, if any, is kept as a separate session (below).
- The lease belongs to the Nomad that sees a live process for the session on its PC: its own, or one it finds
  (a terminal's, or a phone-started one from its `remote-control --spawn` server). It is released when that
  process ends, the idle timeout included (an hour by default; off, the process runs until it is ended by hand).
- A lease held by another PC: the session opens as a viewer (live with the relay, snapshot without it).
- **Continue here** (handoff): the viewer asks; the host ends its process, pushes the final file and releases the
  lease; the new PC takes the lease, pulls, resumes. A lapsed lease can be taken over at once, with a warning
  that the last turn on the old PC may not have synced. Phone-started sessions hand over as **Continue here** does
  today; a terminal-run session can't be handed over (Nomad can't end that process), only watched.
- **Offline fallback:** when the hub can't be reached, Nomad runs sessions as today, without a lease. If two PCs
  then both extended the same session, the upload whose start doesn't match the hub's copy is stored as a
  **separate session** (rewritten with a new id in every record, titled "… (from \<device\>)") and flagged. Never merged, never overwritten.

Claude Code's own Remote Control is unaffected: the host can keep it on, so the phone, claude.ai/code and other
PCs (through the relay) all drive the same process.

## 6. Transfer

- Transcripts only grow, mostly. An upload says the length and hash of the prefix the hub already has; if they
  match, only the tail is sent (`PATCH` append), otherwise the whole file. Rewind (which cuts a transcript)
  takes the whole-file path.
- The host uploads after each turn and on lease release; other PCs learn of changes from the change feed (§8) and
  fetch lazily: listing needs only the summary the hub stores (title, folder, branch, last activity, size); a file
  is pulled when the session is opened or resumed.
- Blobs stream through the API, gzip on the wire, no size limit in the database. Compressible blobs are stored
  gzip-compressed on disk (with a 12-byte header holding the uncompressed length); small or incompressible ones stay
  raw. A blob is dropped when no session version refers to it; the hub keeps the current version of each session by
  default (previous versions and deleted sessions are swept after an hour).

## 7. Usage records

Each Nomad extracts usage from what it already reads and uploads it; the hub stores and aggregates.
`Nomad.Core/Usage/LocalTokenUsage.cs` already reads Claude Code and Codex totals for this PC's month (the
new-session cards); the hub version extends it to per-message records with model and cache split, and the cards
then show all PCs' totals when a hub is set.

| Backend | Source | Note |
|---|---|---|
| Claude Code | `message.usage` on assistant records (input, output, cache read, cache write) | Streamed chunks repeat the same usage: one record per `message.id` |
| Codex | `token_count` events in rollouts (live: `thread/tokenUsage/updated`) | Running totals: store the differences |
| OpenCode | Each assistant message's tokens and cost (what `OpenCodeCost` reads) | Comes with OpenCode's own USD cost |

- Key `(backend, sessionId, messageId)`; Codex's `token_count` events have no id, so theirs is the event's
  timestamp plus its index in the rollout. Uploads are idempotent, so a retry, a crash or the **backfill** (all
  local history, once, when a PC enrolls) never counts twice.
- Columns: device, backend, provider, model, time (UTC), input, output, reasoning, cache read, cache write, and
  `reportedUsd` when the provider gives one.
- Cost for plans (Claude, ChatGPT) is "API-equivalent", worked out in Nomad at display time from a price table,
  so a price fix applies to history too. OpenCode's is real spend.
- Optional: `PlanUsage` snapshots (session and weekly %) every few hours, for a plan-use-over-time line.
- Shown on Nomad's home (the new-session usage cards): this week/month by provider and model, per device on hover.

## 8. Transport

- HTTP for everything that isn't live: enrollment, files, state, usage, the change feed.
- One persistent connection per Nomad for presence, lease renewals, change notifications and (phase 2) the relay.
  It is SignalR: a spike (`Microsoft.AspNetCore.SignalR.Client` 10.0, NativeAOT win-x64 console, .NET SDK
  10.0.401) published with no trim or AOT warnings and passed typed invokes, typed server → client calls, a
  server stream (`IAsyncEnumerable`) and automatic reconnect across a hub restart. The only setup is the JSON
  protocol with the contracts' source-generated context first in the chain:
  `.AddJsonProtocol(o => o.PayloadSerializerOptions.TypeInfoResolverChain.Insert(0, HubJson.Default))`.
  It added about 5 MB to the executable. A hub that closes a connection on purpose (`Context.Abort()`) isn't
  reconnected to automatically; only dropped connections are, so Nomad reconnects itself after `Closed`.
- **Change feed:** `GET /api/changes?since=<seq>` returns what changed (sessions, state, leases) after a
  monotonic sequence number. The connection just says "seq moved"; a PC that was offline catches up with one call.

### Relay (phase 2)

- The host sends its session's normalised `AgentEvent`s (what all three backends already turn into) to the hub,
  which fans them out to the session's viewers and keeps the current turn's events, so a viewer that joins
  mid-turn sees the whole turn. The buffer is emptied when the turn ends (the synced file has it from then on).
  Events are numbered per stream (`WatchResult.Next`, `RelayEvents`' `first`), so a viewer keeps the ones that
  arrive while it asks to watch and drops those its buffer already had.
  Built: `RelayPublisher` (host, 50 ms batches) and `RelayBackend` (viewer, an `IAgentBackend`) in
  `Nomad.Core/Hub/Relay.cs`; events go as `{"t":"<type>","e":{…}}` strings the hub doesn't read, kept in memory
  only (a hub restart ends every stream until the host's next event).
- Viewers send prompts, permission and question answers, Stop and model/mode changes; the hub forwards them to the
  host, which applies them as if typed locally. One user, so any viewer may answer a permission prompt; the first
  answer wins and the card closes everywhere.
- Prompts typed on a viewer carry a device mark in the transcript, as phone prompts do.

## 9. Auth

- At first start the hub prints a one-time **enrollment token** to its log; later ones come from an enrolled
  Nomad (Settings → Hub → **Add device**, `POST /api/enroll-tokens`). Settings → Hub takes the hub URL and the token; the hub answers with a device id and a long-lived device
  secret, kept by Nomad with DPAPI.
- Requests carry `Authorization: Bearer <device secret>` (stored hashed). Devices are listed and revoked in Settings → Hub.
- The hub speaks plain HTTP; TLS comes from the user's reverse proxy or Cloudflare Tunnel.

## 10. Deployment

```yaml
services:
  hub:
    image: ghcr.io/vlcekm/nomad-hub:latest
    restart: unless-stopped
    ports: ["127.0.0.1:8090:8080"]
    volumes: ["./data:/data"]
    environment:
      Hub__RelayEnabled: "true"
      Hub__KeepVersions: "1"
```

Image `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled`, non-root, `/data` holding `hub.db` and `blobs/`.
Backup: `VACUUM INTO` (the hub does it nightly into `/data/backup/`) plus `blobs/`; fits Backrest as is.
Built and pushed by a GitHub Actions workflow next to the app's release workflow.

## 11. Data model

| Table | Holds |
|---|---|
| `Devices` | Name, secret hash, enrolled / last seen, revoked |
| `Projects` | Key (remote URL / root commit / name), display name |
| `ProjectFolders` | Device × project → local path |
| `Sessions` | Backend, id, project, title, branch, last activity, size, current version, change seq |
| `SessionVersions` | Session, blob hash, length, prefix hash, uploaded by / at |
| `Blobs` | Hash, size, refcount |
| `Leases` | Session, device, taken / renewed at |
| `SessionState` | Session, key (archived, pinned, …), value, set by / at |
| `UsageRecords` | (backend, session, message) key, device, provider, model, time, token columns, reported USD |

## 12. API

| Endpoint | |
|---|---|
| `POST /api/enroll` | Token → device id and secret |
| `POST /api/enroll-tokens` | A new one-time token (enrolled devices only) |
| `GET /api/changes?since=` | Change feed |
| `GET /api/sessions` | Summaries (filtered by project, backend) |
| `GET /api/sessions/{id}/file` | Current transcript (and subagent files as a tar) |
| `PUT /api/sessions/{id}/file` / `PATCH` | Whole file / append a tail |
| `PUT /api/sessions/{id}/state/{key}` | Archived, pinned, … |
| `POST /api/sessions/{id}/lease` / `DELETE` | Take or renew / release |
| `POST /api/sessions/{id}/handoff` | Ask the host to hand over |
| `GET/PUT /api/projects`, `/api/projects/{id}/folder` | Projects and this device's folder for them |
| `POST /api/usage` | Batch of usage records (idempotent) |
| `POST /api/blobs/missing` | Which of these blob hashes the hub lacks |
| `POST /api/blobs/upload` | Many blobs in one body, framed (whole, or the tail after a base blob); answers the ones not kept |
| `POST /api/blobs/fetch` | Many blobs in one framed answer, in the order asked; a blob the hub lacks gets an empty frame |
| `POST /api/sessions/commit` | Many sessions' commits in one transaction, each accepted or refused on its own |
| `GET /api/usage?from&to&groupBy=day\|provider\|model\|device` | Aggregates for the home card |
| `GET/DELETE /api/devices` | List / revoke devices |
| `/hubs/nomad` | Presence, leases, change pings, relay |

When `/api/info` advertises `compressedSync`, the desktop streams gzip uploads for blobs and bulk
sync JSON. The hub also negotiates gzip responses for sync over HTTPS. Bulk fetch accepts an optional
`offsets` map from blob hash to byte count. For a growing transcript the desktop copies that many
bytes from its previous file, appends the returned suffix in a temporary file and checks the full
SHA-256 before applying it. A mismatch falls back to a full fetch. Older hubs receive ordinary
requests and full downloads.

## 13. Open questions

None left for the design. One thing to work out while building: how to carry an OpenCode Rewind to another
PC (§4).
