using System.Globalization;

namespace Nomad.App.Infrastructure;

/// <summary>
/// Command-line hooks for testing without clicking:
/// <code>
/// --dev-cwd &lt;folder&gt;          folder of the initial new session
/// --dev-prompt "&lt;text&gt;"        send this prompt on start
/// --dev-model &lt;id&gt;             model for the initial session (tests use claude-haiku-5-5; OpenCode: opencode/big-pickle; Codex: gpt-6.1-sol)
/// --dev-backend claude-code|codex|opencode|antigravity  agent of the initial session
/// --dev-session &lt;id&gt;           open this stored session on start
/// --dev-screenshot &lt;png&gt;       render the window to a PNG and exit (off-screen, unfocused) …
/// --dev-after &lt;seconds&gt;        … this many seconds after start (default 5)
/// --dev-wait-turn               … or as soon as the first turn finished (capped by --dev-after)
/// --dev-size &lt;W&gt;x&lt;H&gt;           initial window size
/// --dev-perf &lt;file&gt;           measure startup, memory and frame times of a transcript scrolled every frame (open one with
///                               --dev-session), write them to this JSON file and exit
/// --dev-overlays [fps,render,layout,dirty]  Avalonia's renderer overlays in the window's corner: the FPS counter and the render / layout
///                               frame-time graphs (the default three), dirty rects
/// --dev-menu model|mode|default-model|default-agent|folder|branch|plus|workflows|prompts|usage|remote|update|list|alivelist|row|forkrow|group|composer   open a menu (the update prompt, the composer's edit menu, the Idle or Alive list options, the first Idle row's, forked row's or folder heading's context menu) before the screenshot
/// --dev-settings-open [appearance|agents|remotecontrol|hub|updates]  open the settings dialog (or that page) before the screenshot
/// --dev-no-banner              hide the title bar stripes and DEBUG label
/// --dev-settings &lt;path&gt;        settings file to use instead of %APPDATA%\Nomad\settings.json
/// --dev-settings-search "text" [seconds]  filter the open settings by that search, that long after they open (0.5 s; repeatable)
/// --dev-load-prompt "name"  load that saved prompt into the composer before the screenshot (as clicking it in Saved prompts does)
/// --dev-save-prompt "name" / --dev-delete-prompt "name"  save the composer's text (with its agent and model) as, or delete, that saved prompt 450 ms after the menu opens
/// --dev-add-phone               press Settings › Hub's Add phone once the hub is connected (with --dev-hub and --dev-settings-open hub)
/// --dev-lean                    run the CLI with a small tool set and no MCP servers/skills
/// --dev-phone                   start the phone folders' Remote Control servers (scripted runs skip them)
/// --dev-expand                  expand every tool group (to screenshot rows)
/// --dev-answer allow|session|deny|pick   answer every permission request automatically
///                               (questions get their first options; pick only selects them)
/// --dev-set textSize=Large      change a setting live, after start (textSize, width, theme, colorTheme, grouping, aliveGrouping, agentFilter)
/// --dev-stop-after &lt;seconds&gt;   press Stop this long after the dev prompt was sent
/// --dev-key Ctrl+B &lt;seconds&gt;  press a key on the focused control this long after start
/// --dev-type "ab{Enter}{Ctrl+Z}" &lt;seconds&gt;  type into the focused control this long after start ({gesture} presses a key)
/// --dev-close &lt;seconds&gt;       close the window (as its X does) this long after start
/// --dev-drag x1,y1,x2,y2 &lt;seconds&gt;  drag the mouse (left button) between two window points this long after start
/// --dev-drag-ctrl               hold Ctrl during --dev-drag (a Ctrl+click when it doesn't move)
/// --dev-drag-middle             drag with the middle button instead, and keep it held at the end (autoscroll)
/// --dev-pick &lt;n&gt;              pick the first n Idle rows (as Ctrl+clicks would) after start; with --dev-menu row, it opens on them
/// --dev-compose "&lt;text&gt;"     put this text in the composer after start (\n for new lines)
/// --dev-sandbox composer        only the composer, in a window of its own (Enter renders what was typed)
/// --dev-search "&lt;query&gt;"     open the session search (Ctrl+T) with this query after start
/// --dev-find "&lt;text&gt;"        open the find bar (Ctrl+F) with this text after start
/// --dev-scroll &lt;px&gt; &lt;seconds&gt;  scroll the transcript by this many pixels (negative: up) this long after start; repeatable
/// --dev-whip &lt;seconds&gt;        hang the whip in the chat (whatever the setting) and crack it once this long after start (silent in
///                               a screenshot run); the crack's prompt is sent only in a --dev-prompt run
/// --dev-log &lt;file&gt;           append the lines to and from the CLI to this file
/// --dev-cli-debug &lt;file&gt;     the CLI writes its debug log to this file
/// --dev-paste-image &lt;file&gt;   attach this image (or any file, as a chip) to the composer, as a paste would; repeatable
/// --dev-update-source &lt;dir&gt;   update from a local Velopack release folder instead of GitHub (an installed build)
/// --dev-update-after &lt;seconds&gt;  first update check this long after start (to catch the update chip folding in)
/// --dev-releases-repo &lt;o/r&gt;   list another repository's GitHub releases on the Updates page
/// </code>
/// </summary>
public sealed class DevOptions
{
    public string? Cwd { get; private set; }
    public string? Prompt { get; private set; }
    public string? Model { get; private set; }
    public string? Backend { get; private set; }
    public string? SessionId { get; private set; }
    public string? ScreenshotPath { get; private set; }
    public double AfterSeconds { get; private set; } = 5;
    public bool WaitForTurn { get; private set; }
    public (int Width, int Height)? Size { get; private set; }
    public string? Menu { get; private set; }
    public bool SettingsOpen { get; private set; }

