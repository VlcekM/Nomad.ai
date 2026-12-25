using Avalonia.Threading;
using Nomad.Core.Agents;
using Nomad.Core.Antigravity;

namespace Nomad.App.ViewModels;

/// <summary>
/// The chats open in this window, for the chat tools: what <c>list_chats</c> shows, where <c>send_to_chat</c> delivers,
/// and how <c>start_chat</c> spawns a new chat. A message goes into a Claude Code chat's running turn (read at its next step,
/// as one typed there would be), else through the target chat's own queue.
/// </summary>
internal sealed class ChatDirectory(MainViewModel main) : IChatDirectory
{
    #region Listing and delivery

    /// <summary>
    /// Lists the open chats other than the caller's.
    /// </summary>
    public Task<IReadOnlyList<ChatInfo>> ListAsync(string? callerKey) =>
        Dispatcher.UIThread.InvokeAsync<IReadOnlyList<ChatInfo>>(() => List(callerKey)).GetTask();

    /// <summary>
    /// Delivers <paramref name="message"/> to the chat with the id or exact title <paramref name="target"/>, on the UI thread.
    /// </summary>
    public Task<string> SendAsync(string? callerKey, string target, string message) =>
        Dispatcher.UIThread.InvokeAsync(() => SendOnUiAsync(callerKey, target, message));

    /// <summary>
    /// Starts a new chat on the requested backend and sends it the first prompt, on the UI thread.
    /// </summary>
    public Task<string> StartAsync(string? callerKey, StartChatRequest request) =>
        Dispatcher.UIThread.InvokeAsync(() => StartOnUiAsync(callerKey, request));

    /// <summary>
    /// The open chats other than the caller's, as the tools describe them.
    /// </summary>
    private IReadOnlyList<ChatInfo> List(string? callerKey) => Chats()
        .Where(s => s.ChatKey != callerKey)
        .Select(Info)
        .ToList();

    /// <summary>
    /// Finds the target, counts the send against the caller's limit and delivers the message there; returns what to tell the sender.
    /// </summary>
    private async Task<string> SendOnUiAsync(string? callerKey, string target, string message)
    {
        var sender = Chats().FirstOrDefault(s => s.ChatKey == callerKey);
        var chat = FindTarget(sender, target);

        if (callerKey is not null && !TryCountSend(callerKey))
        {
            throw new ChatMessageException($"This chat has sent {MaxSends} messages in the last {SendWindow.TotalMinutes:0} minutes. " +
                "Stop and tell the user, in case the chats are answering each other in a loop.");
        }

        var envelope = ChatTools.Envelope(sender is null ? null : Info(sender), message);
        var delivery = await chat.ReceiveMessageAsync(envelope);

        return delivery switch
        {
            MessageDelivery.IntoTurn => $"Delivered into \"{chat.Title}\"'s running turn: it reads it at its next step.",
            MessageDelivery.Queued => $"Queued for \"{chat.Title}\": it is in a turn and gets the message when that ends.",
            MessageDelivery.RunningElsewhere => throw new ChatMessageException(
                $"\"{chat.Title}\" is running in another Nomad window or a terminal, which keeps it. Nothing was sent."),
            MessageDelivery.Failed => throw new ChatMessageException(
                $"\"{chat.Title}\" could not be sent the message: {DeliveryError(chat)}."),
            _ => $"Delivered to \"{chat.Title}\", which is working on it now.",
        };
    }

    /// <summary>
    /// Starts a new background chat on the requested backend and sends it the enveloped initial prompt.
    /// </summary>
    private async Task<string> StartOnUiAsync(string? callerKey, StartChatRequest request)
    {
        if (callerKey is not null && !TryCount(_spawns, callerKey, MaxSpawns))
        {
            throw new ChatMessageException($"This chat has started {MaxSpawns} chats in the last {SendWindow.TotalMinutes:0} minutes. " +
                "Stop and check with the user before starting more.");
        }

        var settings = main.Settings;
        var sender = Chats().FirstOrDefault(s => s.ChatKey == callerKey);
        var backend = ChatTools.ResolveBackend(request.Backend, sender?.Backend ?? settings.DefaultBackend);
        var model = ChatTools.ResolveModel(backend, request.Model, settings);
        var effort = string.IsNullOrWhiteSpace(request.Effort) ? settings.DefaultEffort : request.Effort.Trim();
        var mode = ChatTools.NormalizeMode(request.Mode, sender?.PermissionMode ?? settings.DefaultPermissionMode);
        var folder = ResolveStartFolder(request.Folder, sender?.Folder);

        var session = main.StartSpawnedChat(backend, folder, model, effort, mode);
        var envelope = ChatTools.SpawnEnvelope(sender is null ? null : Info(sender), request.Prompt);
        var delivery = await session.ReceiveMessageAsync(envelope);

        if (delivery == MessageDelivery.Failed)
        {
            main.DropPhoneChat(session);
            throw new ChatMessageException($"Could not start {AgentBackends.Name(backend)} chat: {DeliveryError(session)}.");
        }

        await WaitForSessionIdAsync(session);

        if (backend == AgentBackends.Antigravity
            && !string.IsNullOrWhiteSpace(request.Title)
            && !string.IsNullOrWhiteSpace(session.SessionId))
        {
            AntigravityTitles.Write(session.SessionId, request.Title.Trim());
        }

        var id = session.SessionId ?? session.ChatKey;
        var modelLabel = string.IsNullOrWhiteSpace(model) ? "" : $" on {model}";
        return $"Started {AgentBackends.Name(backend)} chat{modelLabel} (id {id}) in {folder}. It is working on your prompt now and can be messaged with send_to_chat.";
    }

