using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nomad.Core.Git;
using Nomad.Core.Sessions;

namespace Nomad.App.ViewModels;

/// <summary>
/// The pull requests and issues page: shown in place of the session, and the sessions it starts in the background.
/// </summary>
public sealed partial class MainViewModel
{
    #region The page

    /// <summary>
    /// The page's lists and model chips, kept while it is closed so it comes back as it was.
    /// </summary>
    public WorkPageViewModel WorkPage => field ??= new WorkPageViewModel(this);

    /// <summary>
    /// The page is shown in place of the session (the sidebar's "Pull requests & issues", or the new-session page's button).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSidePanel), nameof(IsNewSelected), nameof(ShowSessionChrome))]
    public partial bool IsWorkPageOpen { get; set; }

    /// <summary>
    /// The title bar's session parts (title, branch, side panel and Files switch): hidden while the page is shown.
    /// </summary>
    public bool ShowSessionChrome => !IsWorkPageOpen;

    /// <summary>
    /// Shows the page in place of the session.
    /// </summary>
    [RelayCommand]
    public void OpenWorkPage() => IsWorkPageOpen = true;

    /// <summary>
    /// Takes the page away, back to the session.
    /// </summary>
    [RelayCommand]
    public void CloseWorkPage() => IsWorkPageOpen = false;

    /// <summary>
    /// The page loads and refreshes only while it is shown.
    /// </summary>
    partial void OnIsWorkPageOpenChanged(bool value)
    {
        if (value)
        {
            WorkPage.Show();
        }
        else
        {
            WorkPage.Hide();
        }
    }

    /// <summary>
    /// The folders the page lists: the top three projects (pinned repositories and folders first, then the latest).
    /// </summary>
    public IReadOnlyList<string> WorkFolders()
    {
        var pinnedRepos = Settings.PinnedRepos.Values.Where(Directory.Exists);
        var pinned = Settings.PinnedFolders.Where(Directory.Exists);
        return [.. pinnedRepos.Concat(pinned).Concat(RecentFolders).DistinctBy(f => f.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase).Take(3)];
    }

    #endregion

    #region Background sessions

    /// <summary>
    /// Sessions started in the background that have no id yet: counted as open (quitting waits for their turns) until
    /// <see cref="OnSessionIdentified"/> lists them.
    /// </summary>
    private readonly List<SessionViewModel> _starting = [];

    /// <summary>
    /// Starts a session on the chosen agent in <paramref name="folder"/> (or a new worktree of it) and sends it
    /// <paramref name="prompt"/>, without showing it: it joins the Alive list and runs as any other. Throws when git can't
    /// make the worktree.
    /// </summary>
    public async Task<SessionViewModel> StartBackgroundSessionAsync(string folder, string prompt, string title, string backend,
        string? model, bool worktree, WorkItem? workItem = null)
    {
        var workFolder = worktree ? await GitInfo.AddWorktreeAsync(folder) : folder;
        var session = new SessionViewModel(this, workFolder, backend) { StartsInPlace = true, InitialTitle = title, WorkItem = workItem };

        if (!string.IsNullOrEmpty(model))
        {
            session.Model = model;
            session.Effort = EffortFor(model, backend);
        }

        _starting.Add(session);
        _ = session.SendPromptAsync(prompt);

        return session;
    }

    /// <summary>
    /// Starts a side task Claude suggested in <paramref name="parent"/> as a chat of its own, on the same agent, model and mode,
    /// and sends it <paramref name="prompt"/> without showing it: the sidebar lists it under its parent.
    /// </summary>
    public SessionViewModel StartForkedSession(SessionViewModel parent, string prompt, string toolUseId)
    {
        // In its project itself, not in the parent's worktree: a new one, if the Worktree switch says so, comes from there.
        var folder = parent.Folder is { } own ? GitInfo.WorktreeOwner(own) ?? own : null;
        var session = new SessionViewModel(this, folder, parent.Backend)
        {
            ForkedFrom = parent.SessionId,
            ForkedFromCall = toolUseId,
            Model = parent.Model,
            Effort = parent.Effort,
            PermissionMode = parent.PermissionMode,
        };
        _starting.Add(session);
        _ = session.SendPromptAsync(prompt);
        return session;
    }

    /// <summary>
    /// A chat a phone starts: as the new-session page would start one on <paramref name="backend"/> in <paramref name="folder"/>,
    /// with this PC's defaults, but in the background, so the window stays where it is. Counted as open until it has its id.
    /// </summary>
    public SessionViewModel StartPhoneChat(string backend, string? folder)
    {
        var session = new SessionViewModel(this, folder, backend) { StartsInPlace = true };
        _starting.Add(session);
        return session;
    }

    /// <summary>
    /// A chat another chat spawns via <c>start_chat</c>: runs in the background without switching the active chat.
    /// </summary>
    public SessionViewModel StartSpawnedChat(string backend, string folder, string? model, string? effort, string mode)
    {
        var session = new SessionViewModel(this, folder, backend)
        {
            StartsInPlace = true,
            PermissionMode = mode,
        };
        if (!string.IsNullOrWhiteSpace(model)) session.Model = model;
        if (!string.IsNullOrWhiteSpace(effort)) session.Effort = effort;

        _starting.Add(session);
        return session;
    }

