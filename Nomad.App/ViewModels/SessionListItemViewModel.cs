using CommunityToolkit.Mvvm.ComponentModel;
using Nomad.App.Controls;
using Nomad.App.Infrastructure;

namespace Nomad.App.ViewModels;

/// <summary>A row in the sidebar's Alive or Idle list.</summary>
public sealed partial class SessionListItemViewModel : ObservableObject
{
    public SessionListItemViewModel(string sessionId)
    {
        SessionId = sessionId;
    }

    public string SessionId { get; }

    /// <summary>The Claude Code transcript; null for an OpenCode or Codex session (each keeps its own store).</summary>
    public string? FilePath { get; set; }

    /// <summary>The agent the session runs on (Nomad.Core.Agents.AgentBackends).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenCode), nameof(IsCodex), nameof(IsClaudeCode), nameof(ShowLogo))]
    public partial string Backend { get; set; } = Nomad.Core.Agents.AgentBackends.ClaudeCode;

    public bool IsOpenCode => Backend == Nomad.Core.Agents.AgentBackends.OpenCode;

    public bool IsCodex => Backend == Nomad.Core.Agents.AgentBackends.Codex;

    public bool IsClaudeCode => Backend == Nomad.Core.Agents.AgentBackends.ClaudeCode;

    public string BackendName => Nomad.Core.Agents.AgentBackends.Name(Backend);

    /// <summary>The default agent is identified by the absence of a logo.</summary>
    public static string? MainBackend { get; set; }

    /// <summary>Show other agents beside the session title.</summary>
    public bool ShowLogo => Backend != MainBackend;

    /// <summary>The main agent changed: the logo shows or hides.</summary>
    public void RefreshLogo()
    {
        OnPropertyChanged(nameof(ShowLogo));
    }

    /// <summary>There is something to open: a transcript, a session in OpenCode's or Codex's store, or an archived hub stub.</summary>
    public bool IsStored => FilePath is not null || !IsClaudeCode || IsHubArchived;

    /// <summary>
    /// Archived on Nomad Hub without local files on this PC; unarchiving downloads the full session on demand.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStored), nameof(ToolTipText))]
    public partial bool IsHubArchived { get; set; }

