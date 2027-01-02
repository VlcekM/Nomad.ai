# Changelog

Released with tags `v<version>` by `.github/workflows/release.yml`, which needs a non-empty `## v<version>` section here.
Newest first: the newest heading is also the version of local builds (`Directory.Build.props`).

## v5.2.6

- Rich desktop replies now support signed diverging bar charts (`chart`), stacked proportion bars (`stack`), interactive line/area trend charts (`line`), paired before/after comparisons with automatic delta badges (`compare`), KPI metric strips (`stats`), and status checklists (`checks`).
- Standard Markdown replies now render GitHub-style callouts (`[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]`, `[!CAUTION]`), full-width styled `diff` code blocks, animated collapsible `<details><summary>` cards, inline hex color swatches, and `<kbd>` keyboard shortcut pills.

## v5.2.5

- Nomad Hub now compresses blobs at rest, sweeps deleted sessions and previous versions after an hour, compresses nightly backups, and skips Antigravity `scratch/` and `.system_generated/` brain files.
- Hub sync now auto-syncs active sessions only: archiving uploads and offloads local files to the hub, leaving an **Archived in Nomad Hub** preview under Archived, and unarchiving or making a session Alive downloads it on demand.
- Antigravity `ask_question` prompts now render as interactive question cards.

## v5.2.4

- **Keep charts narrow** now applies to all card-based rich visuals (flows, branches, exchanges, cards, and lists), not just bar charts.

## v5.2.3

- Rich response highlights under the header now use a greener default shade (`ReplyHighlightBrush`) and support multiple inline colors with `[color:text]`, for example `[red:17.0] to [green:7.0 ms]`.
- Rich response charts now cap at Narrow width (760 px) while staying left-aligned even in wider transcripts, controlled by **Keep charts narrow** in Settings → Appearance → Layout.
- Group and filter sidebar sessions by agent in the Alive and Idle lists.
- Pull requests & issues: filter unassigned bugs by GitHub issue type instead of label.

## v5.2.2

- Agents (Codex, Antigravity, and Claude Code) can now spawn new Nomad-managed chats on any backend via the `start_chat` MCP tool, so spawned chats appear live in the sidebar and can be messaged with `send_to_chat`.
- Sidebar chat additions, reorders, and moves between Alive and Idle now animate smoothly.

## v5.2.1

- Turn on **Require explicit effort** in Settings → Agents to hide Default and choose a reasoning level before sending. Nomad remembers your choice for each model.
- When a model reports its default effort, the desktop app labels it in the chooser and marks it on the slider.

## v5.2.0

- Desktop replies can now include cards, illustrated headings, lists, bar charts, flow diagrams and PNGs. Rich responses are on by default and can be turned off in Settings → Appearance.
- Chat is now the only desktop layout. Light mode, system colors and saved themes remain available under Appearance → Color palette → Custom.
- Desktop switches now follow the light or dark theme. Images no longer have an extra border, and diagrams fit the reply column.
- Choose a default model for each agent directly from the model menu.
- Antigravity shows background command task IDs sooner and lets you stop those commands on Windows.

## v5.1.3

- Desktop replies now fade in gradually as they stream, keeping text in place and smoothing out bursts of words and code.

## v5.1.2

- Desktop: fixed idling a chat freezing the app when Hub sync is enabled. Lease release, sync operations, and chat sync status lookups now run off the UI thread, and single-session pushes look up only that chat instead of scanning every local session on disk.

## v5.1.1

- Desktop: Antigravity model menus, chips, and effort levels now follow all models advertised by the CLI (including Gemini Helium, Orchestrator, and Claude models) instead of filtering a fixed list, and Nomad probes `agy models` in the background at startup.
- Desktop: Codex models are now probed at startup even when another agent is selected, and both Antigravity and Codex catalogs are remembered across restarts for desktop and mobile.

## v5.1.0

- Desktop: play animated GIFs and WebPs in chat messages, Markdown replies, and the image viewer.
- Desktop: status-row Claude model chips automatically follow the newest plain model of each family reported by the CLI, and Nomad probes Claude Code for available models in the background at startup.
- Desktop: fixed background-started chats (suggested side tasks and phone chats) occasionally showing the new-session page over their transcript before reloading.

## v5.0.2

- Desktop: removed the built-in file editor and Files view to simplify the app and keep builds lean (built-in Markdown and plain-text previews for chat attachments remain, with their toggle now under Settings › General).
- Desktop: moved Default agent selection out of Settings and into the model picker below the prompt bar, beside Mode.
- Desktop: capped Chat header titles at half the header width so long titles leave room in the title bar.
- Desktop: restored the blue finished dot for unread chats in the Chat sidebar.

## v5.0.0

- Try the optional Chat layout in Settings → Appearance. It brings a wider prompt bar, a compact header with repository and branch details, and a single row of model and effort controls. Classic remains the default.
- Star models for each harness to keep them in your preferred order. Chat also offers darker backgrounds, colorful sidebar icons, and separate colors for the accent and activity indicator.
- Select multiple issues from one repository in Pull requests & issues and start a single session. Choose the harness and orchestrator, request an execution model and worker limit, and save instructions for one project or all projects. The harness handles delegation.
- Click issue rows or drag across checkboxes to select or clear a group. Use New issue session to preview and work on the oldest or newest unassigned bugs, up to a limit you choose.
- Desktop now renders Markdown in sent prompts, keeps the caret aligned around code fences, and collapses messages from other chats. Clicking outside the Chat prompt releases focus without clearing the draft.
- The Windows tray menu now includes Check for Updates. Chat renames also work more reliably across desktop, the daemon, and agent backends.
- Mobile restores grouped chats, agent logos, and background status. Markdown lists continue on Enter, and empty or clipped code blocks no longer crash the renderer.
- Nomad Hub retries temporary startup failures and handles database locks during activity updates.

## v4.5.0

- Desktop: Nomad now leaves its install folder as its working directory on startup, so apps opened from Nomad (like Photos or a browser) no longer lock the folder and block self-updates.
- Desktop: stopped an automatic restart loop when applying an update fails, leaving the manual "Restart to update" button available to retry.
- Desktop: clicking a notification or launching Nomad while it is already running now hands off to the existing window before Velopack checks for pending updates, preventing active turns from being killed mid-run.

## v4.4.1

- Desktop: fixed a crash after previewing a transcript image and then scrolling away or switching chats (the closed preview kept measuring the disposed image bitmap). Closing the image preview now releases its image after fading out, and switching chats closes any open image preview.

## v4.4.0

- Hub sync uses less data on the road. Updated desktops and hubs compress transfers and download just the new part of a growing transcript. If the reconstructed file fails verification, Nomad downloads the full copy.
- Nomad prepares sessions while earlier uploads are in flight, prioritizes pinned and recent chats, and avoids a full local scan on every hub notification.
- Settings › Hub shows an animated spinner alongside sync progress.
- Self-hosting? Update the hub and desktop for the bandwidth savings. Older hubs still work.