    /// <summary>
    /// <c>--dev-perf &lt;file&gt;</c>: startup, memory and scroll frame times are measured and written here (JSON), then the app exits.
    /// </summary>
    public string? PerfPath { get; private set; }

    /// <summary>
    /// A run whose window stays invisible (a screenshot or a measurement).
    /// </summary>
    public bool IsInvisible => ScreenshotPath is not null || PerfPath is not null;

    /// <summary><c>--dev-overlays</c>: the renderer overlays to show (fps, render, layout, dirty); empty for none.</summary>
    public IReadOnlyList<string> Overlays { get; private set; } = [];

    /// <summary><c>--dev-queue "text"</c>: prompts put in the queue above the composer, as if typed while Claude worked.</summary>
    public List<string> Queue { get; } = [];

    /// <summary><c>--dev-side-panel</c>: the right-hand panel is open (without saving that).</summary>
    public bool SidePanel { get; private set; }

    /// <summary>
    /// <c>--dev-work-page</c>: the pull requests and issues page is shown.
    /// </summary>
    public bool WorkPage { get; private set; }

    /// <summary>
    /// <c>--dev-work-sample</c>: the pull requests and issues page also lists a made-up repository with a pull request in
    /// every state, for screenshots.
    /// </summary>
    public bool WorkSample { get; private set; }

    /// <summary>
    /// <c>--dev-settings-open page</c>: the settings page to show (a <c>SettingsPageKind</c> name, any case); null for General.
    /// </summary>
    public string? SettingsPage { get; private set; }

    /// <summary>
    /// <c>--dev-settings-search text [seconds]</c>: what the open settings are filtered by, and how long after they open.
    /// </summary>
    public List<(string Text, double Seconds)> SettingsSearches { get; } = [];

    /// <summary>
    /// <c>--dev-load-prompt name</c>: the saved prompt loaded into the composer before the screenshot; null for none.
    /// </summary>
    public string? LoadPrompt { get; private set; }

    /// <summary>
    /// <c>--dev-save-prompt name</c>: the name the composer's text is saved under (with its agent and model), shortly after the menu
    /// opens, as Save does; null for none.
    /// </summary>
    public string? SavePrompt { get; private set; }

    /// <summary>
    /// <c>--dev-delete-prompt name</c>: the saved prompt deleted shortly after the menu opens, as its delete button does; null for none.
    /// </summary>
    public string? DeletePrompt { get; private set; }
    public string? SettingsPath { get; private set; }
    public bool Lean { get; private set; }

    /// <summary>Appends every line to and from the CLI to this file ("    public bool Lean { get; private set; }gt; " sent, "    public bool Lean { get; private set; }lt; " received).</summary>
    public string? LogPath { get; private set; }

    /// <summary>Start the phone folders' Remote Control servers in a scripted run too (off by default).</summary>
    public bool Phone { get; private set; }

    /// <summary>Sync with Nomad Hub in a scripted run too (off by default, so test sessions stay off the hub).</summary>
    public bool Hub { get; private set; }