    /// <summary>
    /// Stored byte size reported by the hub for an offloaded archived session.
    /// </summary>
    public long HubSize { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    /// <summary>The row shows a text box with <see cref="RenameText"/> in place of the title.</summary>
    [ObservableProperty]
    public partial bool IsRenaming { get; set; }

    [ObservableProperty]
    public partial string RenameText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(ShowWorktreeMark), nameof(WorktreeToolTip), nameof(ProjectLine))]
    public partial string? WorkingDirectory { get; set; }

    /// <summary>The folder its transcript last recorded: where it works now (Claude may have moved, into a worktree say).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText), nameof(ShowWorktreeMark), nameof(WorktreeToolTip), nameof(ProjectLine))]
    public partial string? CurrentDirectory { get; set; }

    /// <summary>Where it works now, else where it started.</summary>
    public string? WorkFolder => CurrentDirectory ?? WorkingDirectory;

    /// <summary>It works in a worktree: a worktree icon on the row's left (the merged one instead, once its branch is merged).</summary>
    public bool ShowWorktreeMark => !IsWorktreeMerged && WorkFolder is { } folder && Nomad.Core.Git.GitInfo.WorktreeOwner(folder) is not null;

    public string WorktreeToolTip => WorktreeName is { } name ? $"Worktree {name}" : "Worktree";

    /// <summary>The worktree it works in (<c>.claude\worktrees\&lt;name&gt;</c>); null outside one.</summary>
    private string? WorktreeName => WorkFolder is { } folder ? Nomad.Core.Git.GitInfo.WorktreeName(folder) : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    public partial DateTime LastActivityUtc { get; set; }

    /// <summary>
    /// The session it was forked from (a side task Claude suggested, started from that chat's card); null once unforked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsForked))]
    public partial string? ParentSessionId { get; set; }

    /// <summary>
    /// Forked from another session: its row never shows the project line, and its menu offers Unfork.
    /// </summary>
    public bool IsForked => ParentSessionId is not null;

    /// <summary>
    /// Listed right under the session it was forked from: indented, an L-shaped arrow leading to it from that row.
    /// </summary>
    [ObservableProperty]
    public partial bool IsNested { get; set; }

    /// <summary>The row shows <see cref="ProjectName"/> on a second line (the Alive list's "Show project").</summary>
    [ObservableProperty]
    public partial bool ShowProject { get; set; }

    /// <summary>Its folder's project ("No folder" for a scratch one): set while <see cref="ShowProject"/> is on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectLine))]
    public partial string ProjectName { get; set; } = "";

    /// <summary>The second line: its project, and the worktree it works in ("Nomad.ai · feature-x").</summary>
    public string ProjectLine => WorktreeName is { } name ? $"{ProjectName} · {name}" : ProjectName;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Picked with Ctrl or Shift+click: its context menu acts on every picked row.</summary>
    [ObservableProperty]
    public partial bool IsPicked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial bool IsUnread { get; set; }

    /// <summary>The session has a running CLI process (the sidebar's Alive list).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AliveToggleText))]
    public partial bool IsAlive { get; set; }

    /// <summary>Started from the phone and still running there (through a Remote Control server).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    public partial bool IsPhone { get; set; }

    /// <summary>A Claude Code process outside this Nomad runs it: another Nomad window, or a terminal.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManage))]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    public partial bool IsElsewhere { get; set; }

    /// <summary>The other PC that runs it now (holds its hub lease), by name; null when none does.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOnOtherPc), nameof(RemoteHostToolTip), nameof(CanManage), nameof(ToolTipText))]
    public partial string? RemoteHost { get; set; }

    public bool IsOnOtherPc => RemoteHost is not null;

    public string RemoteHostToolTip => $"Running on {RemoteHost}";

    /// <summary>Its process is this Nomad's to start, end, archive or delete.</summary>
    public bool CanManage => !IsPhone && !IsElsewhere && !IsOnOtherPc;

    /// <summary>Archived from the sidebar: listed only with "Show archived" on, or when a search finds it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchiveToggleText))]
    public partial bool IsArchived { get; set; }

    /// <summary>Pinned: listed first in its list, its process never ended for being idle, never auto-archived.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinToggleText))]
    public partial bool IsPinned { get; set; }

    public string PinToggleText => IsPinned ? "Unpin" : "Pin";

    /// <summary>Being dragged to the pin zone: the row stays in place, faded.</summary>
    [ObservableProperty]
    public partial bool IsDragged { get; set; }

    /// <summary>
    /// Its process is being ended or started (Make idle / Make alive): the row dims and spins until it moves list.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSwitching { get; set; }

    /// <summary>Being archived or deleted: the row folds away before it leaves the list.</summary>
    [ObservableProperty]
    public partial bool IsLeaving { get; set; }

    /// <summary>Ctrl+1…9 opens it: its place among the rows the sidebar shows (0: none).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowShortcut))]
    public partial int ShortcutNumber { get; set; }

    /// <summary>Ctrl is held: the row shows its number.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowShortcut))]
    public partial bool ShortcutHint { get; set; }

    public bool ShowShortcut => ShortcutHint && ShortcutNumber > 0;

    public string AliveToggleText => IsAlive ? "Make idle" : "Make alive";

    public string ArchiveToggleText => IsArchived ? "Unarchive" : "Archive";

    /// <summary>Claude waits for an answer: a permission, or a question.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial bool IsWaiting { get; set; }

    /// <summary>Its subagents are at work (during a turn, or in the background after it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial bool HasRunningSubagents { get; set; }

    /// <summary>Its turn is over but background work of it runs (commands, agents, workflows): the waiting mark.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial bool IsAwaiting { get; set; }

    /// <summary>A workflow of it runs (in the background, maybe long after the turn): a spinner on the row's left.</summary>
    [ObservableProperty]
    public partial bool HasRunningWorkflows { get; set; }

    /// <summary>The mark on the right: asking first; a turn's work (with subagents, or not); waiting for background work; unread.</summary>
    public SessionMark Mark => IsWaiting ? SessionMark.Waiting
        : IsRunning ? HasRunningSubagents ? SessionMark.Subagents : SessionMark.Working
        : IsAwaiting ? SessionMark.Awaiting
        : HasRunningSubagents ? SessionMark.Subagents
        : IsUnread ? SessionMark.Unread
        : SessionMark.None;

    /// <summary>The branch its transcript last recorded (null: not a repository, or not known yet).</summary>
    public string? GitBranch { get; set; }

    /// <summary>The last GitHub pull request and issue URLs its transcript mentions.</summary>
    public string? PullRequestUrl { get; set; }

    public string? IssueUrl { get; set; }

    /// <summary>The GitHub pull request from its branch, if any: an icon on the row (click opens it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPullRequest))]
    [NotifyPropertyChangedFor(nameof(PullRequestToolTip))]
    [NotifyPropertyChangedFor(nameof(IsPrOpen))]
    [NotifyPropertyChangedFor(nameof(IsPrDraft))]
    [NotifyPropertyChangedFor(nameof(IsPrMerged))]
    [NotifyPropertyChangedFor(nameof(IsPrClosed))]
    public partial Nomad.Core.Git.PullRequestLink? PullRequest { get; set; }

    /// <summary>The GitHub issue it works on (closed by its pull request, or named in its branch or title).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIssue))]
    [NotifyPropertyChangedFor(nameof(IssueToolTip))]
    [NotifyPropertyChangedFor(nameof(IsIssueOpen))]
    [NotifyPropertyChangedFor(nameof(IsIssueDone))]
    [NotifyPropertyChangedFor(nameof(IsIssueNotPlanned))]
    public partial Nomad.Core.Git.IssueLink? Issue { get; set; }

    /// <summary>It ran in a worktree whose branch has been merged into its repository: a merged icon on the row's left.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreeMark))]
    public partial bool IsWorktreeMerged { get; set; }

    public bool HasPullRequest => PullRequest is not null;

    public bool HasIssue => Issue is not null;

    // The state picks the icon and its colour (GitHub's: green open, grey draft, purple merged or done, red closed).
    public bool IsPrOpen => PullRequest?.State == Nomad.Core.Git.PullRequestState.Open;

    public bool IsPrDraft => PullRequest?.State == Nomad.Core.Git.PullRequestState.Draft;

    public bool IsPrMerged => PullRequest?.State == Nomad.Core.Git.PullRequestState.Merged;

    public bool IsPrClosed => PullRequest?.State == Nomad.Core.Git.PullRequestState.Closed;

    public bool IsIssueOpen => Issue?.State == Nomad.Core.Git.IssueState.Open;

    public bool IsIssueDone => Issue?.State == Nomad.Core.Git.IssueState.Completed;

    public bool IsIssueNotPlanned => Issue?.State == Nomad.Core.Git.IssueState.NotPlanned;

    public string PullRequestToolTip => PullRequest is { } pr
        ? $"Pull request #{pr.Number} · {pr.State switch { Nomad.Core.Git.PullRequestState.Draft => "Draft", Nomad.Core.Git.PullRequestState.Merged => "Merged", Nomad.Core.Git.PullRequestState.Closed => "Closed", _ => "Open" }}\n{pr.Title}"
        : "";

    public string IssueToolTip => Issue is { } issue
        ? $"Issue #{issue.Number} · {issue.State switch { Nomad.Core.Git.IssueState.Completed => "Closed", Nomad.Core.Git.IssueState.NotPlanned => "Closed as not planned", _ => "Open" }}\n{issue.Title}"
        : "";

    /// <summary>"Moved to worktree x", on a line of its own, when it works in another checkout than the one it started in.</summary>
    private string MoveText => Nomad.Core.Git.GitInfo.WorktreeMoveNotice(WorkingDirectory, WorkFolder) is { } move ? move + "\n" : "";

    public string ToolTipText =>$"{WorkingDirectory ?? "No folder"}\n{MoveText}{Format.Relative(LastActivityUtc)}" + (IsClaudeCode ? "" : "\n" + BackendName) + (IsHubArchived ? "\nArchived in Nomad Hub" : "") + (IsOnOtherPc ? $"\nRunning on {RemoteHost}" : IsElsewhere ? "\nRunning in another Nomad window or a terminal" : "");
}