## v4.3.1

- Desktop and Android now show the Claude logo for Claude Code, the ChatGPT logo for Codex and the Antigravity logo for Gemini.
- On desktop, choose **Default** under **Settings › Agents › New sessions › Default effort** to let the agent choose reasoning effort. Codex uses its configured effort or the model's default. Nomad now remembers Default for individual models, too.

## v4.3.0

- Desktop: a whip, as an easter egg (Settings › Appearance › Whip, off by default). It hangs beside the chat: drag it off its peg and swing it, and every crack tells the agent to work faster.
- Desktop: an image a tool returns with every result (a connector's logo) is shown once per turn, not under each result.
- Desktop: the transcript no longer moves as its images load: each takes its height from the image's header before it is loaded.
- Desktop: in Bypass permissions mode the prompts Claude Code still sends are allowed without asking, and so are the ones waiting when you switch to it.

## v4.2.0

- Desktop: Settings has a search field (Ctrl+F there) that shows the matching settings of every page, under their page and section.
- Desktop: saved prompts in the composer's + menu: save the composer's text under a name (optionally with the chat's agent and model, which loading it switches a new chat to), load, replace, delete, and share them by copy and paste or as a file.
- Desktop / Hub: a chat that changed on two PCs is no longer copied again and again while the other PC keeps working in it (completes the v4.1.4 fix).

## v4.1.4

- Desktop / Hub: a chat that changed on two PCs is kept as one "(from <PC>)" copy, no longer a new copy every sync round while the other PC's version can't take its place.

## v4.1.3

- Desktop / Hub: rows of chats another PC runs now show whether they're working, waiting for an answer, or waiting for background agents, commands or workflows, as rows of local chats do.

## v4.1.2

- Desktop / Hub: permission and question cards of a chat watched from another PC no longer vanish when its transcript reloads (which left a yellow dot with nothing to answer), and the PC running the chat now streams its open cards, so a watching PC closes cards answered while it missed events and shows ones it never got.
- Desktop: a chat whose first prompt is very large (a pasted screenshot, say) no longer shows "No folder" in the sidebar, and folders the CLI records in Git Bash form (`/r/…`) are read as Windows paths.

## v4.1.1

- Desktop / Hub: chats currently running on another PC now appear under Alive (with the monitor icon) and can't be accidentally idled, archived, or deleted from another PC.
- Desktop / Hub: the "This chat's folder isn't on this PC" banner is now hidden while watching a live relayed session from another PC, and "Choose folder…" / hub sync folder mapping now updates already-open and relayed chats.
- Daemon / Hub: brand-new chats started in daemon mode now take a hub lease as soon as their session id is assigned (and release it on exit), and daemon sync now records mapped local folders for pulled chats.

## v4.1.0

- Nomad Mobile: the main chat list is now a single flat list ordered by latest activity at the top (no PC grouping) and no longer shows the agent logo on each row.
- Nomad Mobile / Daemon: starting a new Claude Code chat (or changing its model) from the phone now includes all built-in Claude models, including Fable 5.2.
- Desktop / Daemon: live daemon sessions, mobile turns, chat titles, and sent file attachments now stay in sync with the open desktop window.

## v4.0.2

- Desktop: a chat synced from another PC whose folder doesn't exist here (other drive letters or paths, say) now opens instead of failing to read (Antigravity chats failed with "The directory name is invalid"), and a card above the composer offers "Choose folder…": picking this PC's copy of the project moves every chat from that folder there, and tells Nomad Hub so chats synced later land there too.

## v4.0.1

- Desktop: a running chat now always shows under Alive, even if it was archived (for example by another PC through Nomad Hub). If another PC archives a chat that this PC is running, this PC un-archives it.

## v4.0.0

- Desktop (Windows): live chats, chat bridges, and Nomad Hub sync, relay, and phone hosting now run in a background Nomad.Daemon process, so closing, restarting, or updating Nomad.ai keeps active turns running and phones connected. On by default (Settings › General › Window › Background daemon); "Quit Nomad and stop all chats" in the app and tray menus stops everything.
- Desktop (Windows): updates can restart into the new version right away, even mid-turn.

## v3.4.0

- Desktop: new setting (Settings › Files › Chat files, on by default) to disable opening files and file links from chat inside Nomad so they open in their default app instead.

## v3.3.2

- Antigravity: inline thinking now follows the Show thinking switch in the + menu (off by default, like Claude Code) instead of always being expanded.

## v3.3.1

- Antigravity: thinking is now shown inline in the chat as narration (like OpenCode) instead of folding away behind tool calls.

## v3.3.0

- Desktop: new setting (Settings › General › Pull requests & issues) to customize the prompt sent when clicking Fix on an issue, with `{url}`, `{number}`, and `{title}` placeholders.

## v3.2.9

- Desktop: double-clicking inline code in a message selects the whole code span, not just one word.
- Desktop: opening or folding a long group in the sidebar (such as Archived) is instant, as only the rows in view are built.

## v3.2.8

- Desktop and Nomad Mobile: open images, Markdown, plain text, and source files sent in chat in the built-in viewer.
- Desktop: Claude Code Monitor calls appear as waiting background tasks until the monitor ends.
- Android: app update downloads continue when you switch apps or the screen goes to sleep.

## v3.2.7

- Desktop: new setting (Settings › General, off by default) to compact at the end of a turn instead of mid-turn, for Claude Code, Codex and Antigravity, once the context reaches a size you set per agent.
- Antigravity: the status ring now shows how full a Gemini chat's context is.

## v3.2.6

- Desktop: new Show thinking switch in the chat menu (off by default) writes Claude's thinking out where it happens, as Claude Code's terminal does, instead of folding it into the activity lines; Nomad Mobile follows it.
- Antigravity: what your hooks added to a prompt now shows folded under it, also in reopened chats.

## v3.2.5

- Nomad Hub: chats now sync in bulk, many to a request each way, instead of one by one, so syncing many chats is much faster (needs the updated hub; an older hub still syncs one by one).

## v3.2.4

- Desktop: sharpened the app icon (pixel-snapped horizontal edges, clean doorway cutout, wider tent gap below 48 px) and published all icon sizes to X11 `_NET_WM_ICON` on Linux.

## v3.2.3

- Desktop: new setting (Settings › Agents) to make Ctrl+Enter and Ctrl+click on Send queue a message while the agent works, instead of stopping it and sending at once.

## v3.2.2

- Desktop: faster window resize layout by budgeting offscreen transcript re-wrapping, debouncing background height measurement during active resize, and caching inline-code pill layout.
- Linux: floating windows now have rounded corners and a subtle border when not maximized.

## v3.2.1

- Nomad Mobile: improved scrolling performance in both the transcript and the chats list by virtualizing rows, removing offscreen layer masks on chat rows, and optimizing Markdown text rendering.

## v3.2.0

- Prompts and replies now show the time they were sent (14:32, yesterday 14:32), always visible, on the PC and in Nomad Mobile.
- Cards for chats Claude suggests now appear below the turn's reply instead of in the middle of the turn.
- Files dropped from Linux file managers now attach to the message (Avalonia 12.2).
- On Plasma Wayland, opening a link now brings the browser to the front.
- Nomad Mobile: a long question card now scrolls inside itself, so the chat above it can still be scrolled.
- Nomad Mobile: each PC's chats are split into Alive and Idle as on the desktop, and a chat whose process has ended shows under Idle.

## v3.1.1

- Fixed the side panel's cards (running commands, subagents and the others) staying hidden for the rest of the session after the window had been in the tray or minimized.

## v3.1.0

- Added one-time enrollment links through Nomad Hub (`/enroll/{token}`) with QR codes and manual fallback, a Hub storage breakdown chart and live sync progress in **Settings > Hub**, a per-chat sync status icon in the chat title bar, and a syncing spinner in the sidebar.
- Added mid-turn steering for Codex and Antigravity chats (including from a watching PC over Nomad Hub).
- Added desktop agent tools for Antigravity and Codex (screenshots, permission-gated desktop commands, sending files, and notifications).
- Added `/compact` support for Codex chats.
- Nomad Mobile now renders files and images sent by a chat, optimizes transcript and streaming Markdown rendering, and fixes duplicate draft attachments and empty sent image bubbles.

## v3.0.0

- Added Nomad Mobile for Android 10 and later. Pair from **Settings → Hub → Add phone**, then follow live chats, send prompts and attachments, answer permission and question cards, and start chats on connected PCs. The Android app is available to build from source. A signed APK requires the repository's Android signing secrets.
- Fixed Windows file links in Codex replies, including links with a leading slash before the drive letter. Chat file links now jump to the requested line in the Files view.
- Reduced startup and transcript memory use and fixed UI freezes in long chats.
- Fixed stale waiting indicators and improved single-instance handling on Linux.

## v2.8.7

- The OpenCode cost card works with OpenCode v2 instead of failing with "Couldn't read OpenCode's costs".

## v2.8.6

- Connect to OpenCode v2 for provider sign-in, chats, tool approvals, and session history. On Linux, Nomad can also find OpenCode installed through NVM.
- Send a message from another chat into a running Claude Code turn. Claude can answer in the transcript while long-running commands continue in the background.
- Keep task notification hook context off user messages.
- Share open chats with phone viewers through Nomad Hub so they can read conversations and answer prompts.

## v2.8.5

- Chat names stay in sync with renames made outside Nomad: a `/rename` in Claude Code or the Claude app, or a rename in Antigravity, now shows up in Nomad, and renaming a Gemini chat in Nomad also renames it in Antigravity.
- A long chat now reopens in the folder it was started in, not in the last folder its shell moved to.

## v2.8.4

- Added **Remember window size and position** under **Settings > General > Window**. It's on by default and also restores the maximized state.

## v2.8.3

- Local file links in chat now show a hand cursor and open on Linux. Markdown links can jump to a specific line in the Files view.

## v2.8.2

- Streamed replies no longer stay invisible on Linux until you switch to another window and back.

## v2.8.1

- On Linux, Nomad uses its own title bar by default. Drag any edge or corner to resize the window.
- Start multiple worktrees in the same second, including from different rows on the pull requests and issues page.
- Starting a Fix session with automatic issue assignment keeps the pull requests and issues page in place. Assignees update on the next scheduled or manual refresh.

## v2.8.0

- Sort pull requests and issues by last update or by number in either direction. Nomad remembers the selected order.
- See comment counts and assignee avatars on pull request and issue rows.
- Enable **Assign issues to me when I click Fix** under **Settings > General** to add your GitHub account to the assignees when Fix starts a session.
- Fixed Claude Desktop font loading when the installed app has both a packaged archive and a stub folder.

## v2.7.0

- Added a setting to turn off new-chat suggestions globally or for chosen folders, refreshing resumed chats' saved prompts when Nomad's appended instructions change.
- Enabled automatic updates for Linux AppImages.
- Reconciled Antigravity background tasks and subagents from the session's live transcript so "Waiting for ..." banners clear reliably when commands, timers, or subagents finish or are terminated.
- Fixed Antigravity `InUse` lock detection on Linux for Nomad Hub sync.

## v2.6.0

- Added browser-based subscription sign-in, live account status, and sign-out for all four coding agents (**Claude Code**, **Codex**, **Antigravity**, and **OpenCode**) under **Settings > Agents**, along with a configurable path for Antigravity.
- Made **Settings > Agents > New sessions** multi-agent with a **Default agent** picker, per-agent **Default model**, and agent-neutral **Default effort**, **Default permission mode**, and prompt suggestion settings.
- Removed the unused **Display name** setting from **Settings > General**.
- Show pull request and issue sidebar icons for chats started from **Pull requests & issues**.
- Fixed pasting and copying clipboard images on Linux.

## v2.5.1

- Added a separate **Usage bars** color swatch (`UsageBar`) in custom themes (under **Settings > Appearance > Colors**), defaulting to the theme's **Accent** color and driving both the usage bar fill and its pace indicator.

## v2.5.0

- Mid-turn prompts in Claude Code now steer the running turn directly (as in the terminal), tick once taken in, and relay to watching PCs over Nomad Hub.
- Antigravity chats now sync through Nomad Hub as SQLite snapshots, keeping open chats untouched and setting aside conflicts edited on two PCs.
- Added a setting for the idle session timeout so quiet sessions can keep their process alive longer (or stay awake).
- Fixed Antigravity "Waiting for ..." banners staying stuck after background commands, timers, or subagents finish or are terminated.
- Linux now discovers **Anthropic Sans** and **Anthropic Mono** (and the working mark) from a locally installed Claude Desktop app.
- Hub action failures now report the actual reason instead of NativeAOT resource keys such as `OperationCanceled`.

## v2.4.1

- Codex chats now refresh when their own folder system prompt file changes, instead of when the Claude Code file does.

## v2.4.0

- Messages sent from another chat (`send_to_chat` or Claude Code's `SendMessage`) now appear as left-aligned accent-colored cards headed with the sending chat's name and agent instead of looking like user messages.
- Images in replies and thumbnails now have a right-click menu with **Copy** and **Save image as...** (saving the original file), and the image preview adds a **Save** button, `Ctrl+S`, and the same right-click menu.
- Added a **Show hook context** toggle in the composer menu (off by default) to display context added by `UserPromptSubmit` hooks folded under **Added by hooks** beneath each prompt.
- Editing or replacing a folder's system prompt file now automatically refreshes running Claude Code and Codex chats on their next message (restarting on the same conversation when no background work is running and dropping stale saved snapshots).
- Renaming a running Claude Code chat now updates the live process via `rename_session` so subsequent turns keep the new name.

## v2.3.0

- Chats can now list and message each other: Claude Code and Antigravity chats get `list_chats` and `send_to_chat`. A message waits in the target chat's queue until its turn ends, names the sender so it can be answered, and a chat may send at most ten per five minutes.
- Codex now has its own per-folder system prompt file in **Settings > Agents > System prompts by folder**: each folder lists a Claude Code line and a Codex line, each with **Choose…** and **Clear**, and a cleared agent keeps its own prompt instead of a parent folder's file. Older settings keep Codex on the shared files until one is changed.

## v2.2.0

- Added per-folder system prompt files for Claude Code (`--system-prompt-file`) and Codex (thread base instructions) in **Settings > Agents**, replacing the agent's default system prompt for sessions in that folder and its subfolders while keeping Nomad's instructions appended.
- Added the MIT `LICENSE` to the repository.

## v2.1.5

- Sessions started from **Pull requests & issues** now show short sidebar titles such as `Merge PR #42`, `Review PR #39`, and `Fix Issue #40`.

## v2.1.4

- Fixed stale **Running commands** entries in Claude Code when long-running foreground `Bash` commands emitted `task_started` with `is_backgrounded: false`.
- Restored the theme accent border around the prompt bar with a softer highlight (`ComposerFocusBrush`) and centered the Send and `+` buttons vertically inside the composer.
- Hidden **Gemini 4 Carbon** from Antigravity model menus and chips unless advertised by the signed-in account's subscription.

## v2.1.3

- Highlight the prompt bar frame with primary white (`TextPrimaryBrush`) instead of the theme accent when focused or dragging files.
- Softened inline code pill text to muted sage (`#84B8A3` dark, `#2A6950` light) so inline code is easier on the eyes.
- Clicking `file:///` and relative Markdown file links in chat now opens them in the Files view (at `#L` line targets) when enabled, or via the OS handler / Explorer fallback when Files view is turned off.

## v2.1.2

- Show what Antigravity is waiting on after a turn ends (backgrounded shell commands and non-daemon timers) in the chat waiting row, sidebar status indicator, and side panel.
- Normalized Antigravity shell calls (`run_command`) to the shared command format so transcript groups summarize them as commands instead of generic tools.
- Stopped quick foreground commands from spamming the side panel's **Finished commands** list and debounced **Running commands** so brief commands don't flicker the card.

## v2.1.1

- Softened inline code pill font weight to SemiLight so monospace code spans read lighter and more balanced against surrounding text.

## v2.1.0

- Added native Linux (`linux-x64`) AppImage builds with self-updates alongside the Windows releases, with cross-platform file manager, terminal, trash, Roslyn LSP, and SkiaSharp Linux native asset support.
- Upgraded all projects, tests, Nomad Hub, and release workflows to .NET 11.

## v2.0.0

- Minimalist visual overhaul with a darker pure-neutral dark palette (`#0B0B0C` sidebar, `#0F0F10` canvas, `#151516` borderless cards) and `#009868` emerald as the default Nomad theme accent.
- Removed the extra built-in preset themes so only the default Nomad theme is built in (custom JSON themes continue to work).
- Redesigned the new-session dashboard on a centered 3-column grid: borderless usage strip with hover-only configuration, top 3 projects with recent commits, and remaining projects as compact two-row tiles with smooth fade-in accent outlines on selection.
- Removed the sidebar's bottom account footer and moved the Settings button to the top right of the sidebar header.
- Refined the composer focus ring, title bar, user bubbles, side panel cards, and compact command history rows.
- The **Pull requests & issues** page now checks only the top 3 projects.

## v1.42.1

- Suggested-chat cards now truncate long prompt tooltips to the first ~280 characters instead of filling the screen.
- Replaced the fork icon with the standard Lucide `git-fork` design to match the rest of the git icons.

## v1.42.0

- Antigravity turns no longer block the composer while running: Enter queues a follow-up and Ctrl+Enter interrupts and sends it
  right away.
- Antigravity now suggests short follow-up prompts in the composer after a turn finishes, matching Claude Code's ghost-text
  suggestions.
- The **Finished commands** card in the side panel now has a trashcan button in its header to clear command history.

## v1.41.1

- Antigravity subagents keep running in the side panel, with their timers, until the main agent reports them finished. Its
  messages after the turn ends, one as each subagent finishes, now appear in the chat.
- Opening an idle Antigravity chat and sending a message no longer shows "Antigravity is not running" first.
- The new-session page starts in the default mode from the settings again after switching agents, Antigravity included.

## v1.41.0

- Antigravity's effort slider sets the model's thinking level. The **Mode** menu now offers **Accept edits**, **Auto**,
  **Plan**, and **Bypass permissions** alongside **Manual**.
- The side panel shows running shell commands reported by Antigravity, Codex, and OpenCode.
- Codex subagent cards track the child agent's reported status. Antigravity subagent launches appear in **Subagent history**
  with their role and prompt. Antigravity's ACP interface reports the launch but may omit the child's completion status.

## v1.40.0

- Choose Antigravity as the agent for a new chat to use your Antigravity CLI sign-in. Gemini 4 Neon is the default,
  with Gemini 4 Hydrogen and Carbon available according to your account's model access. Saved chats can be reopened and resumed.
- Open **Usage cards** above recent projects to pick and order your three cards. Antigravity is on the right by default
  and shows live Gemini weekly and five-hour limits. OpenCode cost is available in the dialog.
- Claude replies have a **Fork** button next to **Copy**. Claude can also suggest a separate chat when a later prompt
  asks for an unrelated task.

## v1.39.0

- Claude can suggest a side task for a chat of its own (a bug it noticed along the way, a follow-up) instead of doing
  it in the current one: a card in the transcript, whose Start chat starts it at once in the background, on the same
  model and mode. The card then opens that chat.
- A chat started that way is a fork: the sidebar lists it right under its parent, indented on a small connector, with
  no project line. Unfork, in its right-click menu, makes it a standalone session.

## v1.38.4

- On the Pull requests & issues page, Fix, Review and Merge start in the project's own folder; Ctrl+click starts them
  in a new worktree instead (the header says so, and the buttons turn blue while Ctrl is held).

## v1.38.3

- Ctrl+M opens the Pull requests & issues page, as Ctrl+N opens a new session. In the Files view's code, Ctrl+M still
  starts its folding shortcut.

## v1.38.2

- Subagents a skill starts, such as /code-review's, show as done once they finish, instead of "Waiting for an agent"
  for good.

## v1.38.1

- On the Pull requests & issues page, Fix, Review and Merge give way to the session they started (its title and
  status, a click opens it), so one click starts one session.
- Making several sessions idle (or alive) at once does them all together, each row dimmed with a spinner until it
  moves, instead of one by one with nothing showing.

## v1.38.0

- A Pull requests & issues page (in the sidebar under New, and on the new-session page) lists the open pull requests
  and issues of your projects, a card per repository. Fix starts a session on an issue in the project's folder; Review
  and Merge start one on a pull request in a new worktree. They run in the background, on the model picked at the top,
  while the page stays open, and a chip on the row opens the session. Pin a repository to keep it at the top.
- Settings are split into General, Appearance, Files, Agents and Remote Control pages, each in titled sections.
- The Appearance settings no longer freeze while their colour boxes are shown.

## v1.37.5

- Projects no longer all show "Not a git repository" when Git was installed (or added to PATH) after you signed in to
  Windows: Nomad finds git and gh on the saved PATH and in their default install folders, and the chats it starts get
  the up-to-date PATH too.

## v1.37.4

- A subagent Claude wakes again with a message shows as running again, in the side panel and under the chat, instead
  of staying hidden while it works.

## v1.37.3

- Rewinding a chat to its first prompt and sending again no longer leaves its old session as a twin row in the
  sidebar; the abandoned one is archived.

## v1.37.2

- Web addresses in your own messages are blue, clickable links, as in Claude's replies.
- Pull request and issue icons in the sidebar recheck every minute, so one merged or closed elsewhere updates soon.

## v1.37.1

- The sidebar no longer shows a chat twice (seen once after a pin came from another PC). Should it happen again, the
  details go to `%APPDATA%\Nomad\anomalies.log` to track it down.

## v1.37.0

- Nomad Hub: a chat another PC runs now has a monitor mark in the sidebar; hovering it names that PC.
- A chat's spinner no longer drops out while Claude works on a turn it began by itself (after a background agent or
  command finished).

## v1.36.1

- A Codex or OpenCode session no longer goes missing from the Alive list when it starts: it keeps running and
  now shows there, with its agent's logo.

## v1.36.0

- Fable 5.2 is the first model chip (Ctrl+Shift+1). The model menu's Other models lists the rest of what Claude Code
  offers (Fable 5.1, Fable 5, Opus 5 and 4.x, Sonnet 5 and 4.6, Haiku 4.5), by family, the newest first; a model picked
  there gets a chip of its own after the four.

## v1.35.0

- The side panel lists running subagents and background commands apart from finished ones: Finished subagents and
  Finished background tasks are cards of their own, the latest to end first, and each can be turned off in Cards.

## v1.34.0

- The side panel's running subagents and background commands have a Stop button; a stopped one shows a grey mark and
  "Stopped" rather than a failure, and the transcript notes it was stopped.
- Subagent, workflow and background task rows use smaller text.

## v1.33.1

- Nomad Hub: a chat continued on this PC after it last ran on another one says so, naming that PC, since anything left
  uncommitted there isn't in this folder.

## v1.33.0

- Settings → General → Files view turns off a chat's Files view: no Chat / Files switch, folder tree or code editor,
  and the Files key and links from chat into code do nothing.

## v1.32.1

- A background agent that finishes is noted as `Agent "…" finished` instead of its whole report in grey, unformatted
  text; the report is on the agent's card.

## v1.32.0

- A chat that moves into a worktree (EnterWorktree, or a `cd`) shows it: the title bar follows its branch and worktree,
  and the transcript notes "Moved to worktree …" where it happened, live and when reopened.
- Session rows follow it too: a worktree icon (the merged one once its branch is merged), the worktree's name on the
  project line, and the move in the tooltip.

## v1.31.0

- Middle-click autoscroll goes sideways in a wide table or code block in the chat too, while the chat scrolls up and down.

## v1.30.0

- The context counter follows the turn live, after each model call, on Claude Code, OpenCode and Codex.
- It drops after a compaction too: `/compact` and auto-compaction show the compacted size (an estimate on OpenCode,
  which doesn't report it) instead of the size before.
- Sending a prompt no longer freezes the window for a second: the CLI, usage servers and Remote Control start off the
  UI thread, and git runs three at a time.
- Lighter background work: the scan for sessions running elsewhere allocates a tenth of what it did, and render frames
  and the title row's layout allocate less.

## v1.29.0

- Smooth at the display's rate: spinners, the streamed-text fade, the editor's flash and fold hover, and the slider and
  colour glides redraw on render frames instead of 16 ms timers, which capped them at ~45 fps.
- Chat scrolling no longer stalls: a layout pass builds the rows in view and the rest within 4 ms per frame, and rows
  leaving the view keep their containers for a quick return.
- Waiting on background work has its own loader in the sidebar and a shimmering "Waiting for…" row in the chat.
- Quick Info: names are links to their declarations, and the card stays while the pointer moves onto it.
- Chat: a name in inline code declared in the folder opens at its declaration in Files.
- Editor: structs, interfaces and enums in Visual Studio's greens; a click on the git margin peeks the change.
- Dev: `--dev-overlays` draws Avalonia's FPS counter and frame-time graphs.

## v1.28.0

- Code editor: reference counts over declarations, as Visual Studio's code lens ("7 references"); a click lists the
  references by file, each line with the name marked, and goes to the one clicked.
- A wide scroll bar that stays, with the changed lines marked beside its thumb: outlined while unsaved, filled once
  saved. Problems and find matches are marked on its other side.
- The mouse's back and forward buttons go back and forward between the files shown in the Files view.
- Quick Info in the UI's font, as Visual Studio's; a type's keywords blue, its namespace plain, a struct's name in
  its own green, with Visual Studio's struct icon.
- Doc comments in Visual Studio's darker green, and the code at whole pixels as Visual Studio draws it (10 pt is
  13 px), so its columns line up with Visual Studio's.

## v1.27.0

- Settings: an editor text size for the code editor and its diff view, in points (10 by default, as Visual Studio's).
- Middle-button autoscroll also scrolls sideways where the content is wider than the view (long lines in the code
  editor), and its marker sits right under the pointer.

## v1.26.1

- Sessions go idle after an hour without activity again: Remote Control, on by default, had kept every session alive.
- Sessions fetched from Nomad Hub keep their last activity time instead of showing as "just now".

## v1.26.0

- Code editor: signature help shows the declaration in the code's colors (keywords, types, the method's name), with
  namespaces left plain as in Visual Studio. Its documentation and Quick Info's are in smaller text, and both cards
  have a slight drop shadow.
- Completion opens after the space following a ',' where an enum goes, with that enum selected, and keeps the
  server's pick selected while its name is typed.
- Everything inside a comment is comment-green, the tags of `///` doc comments included.
- The property icon is a clean wrench.
- Open in Visual Studio opens Visual Studio, not SQL Server Management Studio when both are installed.

## v1.25.0

- Nomad Hub: a self-hosted server (container image `ghcr.io/vlcekm/nomad-hub`) that keeps several PCs' sessions in step.
  Settings › Hub connects a PC with a one-time token; Claude Code, Codex and OpenCode sessions then sync both
  ways, into each PC's own folder for the same repository, with archived and pinned.
- A session runs on one PC at a time, and the others watch it live through the hub: its turn streams in as it
  happens, and their prompts, answers and Stop go to the PC running it (Settings › Hub › Stream live sessions).
  With streaming off, a prompt from another PC asks the first to hand the session over once its turn is done.
  A copy changed on two PCs at once is kept as a new session, never merged.
- With a hub connected, the Claude and Codex usage cards count every PC's tokens this month.

## v1.24.0

- The usage cards appear above recent projects on the new-session screen. Settings → Appearance can hide them.
- Claude and Codex show monthly input and output tokens recorded in local conversation logs, including cached input.
  The three cards share a height, with token totals at the bottom of the Claude and Codex cards.
- OpenCode's new-session card shows its three most expensive models and reserves space for token details on hover,
  so the projects below stay in place.

## v1.23.0

- The new-session screen shows up to twelve recent projects in four columns and three rows. Below them,
  three usage cards show Claude's session, weekly and Fable quotas, Codex's session and weekly quotas,
  and OpenCode's monthly cost and model breakdown.
- Images in replies render as clickable previews instead of bracketed captions. Codex tool images stay
  visible outside folded activity, including when reopening a conversation. Local files, web images and
  embedded image data use the image viewer; missing images show an explanatory message.
- The title bar's Code / Files switch has text labels and moves only far enough to clear the title and Git status.
- Spaces work when renaming chats, and chats can include additional working folders.

## v1.22.0

- Claude can ask to move a conversation to another repository or working folder, showing its destination and reason
  with Move and Stay here. Moving keeps the conversation, loads the new folder's project instructions, updates the
  folder, branch and Files view, and remembers the destination when the session is reopened.
- Long chats keep a steady scrollbar as you scroll, hover and focus controls, instead of changing their estimated height.
- The Chat / Files switch stays clear of long session titles and the window controls.
- Picking an agent closes its dropdown.

## v1.21.0

- Codex joins Claude Code and OpenCode as an agent, on your ChatGPT plan or an API key: pick it in the agent chip.
  Its models and their reasoning efforts, the five modes (Manual, Accept edits, Auto, Plan, Bypass) mapped onto its
  sandbox and approvals, its commands and file edits as tool cards with diffs, approvals and questions as cards, its
  plan as a todo list. Its threads show in the sidebar and open with their history; rename, rewind and fork work.
- In Codex sessions the usage ring and card show the plan's 5-hour and weekly Codex limits, with pace and forecast,
  and See all opens chatgpt.com's usage page. A Codex path setting sits beside the OpenCode one.
- OpenCode's reasoning is written out in the chat as it streams, like a reply, instead of folded into a Thought line.

## v1.20.2

- OpenCode's cost card and popup show each model's tokens (in, out, thinking, cache read and write) under its row
  while the pointer is over it.
- A sidebar title too long for its row fades out at the edge again instead of being cut off; short titles beside the
  agent logo no longer fade their last letters.

## v1.20.1

- The agent's logo sits right after the session's name, muted, rather than at the row's far edge. With the project line
  shown, it sits right after the project instead, as before.

## v1.20.0

- OpenCode sessions have the effort slider: its stops are the model's own levels (its variants in OpenCode, e.g. Low to
  Max), after Default; models without any leave it out. Each model comes back at the effort last chosen with it.
- Star OpenCode models in the model menu to make them favorites: they come first in the list and become chips on the
  status row, and the first four get Ctrl+Shift+1…4 (and F1…F4 with that setting on), as Claude's models do.
- OpenCode sessions show what OpenCode spent this month in place of the plan limits: the total on the status row, and
  per model with a month-end forecast in its popup and the side panel. No key needed: it adds up the cost OpenCode
  records with each reply.

## v1.19.0

- Sessions can run on OpenCode as well as Claude Code: pick the agent with the new chip beside the model, before the
  first prompt. OpenCode's models are those of the providers it is connected to (OpenRouter, Anthropic, OpenCode Zen,
  …), searchable in the model menu; the modes ask before edits and commands as they do for Claude.
