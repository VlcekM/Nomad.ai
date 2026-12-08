using Nomad.Core.Agents;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Daemon-side <see cref="IChatDirectory"/> backing <c>list_chats</c>, <c>send_to_chat</c>, and
/// <c>end_goal</c> across all sessions hosted in <c>Nomad.Daemon</c>.
/// </summary>
public sealed class DaemonChatDirectory : IChatDirectory
{
    /// <summary>
    /// How many messages one chat may send within <see cref="SendWindow"/>.
    /// </summary>
    private const int MaxSends = 10;

    /// <summary>
    /// The period the send limit counts over.
    /// </summary>
    private static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Session host whose live and stopped runtimes this directory exposes.
    /// </summary>
    private readonly ISessionHost _host;

    /// <summary>
    /// Resolves a display title from <c>(sessionId, backend, workingDirectory)</c>.
    /// </summary>
    private readonly Func<string, string, string?, string> _titleResolver;

    /// <summary>
    /// Guards <see cref="_sends"/>.
    /// </summary>
    private readonly Lock _rateLock = new();

    /// <summary>
    /// When each chat sent its recent messages, by chat key.
    /// </summary>
    private readonly Dictionary<string, Queue<DateTime>> _sends = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates a chat directory over <paramref name="host"/>, falling back to session ids when <paramref name="titleResolver"/> is omitted.
    /// </summary>
    public DaemonChatDirectory(
        ISessionHost host,
        Func<string, string, string?, string>? titleResolver = null)
    {
        _host = host;
        _titleResolver = titleResolver ?? ((sessionId, _, _) => sessionId);
    }

    /// <summary>
    /// Creates a title resolver that looks up real chat titles from <paramref name="settingsPath"/>
    /// (for Antigravity sessions) and <paramref name="store"/> (for Claude Code transcripts),
    /// refreshing when files change so renames show up without restarting the daemon.
    /// </summary>
    public static Func<string, string, string?, string> CreateTitleResolver(SessionStore store, string settingsPath) =>
        new TitleResolver(store, settingsPath).Resolve;

    /// <summary>
    /// The other chats with a session id, deduplicated per session and annotated with their state.
    /// </summary>
    public Task<IReadOnlyList<ChatInfo>> ListAsync(string? callerKey)
    {
        IReadOnlyList<ChatInfo> list = DistinctOtherSnapshots(callerKey)
            .Select(ToChatInfo)
            .ToList();
        return Task.FromResult(list);
    }

    /// <summary>
    /// Delivers a message to another running chat matched by id, key, or exact title, within the send limit;
    /// throws <see cref="ChatMessageException"/> when delivery is not possible.
    /// </summary>
    public async Task<string> SendAsync(string? callerKey, string target, string message)
    {
        var sender = callerKey is null ? null : _host.Find(callerKey);
        var (targetRuntime, targetTitle) = FindTarget(callerKey, sender, target);

        if (callerKey is not null && !TryCountSend(callerKey))
        {
            throw new ChatMessageException($"This chat has sent {MaxSends} messages in the last {SendWindow.TotalMinutes:0} minutes. " +
                "Stop and tell the user, in case the chats are answering each other in a loop.");
        }

        if (!targetRuntime.IsProcessRunning)
        {
            throw new ChatMessageException($"\"{targetTitle}\" is not running right now, so the message could not be delivered.");
        }

        var senderInfo = DescribeSender(sender);
        var envelope = ChatTools.Envelope(senderInfo, message);

        try
        {
            return await DeliverAsync(targetRuntime, targetTitle, envelope, senderInfo?.Title).ConfigureAwait(false);
        }
        catch (ChatMessageException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ChatMessageException($"\"{targetTitle}\" could not be sent the message: {ex.Message}");
        }
    }