/// <summary>A group heading in the sidebar's Alive or Idle list ("Today", a folder, "Archived"): a click folds its rows away.</summary>
public sealed partial class SessionGroupHeader(string key, string title) : ObservableObject
{
    /// <summary>"Date:Today", "Folder:Nomad.ai", "Archived": how its collapsed state is remembered.</summary>
    public string Key { get; } = key;

    public string Title { get; } = title;

    [ObservableProperty]
    public partial bool IsCollapsed { get; set; }

    /// <summary>How many sessions it holds: shown while it is collapsed.</summary>
    [ObservableProperty]
    public partial int Count { get; set; }

    /// <summary>
    /// An Alive folder or agent group: its + opens the new-session page on <see cref="Folder"/> or <see cref="Backend"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool CanStartNew { get; set; }

    /// <summary>The group's folder (pinned, or its newest session's), or null for "No folder".</summary>
    public string? Folder { get; set; }

    /// <summary>
    /// The group's agent backend (AgentBackends id), or null when not grouped by agent.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackend), nameof(NewSessionToolTip))]
    public partial string? Backend { get; set; }

    /// <summary>
    /// An agent group: its heading shows the logo.
    /// </summary>
    public bool HasBackend => Backend is not null;

    /// <summary>
    /// The + button's tooltip.
    /// </summary>
    public string NewSessionToolTip => Backend is not null ? $"New {Title} session" : $"New session in {Title}";

    /// <summary>A folder group (not "No folder"): its menu pins the folder to the Alive list, or unpins it.</summary>
    public bool CanPin { get; set; }

    /// <summary>Pinned to the Alive list: listed there even with no alive session.</summary>
    [ObservableProperty]
    public partial bool IsFolderPinned { get; set; }
}

/// <summary>
/// A filter chip in the sidebar's agent filter bar ("All", or one agent).
/// </summary>
public sealed partial class AgentFilterOption(string? id, string name) : ObservableObject
{
    /// <summary>
    /// The agent backend id (Nomad.Core.Agents.AgentBackends), or null for "All".
    /// </summary>
    public string? Id { get; } = id;

    /// <summary>
    /// The agent's name.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// The chip that clears the filter.
    /// </summary>
    public bool IsAll => Id is null;

    /// <summary>
    /// An agent's chip: its logo and count.
    /// </summary>
    public bool HasLogo => Id is not null;

    /// <summary>
    /// The active filter.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// How many listed sessions run on it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTipText))]
    public partial int Count { get; set; }

    /// <summary>
    /// The name and count, on hover.
    /// </summary>
    public string ToolTipText => Id is null ? $"All agents ({Count})" : $"{Name} ({Count})";
}