- OpenCode's own sessions are listed in the sidebar too, and open with their history, to continue, rename or delete.
- Each sidebar row shows its agent's logo (beside the project when that line shows); Settings › Claude Code › Main agent
  leaves it off the sessions of the agent you use most. OpenCode's path is set there as well.

## v1.18.0

- A Files view for each chat (Tab, or the Chat / Files switch in the title bar): the folder tree, and files opened in
  tabs as in Visual Studio. A click previews a file, a double-click keeps it; tabs can be pinned, closed with Ctrl+W or
  the middle button, and a file moved to a second group beside the first. Long files open and scroll at once.
- Workflows: each run shows as a live card in the chat, with its phases, every agent's state, model, tokens and
  result; a spinner on the session's sidebar row while one runs, and a Workflows list in the side panel with Stop.
- An Ultracode switch in the model menu (when your account has workflows) lets Claude start workflows unasked, and
  Settings › Claude Code sets how big they may get.
- The + menu runs a saved workflow (`.claude/workflows`, the project's or yours).
- Middle-click autoscroll is twice as fast.

## v1.17.2

- A click on an image in the chat opens it again (and on a sent file, an artifact card or a subagent line), instead of
  starting a text selection.

## v1.17.1

- F1 to F4 pick the model only on the new session screen (F2 renames a started one again), and the model chips'
  tooltips name them there.

## v1.17.0

- Ctrl+F finds text in the chat: every match is marked, Enter / Shift+Enter (or F3 / Shift+F3) step through them and
  scroll each into view, and Esc closes the bar.
- Bare web addresses in replies (`http://localhost:4321`, `www.example.com`) are links: blue, and opened on a click.
- F1 to F4 can switch the model, Fable to Haiku (off by default: Settings › Claude Code).

## v1.16.2

- An artifact Claude publishes shows as a card with a file icon, its name and description; a click opens it in the
  browser, and right-click copies the link or opens the local file.

## v1.16.1

- Text in a reply can be selected across paragraphs, list items and code blocks by dragging over them, as in a
  browser; copying it copies all of it, with a blank line between paragraphs.

## v1.16.0

- Alive's folder groups have a + that starts a new session in that folder. A folder can be pinned to Alive, from its
  heading's right-click menu or the list options, and shows there even with no session running.
- A compact model picker (Settings): the status row shows only the current model; the other models and the effort
  slider are in its menu.
- Unfolding Idle or Alive fades the rows in smoothly instead of showing them at once.

## v1.15.2

- A right-click in the prompt box opens Cut, Copy, Paste and Select all; Paste attaches images like Ctrl+V.
- The sidebar's working spinner is a little larger.

## v1.15.1

- The Claude app's fonts are found again with Claude 4.29 and later, which packs its web bundle into an archive.
- A session's sidebar row shows it working while a turn runs, also one Claude Code starts by itself (a queued prompt,
  a resumed session); the working mark is a spinning circle.