    /// <summary><c>--dev-add-phone</c>: Settings › Hub's Add phone is pressed once the hub is connected.</summary>
    public bool AddPhone { get; private set; }

    public bool ExpandTools { get; private set; }
    public string? Answer { get; private set; }
    public List<(string Key, string Value)> Set { get; } = [];
    public double? StopAfterSeconds { get; private set; }
    public (string Gesture, double Seconds)? Key { get; private set; }

    /// <summary><c>--dev-type</c>: text typed into the focused control, a key in braces pressed.</summary>
    public (string Text, double Seconds)? Type { get; private set; }

    /// <summary><c>--dev-close</c>: the window is closed (as its X does) this long after start.</summary>
    public double? CloseAfter { get; private set; }
    /// <summary><c>--dev-drag</c> (repeatable): mouse drags inside the window, each at its time.</summary>
    public List<(double X1, double Y1, double X2, double Y2, double Seconds)> Drags { get; } = [];

    /// <summary><c>--dev-drag-ctrl</c>: the drag holds Ctrl (a Ctrl+click when it doesn't move).</summary>
    public bool DragCtrl { get; private set; }

    /// <summary><c>--dev-drag-middle</c>: the drag uses the middle button and leaves it held (autoscroll mid-flight).</summary>
    public bool DragMiddle { get; private set; }

    /// <summary><c>--dev-pick n</c>: the first n Idle rows are picked.</summary>
    public int Pick { get; private set; }
    public List<string> PasteImages { get; } = [];
    public string? Compose { get; private set; }

    /// <summary><c>--dev-sandbox composer</c>: a window with only this element, instead of the app.</summary>
    public string? Sandbox { get; private set; }

    /// <summary><c>--dev-search "query"</c>: the session search is open with this query.</summary>
    public string? Search { get; private set; }

    /// <summary><c>--dev-find "text"</c>: the find bar (Ctrl+F) is open with this text.</summary>
    public string? Find { get; private set; }

    /// <summary><c>--dev-scroll px seconds</c> (repeatable): the transcript is scrolled by this much at each time.</summary>
    public List<(double Pixels, double Seconds)> Scrolls { get; } = [];

    /// <summary>
    /// <c>--dev-whip seconds</c>: the whip hangs in the chat, and is taken and cracked once this long after start; null for none.
    /// </summary>
    public double? WhipAfter { get; private set; }

    public string? UpdateSource { get; private set; }
    public double? UpdateCheckAfterSeconds { get; private set; }
    public string? ReleasesRepository { get; private set; }

    public IReadOnlyList<string> ExtraCliArguments =>
    [
        .. Lean ? ["--strict-mcp-config", "--disable-slash-commands", "--tools", "Bash,Read,Write,Edit,Glob,Grep,AskUserQuestion"] : (string[])[],
        .. CliDebugPath is { } debug ? ["--debug-file", debug] : (string[])[],
    ];

    /// <summary>
    /// <c>--dev-daemon</c>: run live agent sessions in the external <c>Nomad.Daemon</c> background process.
    /// </summary>
    public bool UseDaemon { get; private set; }

    /// <summary>
    /// <c>--dev-daemon-pipe &lt;name&gt;</c>: override the named pipe used for <c>Nomad.Daemon</c> (for isolated testing).
    /// </summary>
    public string? DaemonPipeName { get; private set; }

    /// <summary>The CLI writes its debug log here (<c>--debug-file</c>).</summary>
    public string? CliDebugPath { get; private set; }

    public bool IsActive => Cwd is not null || Prompt is not null || ScreenshotPath is not null || SessionId is not null || Sandbox is not null;

    public static DevOptions Parse(string[] args)
    {
        var o = new DevOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--dev-cwd": o.Cwd = Next(); break;
                case "--dev-prompt": o.Prompt = Next(); break;
                case "--dev-model": o.Model = Next(); break;
                case "--dev-backend": o.Backend = Next(); break;
                case "--dev-session": o.SessionId = Next(); break;
                case "--dev-screenshot": o.ScreenshotPath = Next(); break;
                case "--dev-perf": o.PerfPath = Next(); break;
                case "--dev-after":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
                    {
                        o.AfterSeconds = s;
                    }

                    break;
                case "--dev-wait-turn": o.WaitForTurn = true; break;
                case "--dev-size":
                    var parts = Next().Split('x', 'X');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    {
                        o.Size = (w, h);
                    }

                    break;
                case "--dev-menu": o.Menu = Next(); break;
                case "--dev-overlays":
                    o.Overlays = ["fps", "render", "layout"];
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        o.Overlays = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    }