    /// <summary>A phone's chat that failed to start: no longer counted as starting.</summary>
    public void DropPhoneChat(SessionViewModel session) => _starting.Remove(session);

    /// <summary>
    /// The newest chats in the Idle list that aren't open here, pinned first: the phone lists them under the open ones.
    /// Archived chats, chats another PC or the phone runs, and chats with no transcript yet are left out.
    /// </summary>
    public IEnumerable<SessionListItemViewModel> ClosedChats(int max) =>
        _all.Where(r => !r.IsArchived && r.CanManage && r.IsStored && !r.IsOnOtherPc && !_open.ContainsKey(r.SessionId))
            .OrderByDescending(r => r.IsPinned).ThenByDescending(r => r.LastActivityUtc).Take(max);

    // Idle chats the phone is reading, newest last: loaded for it, but not open here, so the PC's lists don't change.
    private readonly List<SessionViewModel> _peeked = [];
    private const int PeekedKept = 6;

    /// <summary>
    /// A chat from the Idle list for the phone to read: its transcript loads, but it isn't opened here (it stays in Idle,
    /// on the PC and on the phone) until <see cref="OpenPeeked"/>. Null when there is no such row or it can't be read.
    /// </summary>
    public SessionViewModel? PeekForPhone(string backend, string sessionId)
    {
        if (_peeked.FirstOrDefault(p => p.SessionId == sessionId && p.Backend == backend) is { } kept)
        {
            return kept;
        }

        if (_open.ContainsKey(sessionId)
            || _all.FirstOrDefault(r => r.SessionId == sessionId && r.Backend == backend) is not { } row
            || row.IsArchived || !row.CanManage || !row.IsStored || row.IsOnOtherPc)
        {
            return null;
        }

        var session = NewStoredSession(row);
        _ = LoadHistoryAsync(session, row);
        _peeked.Add(session);
        if (_peeked.Count > PeekedKept)
        {
            _peeked.RemoveAt(0);
        }

        return session;
    }

    public bool IsPeeked(SessionViewModel session) => _peeked.Contains(session);

    /// <summary>
    /// The phone acts on a chat it was only reading (a prompt, a setting): it opens here, as clicking its row does. If it
    /// was opened here meanwhile, that open one is what the phone now acts on.
    /// </summary>
    public SessionViewModel OpenPeeked(SessionViewModel session)
    {
        _peeked.Remove(session);
        if (session.SessionId is not { } id)
        {
            return session;
        }

        if (_open.TryGetValue(id, out var open))
        {
            return open;
        }

        _open[id] = session;
        return session;
    }

    /// <summary>The list row of an open chat, which the list's own Rename, Pin and Archive act on.</summary>
    public SessionListItemViewModel? RowOf(SessionViewModel session) =>
        session.SessionId is { } id ? _all.FirstOrDefault(s => s.SessionId == id) : null;

    /// <summary>Renames a chat as the list's Rename does; false when it has no row or the title couldn't be saved.</summary>
    public bool RenameFromPhone(SessionViewModel session, string title)
    {
        if (RowOf(session) is not { } row)
        {
            return false;
        }

        row.RenameText = title;
        row.IsRenaming = true;
        EndRename(row, save: true);
        return row.Title == SessionTitles.Shorten(title.ReplaceLineEndings(" ").Trim());
    }

    /// <summary>
    /// Opens the listed session <paramref name="sessionId"/>; false when it isn't listed (deleted, say).
    /// </summary>
    public bool OpenListedSession(string sessionId)
    {
        if (_all.FirstOrDefault(s => s.SessionId == sessionId) is not { } row) return false;

        IsWorkPageOpen = false;
        _ = OpenSessionAsync(row);
        return true;
    }

    /// <summary>
    /// Shows a session the page started that isn't listed yet.
    /// </summary>
    public void ShowSession(SessionViewModel session)
    {
        IsWorkPageOpen = false;
        Current = session;
    }

    /// <summary>
    /// The listed session working on a pull request or issue: the one the page started for it, else the latest whose
    /// transcript or branch links it.
    /// </summary>
    public SessionListItemViewModel? SessionRowFor(string url, SessionViewModel? started)
    {
        if (started?.SessionId is { } id && _all.FirstOrDefault(s => s.SessionId == id) is { } own) return own;

        return _all.FirstOrDefault(s => !s.IsArchived && Links(s, url));
    }

    /// <summary>
    /// The session row names the pull request or issue: as what its transcript mentions, or what its branch is for.
    /// </summary>
    private static bool Links(SessionListItemViewModel row, string url) =>
        Same(row.PullRequestUrl, url) || Same(row.IssueUrl, url) || Same(row.PullRequest?.Url, url) || Same(row.Issue?.Url, url);

    /// <summary>
    /// The same URL, whatever the case.
    /// </summary>
    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    #endregion
}