    /// <summary>
    /// Resolves the working directory for a spawned chat: the requested folder (must exist), else the caller's folder,
    /// else the last used folder, else the user profile folder.
    /// </summary>
    private string ResolveStartFolder(string? requested, string? callerFolder)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var trimmed = requested.Trim();
            if (!Directory.Exists(trimmed)) throw new ChatMessageException($"Folder \"{trimmed}\" does not exist.");

            return Path.GetFullPath(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(callerFolder) && Directory.Exists(callerFolder)) return callerFolder;
        if (!string.IsNullOrWhiteSpace(main.Settings.LastFolder) && Directory.Exists(main.Settings.LastFolder)) return main.Settings.LastFolder;

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// Waits briefly for the new session to receive its backend session id.
    /// </summary>
    private static async Task WaitForSessionIdAsync(SessionViewModel session)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (session.SessionId is null && DateTime.UtcNow < deadline && (session.IsProcessRunning || session.IsTurnRunning))
        {
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Describes the latest error shown by a chat that could not receive a message.
    /// </summary>
    private static string DeliveryError(SessionViewModel chat) =>
        chat.Items.LastOrDefault() is ErrorItem error ? error.Message : "its agent did not start";

    /// <summary>
    /// The one chat other than <paramref name="sender"/> with the id <paramref name="target"/>, or else with that exact title; throws
    /// <see cref="ChatMessageException"/> when there is none or more than one.
    /// </summary>
    private SessionViewModel FindTarget(SessionViewModel? sender, string target)
    {
        var chats = Chats().Where(s => !ReferenceEquals(s, sender)).ToList();
        var matches = chats.Where(s => string.Equals(s.SessionId, target, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) matches = chats.Where(s => string.Equals(s.Title.Trim(), target, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 0)
            throw new ChatMessageException($"No open chat has the id or title \"{target}\". Call list_chats for the open ones.");

        if (matches.Count > 1) throw new ChatMessageException($"{matches.Count} chats are titled \"{target}\". Use an id from list_chats.");

        return matches[0];
    }

    /// <summary>
    /// The chats the tools can reach: opened, with a session id, and not a phone session.
    /// </summary>
    private IEnumerable<SessionViewModel> Chats() => main.ReachableChats;

    /// <summary>
    /// How the tools describe <paramref name="s"/>.
    /// </summary>
    private static ChatInfo Info(SessionViewModel s) => new(s.SessionId!, s.TitleOrPlaceholder, s.BackendName, s.Folder, State(s));

    /// <summary>
    /// What <paramref name="s"/> is doing: working, idle (its agent is running) or stopped.
    /// </summary>
    private static string State(SessionViewModel s) => s.IsTurnRunning
        ? "working"
        : s.IsProcessRunning
            ? "idle"
            : "stopped";

    #endregion

    #region Send limit

    /// <summary>
    /// How many messages a chat may send in <see cref="SendWindow"/>: a loop between two chats is stopped here.
    /// </summary>
    private const int MaxSends = 10;

    /// <summary>
    /// How many new chats a chat may start in <see cref="SendWindow"/>.
    /// </summary>
    private const int MaxSpawns = 10;

    /// <summary>
    /// The window <see cref="MaxSends"/> and <see cref="MaxSpawns"/> count in.
    /// </summary>
    private static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When each chat (by its key) sent its messages within the window, oldest first.
    /// </summary>
    private readonly Dictionary<string, Queue<DateTime>> _sends = new(StringComparer.Ordinal);

    /// <summary>
    /// When each chat (by its key) started new chats within the window, oldest first.
    /// </summary>
    private readonly Dictionary<string, Queue<DateTime>> _spawns = new(StringComparer.Ordinal);

    /// <summary>
    /// Counts one more message from the chat with <paramref name="callerKey"/>; false when it has reached the limit.
    /// </summary>
    private bool TryCountSend(string callerKey) => TryCount(_sends, callerKey, MaxSends);

    /// <summary>
    /// Counts one more action in <paramref name="buckets"/> for <paramref name="callerKey"/>; false when <paramref name="limit"/> is reached.
    /// </summary>
    private static bool TryCount(Dictionary<string, Queue<DateTime>> buckets, string callerKey, int limit)
    {
        if (!buckets.TryGetValue(callerKey, out var times)) buckets[callerKey] = times = new Queue<DateTime>();

        var now = DateTime.UtcNow;
        while (times.Count > 0 && now - times.Peek() > SendWindow)
        {
            times.Dequeue();
        }

        if (times.Count >= limit) return false;

        times.Enqueue(now);
        return true;
    }

    #endregion
}