    /// <summary>
    /// Resolves <paramref name="target"/> against other sessions by id or key first, then by exact case-insensitive title.
    /// </summary>
    private (ISessionRuntime Runtime, string Title) FindTarget(string? callerKey, ISessionRuntime? sender, string target)
    {
        var trimmedTarget = target.Trim();
        var others = DistinctOtherSnapshots(callerKey)
            .Select(s => (Snapshot: s, Title: ResolveTitle(s.SessionId!, s.Backend, s.WorkingDirectory)))
            .ToList();

        var matches = others
            .Where(x => string.Equals(x.Snapshot.SessionId, trimmedTarget, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Snapshot.Key, trimmedTarget, StringComparison.Ordinal))
            .ToList();

        if (matches.Count == 0)
        {
            matches = others
                .Where(x => string.Equals(x.Title.Trim(), trimmedTarget, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            throw new ChatMessageException($"No other active daemon chat has the id or title \"{target}\". Call list_chats for the open ones.");
        }

        if (matches.Count > 1)
        {
            throw new ChatMessageException($"{matches.Count} chats are titled \"{target}\". Use an id from list_chats.");
        }

        var chosen = matches[0];
        var runtime = _host.Find(chosen.Snapshot.Key) ?? _host.FindBySessionId(chosen.Snapshot.SessionId!);
        if (runtime is null || ReferenceEquals(runtime, sender))
        {
            throw new ChatMessageException($"No other active daemon chat has the id or title \"{target}\". Call list_chats for the open ones.");
        }

        return (runtime, chosen.Title);
    }

    /// <summary>
    /// Who the message is from, for its envelope; null when the sender has no session id yet.
    /// </summary>
    private ChatInfo? DescribeSender(ISessionRuntime? sender)
    {
        if (sender is not { SessionId: { } sid }) return null;

        return new ChatInfo(
            sid,
            ResolveTitle(sid, sender.Backend, sender.WorkingDirectory),
            sender.DisplayName,
            sender.WorkingDirectory,
            sender.IsTurnRunning ? "working" : "idle");
    }

    /// <summary>
    /// Puts the envelope into the target: steered into its running turn, queued behind it, or sent as a prompt when idle.
    /// </summary>
    private static async Task<string> DeliverAsync(ISessionRuntime targetRuntime, string targetTitle, string envelope, string? from)
    {
        if (targetRuntime.IsTurnRunning && targetRuntime.CanSteer)
        {
            await targetRuntime.SteerAsync(envelope, null, Guid.NewGuid().ToString()).ConfigureAwait(false);
            return $"Delivered into \"{targetTitle}\"'s running turn: it reads it at its next step.";
        }

        if (targetRuntime is SessionRuntime sr)
        {
            sr.AutoDrainQueueWhenIdle = true;
            var queued = await sr.EnqueueOrSendAsync(envelope, from: from).ConfigureAwait(false);
            return queued
                ? $"Queued for \"{targetTitle}\": it is in a turn and gets the message when that ends."
                : $"Delivered to \"{targetTitle}\", which is working on it now.";
        }

        if (targetRuntime.IsTurnRunning)
        {
            throw new ChatMessageException($"\"{targetTitle}\" is busy in a turn and cannot accept a mid-turn message right now.");
        }

        await targetRuntime.SendPromptAsync(envelope).ConfigureAwait(false);
        return $"Delivered to \"{targetTitle}\", which is working on it now.";
    }

    /// <summary>
    /// Deduplicates snapshots by <see cref="SessionSnapshot.SessionId"/> (preferring running over stopped,
    /// then active turns, then most recent activity) so a stopped runtime and a resumed runtime for the same
    /// session never appear twice or block addressing that session by id.
    /// </summary>
    private IEnumerable<SessionSnapshot> DistinctOtherSnapshots(string? callerKey)
    {
        var bySessionId = new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _host.ListSnapshots())
        {
            if (string.Equals(s.Key, callerKey, StringComparison.Ordinal) || s.SessionId is null) continue;

            if (!bySessionId.TryGetValue(s.SessionId, out var existing) || IsPreferred(s, existing))
            {
                bySessionId[s.SessionId] = s;
            }
        }

        return bySessionId.Values;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> should replace <paramref name="existing"/> for the same session id.
    /// </summary>
    private static bool IsPreferred(SessionSnapshot candidate, SessionSnapshot existing)
    {
        if (candidate.IsProcessRunning != existing.IsProcessRunning) return candidate.IsProcessRunning;
        if (candidate.IsTurnRunning != existing.IsTurnRunning) return candidate.IsTurnRunning;

        return candidate.LastActivityUtc > existing.LastActivityUtc;
    }

    /// <summary>
    /// Projects a session snapshot into a <see cref="ChatInfo"/> entry for <c>list_chats</c>.
    /// </summary>
    private ChatInfo ToChatInfo(SessionSnapshot s) => new(
        s.SessionId!,
        ResolveTitle(s.SessionId!, s.Backend, s.WorkingDirectory),
        AgentBackends.Name(s.Backend),
        s.WorkingDirectory,
        s.IsTurnRunning
            ? "working"
            : s.IsProcessRunning
                ? "idle"
                : "stopped");

    /// <summary>
    /// Resolves a non-empty title for <paramref name="sessionId"/>, falling back to the id itself.
    /// </summary>
    private string ResolveTitle(string sessionId, string backend, string? folder)
    {
        var resolved = _titleResolver(sessionId, backend, folder);
        return string.IsNullOrWhiteSpace(resolved) ? sessionId : resolved;
    }

    /// <summary>
    /// Collapses line breaks and trims a chat title to at most 80 characters.
    /// </summary>
    private static string NormalizeTitle(string title)
    {
        var oneLine = title.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 80 ? oneLine : oneLine[..79].TrimEnd() + "…";
    }

    /// <summary>
    /// Counts a send against the caller's limit; returns false without counting when the limit is exhausted.
    /// </summary>
    private bool TryCountSend(string callerKey)
    {
        lock (_rateLock)
        {
            if (!_sends.TryGetValue(callerKey, out var times))
            {
                _sends[callerKey] = times = new Queue<DateTime>();
            }

            var now = DateTime.UtcNow;
            while (times.Count > 0 && now - times.Peek() > SendWindow)
            {
                times.Dequeue();
            }

            if (times.Count >= MaxSends) return false;

            times.Enqueue(now);
            return true;
        }
    }

    /// <summary>
    /// Cached lookup of real chat titles from <c>settings.json</c> (Antigravity) and <see cref="SessionStore"/> (Claude Code).
    /// </summary>
    private sealed class TitleResolver(SessionStore store, string settingsPath)
    {
        /// <summary>
        /// Minimum interval between full <see cref="SessionStore.Scan"/> refreshes.
        /// </summary>
        private static readonly TimeSpan StoreScanInterval = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Guards the cached settings and title map.
        /// </summary>
        private readonly Lock _cacheLock = new();

        /// <summary>
        /// Whether <see cref="SessionStore.LoadCache"/> has been called once.
        /// </summary>
        private bool _storeCacheWarmed;

        /// <summary>
        /// Cached Claude Code titles by session id.
        /// </summary>
        private Dictionary<string, string> _titlesBySessionId = new(StringComparer.Ordinal);

        /// <summary>
        /// UTC timestamp of the last <see cref="SessionStore.Scan"/>.
        /// </summary>
        private DateTime _lastStoreScanUtc;

        /// <summary>
        /// Last observed UTC write time of <c>settings.json</c>.
        /// </summary>
        private DateTime _lastSettingsWriteUtc;

        /// <summary>
        /// Most recently loaded settings snapshot, retained across transient read errors.
        /// </summary>
        private NomadSettings? _cachedSettings;

        /// <summary>
        /// Resolves the current title for <paramref name="sessionId"/>, falling back to <paramref name="sessionId"/>.
        /// </summary>
        public string Resolve(string sessionId, string backend, string? _)
        {
            if (string.IsNullOrWhiteSpace(sessionId)) return "";

            lock (_cacheLock)
            {
                var settings = LoadSettingsLocked();
                if (settings.AntigravitySessions.TryGetValue(sessionId, out var agy)
                    && !string.IsNullOrWhiteSpace(agy.Title))
                {
                    return NormalizeTitle(agy.Title);
                }

                if (string.Equals(AgentBackends.Normalize(backend), AgentBackends.ClaudeCode, StringComparison.Ordinal))
                {
                    if (DateTime.UtcNow - _lastStoreScanUtc > StoreScanInterval) RefreshStoreLocked();
                    if (_titlesBySessionId.TryGetValue(sessionId, out var title)) return title;
                }
            }

            return sessionId;
        }

        /// <summary>
        /// Reloads <c>settings.json</c> when its write time changed, keeping the previous copy if reading fails.
        /// </summary>
        private NomadSettings LoadSettingsLocked()
        {
            DateTime writeUtc = default;
            try
            {
                if (File.Exists(settingsPath)) writeUtc = File.GetLastWriteTimeUtc(settingsPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (_cachedSettings is null || writeUtc != _lastSettingsWriteUtc)
            {
                if (SettingsStore.TryLoad(settingsPath, out var loaded) && loaded is not null)
                {
                    _cachedSettings = loaded;
                    _lastSettingsWriteUtc = writeUtc;
                }
            }

            return _cachedSettings ?? new NomadSettings();
        }

        /// <summary>
        /// Refreshes the cached Claude Code titles from <see cref="SessionStore"/>.
        /// </summary>
        private void RefreshStoreLocked()
        {
            try
            {
                if (!_storeCacheWarmed)
                {
                    _storeCacheWarmed = true;
                    store.LoadCache();
                }

                var scanned = store.Scan();
                var next = new Dictionary<string, string>(scanned.Count, StringComparer.Ordinal);
                foreach (var summary in scanned)
                {
                    if (!string.IsNullOrWhiteSpace(summary.Title)) next[summary.SessionId] = NormalizeTitle(summary.Title);
                }

                _titlesBySessionId = next;
                _lastStoreScanUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