- Long chats stay quick to resize and scroll: only the part of the transcript in view is built.

## v1.15.0

- Color themes come down to 14 base colors; every other shade (hovers, chips, buttons, lines, secondary text) follows
  them, so a theme stays coherent while setting far fewer. Colors of older themes besides those 14 are no longer read.
- Clicking a color's swatch in the theme editor opens a picker with hue, shade and opacity.
- Built-in theme presets: Nomad Ocean, Forest, Violet, Rose and Amber (Nomad with other accents), and Nord, Solarized,
  Gruvbox, Catppuccin and Tokyo Night, each in dark and light. The theme picker shows each theme's colors as dots.
- The side panel's Subagents and Background tasks cards sit below Plan usage.

## v1.14.0

- Responses get a Copy button below them, fading in on hover; it copies the turn's final text as Markdown.
- A text selection can start in the gap above, below or between paragraphs, and takes the paragraph the drag heads into.
- Long commands Claude waits on no longer leave their command line as a notice in the transcript when they finish.

## v1.13.2

- "Send instantly" slides out of the send button as soon as Ctrl is pressed while Claude works, without a pause first.

## v1.13.1

- Plan usage no longer says it needs a claude.ai sign-in while Claude Code's token has merely expired: the last limits
  read stay up, marked stale, and the refresh button says the sign-in has expired until Claude Code renews it.