                    break;
                case "--dev-side-panel": o.SidePanel = true; break;
                case "--dev-work-page": o.WorkPage = true; break;
                case "--dev-work-sample": o.WorkPage = o.WorkSample = true; break;
                case "--dev-queue": o.Queue.Add(Next().Replace("\\n", "\n")); break;
                case "--dev-load-prompt": o.LoadPrompt = Next(); break;
                case "--dev-save-prompt": o.SavePrompt = Next(); break;
                case "--dev-delete-prompt": o.DeletePrompt = Next(); break;
                case "--dev-settings-search":
                    var query = Next();
                    var searchAt = 0.5;
                    if (i + 1 < args.Length && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var searchSeconds))
                    {
                        searchAt = searchSeconds;
                        i++;
                    }

                    o.SettingsSearches.Add((query, searchAt));
                    break;
                case "--dev-settings-open":
                    o.SettingsOpen = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) o.SettingsPage = args[++i];

                    break;
                case "--dev-update-source": o.UpdateSource = Path.GetFullPath(Next()); break;
                case "--dev-update-after":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var check))
                    {
                        o.UpdateCheckAfterSeconds = check;
                    }

                    break;
                case "--dev-releases-repo": o.ReleasesRepository = Next(); break;
                case "--dev-settings": o.SettingsPath = Path.GetFullPath(Next()); break;
                case "--dev-lean": o.Lean = true; break;
                case "--dev-daemon": o.UseDaemon = true; break;
                case "--dev-daemon-pipe": o.DaemonPipeName = Next(); break;
                case "--dev-log": o.LogPath = Path.GetFullPath(Next()); break;
                case "--dev-cli-debug": o.CliDebugPath = Path.GetFullPath(Next()); break;
                case "--dev-phone": o.Phone = true; break;
                case "--dev-hub": o.Hub = true; break;
                case "--dev-add-phone": o.AddPhone = true; break;
                case "--dev-expand": o.ExpandTools = true; break;
                case "--dev-answer": o.Answer = Next(); break;
                case "--dev-key":
                    var gesture = Next();
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var at))
                    {
                        o.Key = (gesture, at);
                    }
                    break;
                case "--dev-close":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var closeAt))
                    {
                        o.CloseAfter = closeAt;
                    }
                    break;
                case "--dev-type":
                    var typed = Next();
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var typeAt))
                    {
                        o.Type = (typed, typeAt);
                    }
                    break;
                case "--dev-drag":
                    var xy = Next().Split(',').Select(v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray();
                    if (xy.Length == 4 && !xy.Any(double.IsNaN) && double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dragAt))
                    {
                        o.Drags.Add((xy[0], xy[1], xy[2], xy[3], dragAt));
                    }

                    break;
                case "--dev-drag-ctrl": o.DragCtrl = true; break;
                case "--dev-drag-middle": o.DragMiddle = true; break;
                case "--dev-pick": o.Pick = int.TryParse(Next(), out var pick) ? pick : 0; break;
                case "--dev-compose": o.Compose = Next().Replace("\\n", "\n"); break;
                case "--dev-sandbox": o.Sandbox = Next(); break;
                case "--dev-search": o.Search = Next(); break;
                case "--dev-find": o.Find = Next(); break;
                case "--dev-scroll":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var pixels)
                        && double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var scrollAt))
                    {
                        o.Scrolls.Add((pixels, scrollAt));
                    }
                    break;
                case "--dev-whip":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var whipAt))
                    {
                        o.WhipAfter = whipAt;
                    }

                    break;
                case "--dev-paste-image": o.PasteImages.Add(Path.GetFullPath(Next())); break;
                case "--dev-stop-after":
                    if (double.TryParse(Next(), NumberStyles.Float, CultureInfo.InvariantCulture, out var stop))
                    {
                        o.StopAfterSeconds = stop;
                    }

                    break;
                case "--dev-set":
                    var pair = Next().Split('=', 2);
                    if (pair.Length == 2)
                    {
                        o.Set.Add((pair[0], pair[1]));
                    }

                    break;
            }
        }

        return o;
    }
}
