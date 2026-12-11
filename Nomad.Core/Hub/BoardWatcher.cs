using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// What a chat another PC runs is doing, from that PC's entry on the board: <c>working</c>, <c>waiting</c> (a card waits on
/// the user) or <c>idle</c>, and whether background work of it runs (subagents, commands, workflows).
/// </summary>
public sealed record RemoteChat(string State, bool Background);

/// <summary>
/// Watches the board (docs/mobile.md), where every PC lists its chats for the phone, so this PC's list can show what the
/// chats other PCs run are doing.
/// </summary>
public sealed class BoardWatcher : IDisposable
{
    /// <summary>
    /// The hub connection.
    /// </summary>
    private readonly HubClient _client;

    /// <summary>
    /// This PC's device id (empty until the hub has told it): its own entry is left out.
    /// </summary>
    private readonly Func<Guid> _me;

    /// <summary>
    /// The PCs on the board, by device id.
    /// </summary>
    private readonly Dictionary<Guid, BoardDevice> _devices = [];

    /// <summary>
    /// Guards <see cref="_devices"/> and <see cref="_last"/>.
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>
    /// The chats last told of, so a board change that changes none of them isn't told.
    /// </summary>
    private Dictionary<string, RemoteChat> _last = [];

    public BoardWatcher(HubClient client, Func<Guid> me)
    {
        _client = client;
        _me = me;
        client.BoardChanged += OnBoardChanged;
        client.ConnectionChanged += OnConnectionChanged;
    }

    /// <summary>
    /// The chats other PCs run changed what they do: session id to what it does now.
    /// </summary>
    public event Action<IReadOnlyDictionary<string, RemoteChat>>? Changed;

    public void Dispose()
    {
        _client.BoardChanged -= OnBoardChanged;
        _client.ConnectionChanged -= OnConnectionChanged;
    }

    /// <summary>
    /// Connected: the board as it is now, and its changes from here on. Offline: nothing is known.
    /// </summary>
    private async void OnConnectionChanged(bool up)
    {
        if (!up)
        {
            Replace([]);
            return;
        }

        try
        {
            Replace(await _client.BoardWatchAsync().ConfigureAwait(false));
        }
        catch (Exception)
        {
            // A hub older than the board, or with relays off: the other PCs' chats show no state.
        }
    }

    private void Replace(IReadOnlyList<BoardDevice> devices)
    {
        lock (_lock)
        {
            _devices.Clear();
            foreach (var device in devices)
            {
                _devices[device.DeviceId] = device;
            }
        }

        Raise();
    }

    /// <summary>
    /// A PC's chats changed; one older than the entry kept (they can cross) is dropped.
    /// </summary>
    private void OnBoardChanged(BoardDevice device)
    {
        lock (_lock)
        {
            if (_devices.TryGetValue(device.DeviceId, out var known) && known.Seq > device.Seq) return;

            _devices[device.DeviceId] = device;
        }

        Raise();
    }

    private void Raise()
    {
        Dictionary<string, RemoteChat> chats;
        lock (_lock)
        {
            chats = Chats();
            if (chats.Count == _last.Count && chats.All(c => _last.GetValueOrDefault(c.Key) == c.Value)) return;

            _last = chats;
        }

        Changed?.Invoke(chats);
    }

    /// <summary>
    /// The other PCs' live chats; one two PCs list (it moved) is the busier entry.
    /// </summary>
    private Dictionary<string, RemoteChat> Chats()
    {
        var me = _me();
        return _devices.Values
            .Where(d => d.DeviceId != me)
            .SelectMany(d => d.Chats)
            .Where(c => c.State is "working" or "waiting" or "idle")
            .GroupBy(c => c.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Busiest(g), StringComparer.Ordinal);
    }

    private static RemoteChat Busiest(IEnumerable<BoardChat> entries)
    {
        var chat = entries
            .OrderByDescending(c => c.State switch { "waiting" => 2, "working" => 1, _ => 0 })
            .ThenByDescending(c => c.Background)
            .First();
        return new RemoteChat(chat.State, chat.Background);
    }
}