## v1.13.0

- The composer shows Markdown as it is typed: bold, italic, struck text, headings, quotes and links get their style
  and the syntax around them is dimmed; `code` turns into a pill and fenced code blocks get a panel in the code font.
- Lists in the composer: `- ` and `1. ` stand in from the left with a dot or number, Shift+Enter starts the next item
  (numbered on) and ends the list in an empty one, Tab and Shift+Tab nest items, Backspace after a marker drops it.
- Typing ``` at the start of a line opens a code block and closes it below, with the caret inside.
- Running subagents each get a pulsing line below the chat (model, latest thought, time) and a mark in the sidebar.
- Session rows fade their background without a white flash when the selection moves.
- Alive and Idle scroll together in one list, headings and all; the Alive list is no longer capped in height.
- The sidebar search has a × that clears it, shown while something is typed.
- Color themes (Settings › Appearance): duplicate a theme and change any of its colors, for the dark and the light
  mode, applied at once. Nomad stays the built-in default and can't be changed or deleted. Themes export to and
  import from JSON files.
- Light mode: darker text, with more contrast against the white and paper backgrounds; the sidebar is now the lighter
  of the two backgrounds.
- The accent is a copper of its own (#D2784B), a shade off the terracotta it was.

## v1.12.0

- Sessions can be pinned by dragging: a "Drop to pin" zone opens under New while a session is dragged (a pinned one
  is unpinned there).
- Files dragged over a session show a "Drop to attach" frame: images and files dropped anywhere on it are attached.

## v1.11.0

- Sessions can be pinned in the sidebar: they sit first under a Pinned heading, never end for being idle and are never
  auto-archived.
- Sidebar multi-select: Ctrl/Shift+click picks several sessions, and the row menu archives or deletes them all.
- Project cards can be removed from Recent projects (right-click); they come back with the next session there.
- Pinned project cards show a filled, brighter pin.
- The Alive list has its own options menu: group by, and a Show project switch for a second line with the project.
- Path links open on a plain click; Ctrl+click brings Explorer to the front. The title bar shows the project before the
  branch.
- Background task ends show as a notice in the transcript again.
- The session list is kept between runs, so the app starts faster; placeholder rows show while things load.
- Settings: bigger switches that glide, and the dialog and its pages fade in smoothly.
- The app icon's tent sits centred in its tile.
- Plan usage: "Couldn't refresh" gets a retry button that says why it still can't; reset times show only on hover,
  and the per-model weekly row (Fable) drops its reset and forecast.

## v1.10.0

- The branch chip also shows how many files have uncommitted changes; the branch, ↑N and changes are re-read every 5
  seconds.
- Reopened chats show their images again; emoji are drawn in color.
- Ctrl+T search opens at once, even with many sessions.
- Remote Control sessions started from Nomad.ai get their generated title on claude.ai instead of "Untitled session".
- A setting hides the usage ring.
- Holding Ctrl shows the sessions' Ctrl+number badges at once.
- The Idle heading shows a moon instead of a count and folds the list when clicked anywhere; idle titles are muted.
- Links react on their whole line; file links show a hand cursor.
- The thin "Side panel" strip on the right edge is gone (Ctrl+Shift+B and the pane icon still toggle the panel).
- A Background tasks card in the side panel lists background commands: what runs, for how long, how it ended.
- Sessions with a subagent or background command still at work no longer go idle after an hour; background subagents
  now show as finished when they end.

## v1.9.0

- The branch chip (and a started session's branch in the title bar) shows ↑N when the branch has commits not pushed
  yet.
- Clicking a notification opens its session, also when Nomad.ai is already running.
- Send instantly is on Ctrl: Ctrl+Enter or Ctrl+click sends at once while Claude works, and holding Ctrl slides the
  label into the send button.
- Alive sessions in a worktree go Idle once its branch is merged.
- Mode moved from the status row into the model menu, as a nested Mode menu.
- Git chips slide and fade into place; the Worktree toggle has a label and no white flash on hover.
- The Idle heading drops its New button; its list options fade in on hover.
- The account bar at the bottom left is slimmer, with more room around it.

## v1.8.0

- Ctrl+T searches sessions by title and conversation, with Alive / Idle / Archived chips to filter by; ages show up to
  30 days, then the date.
- Sidebar rows of sessions whose worktree branch has been merged show a white merged icon at the left.
- Sessions whose turn was cut short by Nomad.ai closing (a restart, an update, a crash) carry on by themselves at the
  next start, told "You were interrupted by an app restart. Continue".
- New app icon: a black tent on a white rounded square.
- Context menus look like the popup menus; the session row tooltip fits its text and the path no longer wraps.
- Pane icons fill while their pane is shown; the side panel's cards have a menu.
- Shift+Enter sends; Esc no longer stops a turn.
- Paths in inline code: Ctrl+click works on every line of a wrapped path and opens Explorer.

## v1.7.0

- Sidebar rows show the session's GitHub pull request and issue in their state's colours (open, draft, merged,
  closed; open, done, not planned), from its branch, the links it mentions or its title; a click opens them. Read
  with the `gh` CLI and your own sign-in.
- Title bar: click the title to rename the session in place; a started session's branch and worktree sit right of it.
  On a new session they stay under the composer, and glide between the two places.
- Rename boxes (title bar and sidebar) are plain text with a caret, no frame.
- The side panel can be resized from its left edge; both resize edges show a thin blue line on hover and while
  dragging. The right-edge strip says "Side panel" (sideways), hidden while it is open.
- The side panel stays closed on the New page and slides in once the session starts.
- Files Claude sends (SendUserFile) show in the transcript: images large, other files as chips that open on a click.
- Question card: rounded option highlights with some room around them, and a white Submit button.

## v1.6.0

- Light theme: Settings › Appearance › Theme (Dark, Light or System); it switches at once.
- Project cards: pin a project to the top (the pin on hover, or right-click); the cards are larger.
- Git chip next to the folder: the branch (on a new session, click to switch it) and a Worktree switch: a new
  session then starts in a new git worktree (`.claude\worktrees`) on its own branch, from the branch picked.
- Chat titles are generated as the Claude app does it: "Untitled session" until the title arrives, and a rename in
  the meantime wins.
- Notifications and a flashing taskbar button when a session finishes or needs an answer while Nomad.ai is in the
  background; each can be turned off (Settings › Window).
- Copy image: right-click a pasted or sent image, or the button (Ctrl+C) in the large view.
- The status-row ring shows the weekly plan limit, its tooltip when it resets; it is a little larger.
- Context counts the context in use, not every call of the turn added up.
- Subagents show their model and running time, with what they are doing beneath.
- The mouse's back and forward buttons go back and forward between sessions.
- Tooltips sit above their control and close as soon as the pointer leaves it.
- New sessions start in the default permission mode again.

## v1.5.0

- Side panel: the session's subagents with their duration and what they did last; a click opens a subagent's own
  conversation (Esc goes back). Background (async) agents run until their completion notice.
- Paths and URLs in `inline code`: a URL opens with a click, a path that exists with Ctrl+click (Explorer, with it
  selected); right-click either for Show in Explorer, Open and Copy.

- Sidebar: "Hours, then days" grouping (last 2, 8 and 24 hours, then each day); idle sessions show a sleeping moon,
  and long titles fade out instead of ending in "…".
- The transcript fades out under the title bar when scrolled.
- The side panel opens and closes from a strip on the window's right edge too; its text is a point larger.
- Composer image thumbnails have clean rounded corners.

## v1.4.1

- Rename a session: double-click its row, right-click › Rename, or F2 for the current one.

## v1.4.0

- New session: the latest projects as cards with their branch, changed files, last commits and last session; a click works there.
- What you typed on the New page stays while you open other sessions, and its text across restarts.
- Side panel (Ctrl+Shift+B or the title bar button): the folder's git state and commits, context, plan usage and MCP servers.
- Plan usage: smaller text; weekly bars show the even pace behind them and when the limit runs out at this week's rate.
  The last answer is shared between windows and shown, marked stale, when the endpoint refuses.
- Composer: attachments sit above a dashed rule with their names; click an image to see it large (← → step through).
- Queued prompts can be edited: the pencil, a double-click, or ↑ in an empty composer.
- Only one Nomad.ai runs: launching it again brings the open window forward.
- Middle-click autoscroll is 1.5× faster.

## v1.3.0

- Switching the model of a conversation with history asks first (its cache does not carry over); also for a typed
  `/model <name>`. Settings › Claude Code turns the question off.
- Slash command echoes (`<local-command-stdout>` and the like) no longer show as your prompts: their output is a muted line.
- Inline code is real text: a selection can start, end and copy inside it.
- The working row says what is happening ("Ping the loopback…", "Reading MainViewModel.cs"), in semibold.
- Ctrl+1…9 opens the sidebar's sessions top to bottom; hold Ctrl to see their numbers. Models moved to Ctrl+Shift+1…4.
- Middle-click autoscroll, as in a browser.
- Close to the tray (Settings › General › Window): closing hides Nomad.ai to the notification area.

## v1.2.0

- Prompt suggestions: after a turn, Claude Code's guess at your next prompt shows as grey text in the empty composer;
  Tab, → or a right-click puts it in, Esc dismisses it (Settings › Claude Code to turn it off).
- The CLI now runs with the SDK entrypoint (`sdk-cli`), which its prompt suggestions need.
- Dev flags: `--dev-log` writes the lines to and from the CLI, `--dev-cli-debug` the CLI's debug log.

## v1.1.1

- Sidebar: the Idle heading folds its list too (remembered between runs).

## v1.1.0

- Composer: attach any file or folder (+ menu, drop or paste); images stay images, other files go in as @-mentions and
  show as chips, also in the sent prompt. Image previews are larger and their remove button is no longer cut off.
- The working row shows the desktop app's own working mark, a different animation for thinking, reading, searching,
  running commands, writing and waiting for you (read from the installed Claude app; a pixel spinner without it).
- Sidebar: a row shows the working mark while Claude works, a yellow dot while it asks something, and a blue dot when
  it finished and you haven't looked yet. Group headings and the Alive heading fold their lists; Alive and Idle have
  count badges.
- Sessions untouched for 24 hours are archived on their own (Settings › General › Sessions; at least 1 hour, or off).
- Thinking between tool calls folds into the activity group as in the desktop app: only text ends a group.
- Background-task notifications show as a muted line instead of a prompt bubble.

## v1.0.0

- The executable is now `Nomad.ai.exe`: Discord's game list has a `nomad.exe`, so Discord put its overlay on Nomad.
- Sidebar: archive and delete sessions from their context menu (deleting moves the transcript to the Recycle Bin),
  list options behind a sliders icon (group by date, folder or not at all; show archived), grouped by date by
  default, and a width you drag at its right edge.
- Sessions another Nomad window or a terminal is running show up as Alive there too, and can't be resumed twice.
- Composer: paste, drop or attach images; a `/` menu of Claude Code's commands; prompts written while Claude works
  are queued and sent when it is done, or at once with Send now; its buttons stay level with the first line.
- Each model keeps the effort last chosen with it; models start at High, except Opus 5.5 (the Default effort).
- "Show activity" (in the + menu) hides the thinking and tool lines and keeps the replies.
- Motion: new transcript items rise in, thinking and tool lines fold open, and the working row has a moving shimmer.
- Text: a selection can start beside the text, as in a browser; code is a size larger; the caret is white.
- Anthropic Sans and Mono are found in the Microsoft Store version of the Claude app too.

## v0.1.0

- First release of Nomad.ai, a native Windows client for Claude Code. It starts your installed `claude` CLI and
  drives it over stream-json, so sign-in, settings, MCP servers and sessions are the CLI's own.
- Sessions from `~/.claude/projects` in the sidebar, split into Alive and Idle, with search, history, resume,
  generated titles, rewind and fork.
- Streaming markdown, collapsible tool groups with diff counts, the thought process, permission and question cards.
- Remote Control: continue sessions from the Claude app or claude.ai, and start new ones from the phone.
- Status row with folder, permission mode, model chips, an effort slider and a context ring with plan usage limits.
- Settings for fonts, text sizes, transcript width, the CLI path and session defaults.
- Installed with Setup, Nomad.ai updates itself from GitHub releases.
