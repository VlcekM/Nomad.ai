# Notes for coding agents

## Motion

Animate every UI change nicely and smoothly, but unobtrusively: things that appear, disappear,
grow or move ease in rather than pop, and never call attention to themselves.

- 120–250 ms, `CubicEaseOut` (or the same curve by hand); fades and small slides, no bounces.
- Never make input wait on an animation; a new value interrupts and retargets the running one.
- Timers that drive animation run only while something is moving or visible, and stop when idle.
- Anything that redraws continuously (a spinner, a sweep) runs on `FrameLoop` (`Nomad.App/Controls/FrameLoop.cs`, one callback per
  render frame, so it matches the display), never on a `DispatcherTimer`: 16 ms ticks land on the 15.6 ms system tick and give ~45 fps.
- New streamed text fades in; rows that come and go fold their height and fade.
- Check animations mid-flight with `--dev-key` (see below), not only their end states.

## Seeing the app

Never start the app visibly to check a change: the user works on this PC. Take a screenshot instead.
`--dev-screenshot` keeps the window invisible (DWM-cloaked before it is first shown, unfocused, no
taskbar button), renders it to a PNG and exits, so it never interrupts the user.

Build into a scratch folder, not `bin\`, so the user's own running instance (which locks
`bin\Debug\...\Nomad.ai.exe`) is never in the way and never has to be stopped:

```powershell
dotnet build Nomad.App -o <scratch>\build
<scratch>\build\Nomad.ai.exe --dev-size 1400x900 --dev-after 5 --dev-screenshot <scratch>\shot.png
```

Then look at the PNG. Useful extras (all listed in `Nomad.App/Infrastructure/DevOptions.cs`):

- `--dev-menu model|mode|folder|branch|plus|workflows|usage|remote` opens a status-row menu first (`workflows` the + menu's saved workflows, `prompts` its saved prompts, `list` / `alivelist` the Idle / Alive list options, `row` an Idle row's context menu, `forkrow` a forked row's, `group` a folder heading's, `composer` the composer's edit menu); `--dev-settings-open` the settings (`--dev-settings-search "text" [seconds]` filters them, that long after they open; repeatable);
  `--dev-side-panel` the right-hand panel; `--dev-work-page` the pull requests and issues page (its lists take a few seconds; `--dev-work-sample` adds a made-up repository with every kind of row); `--dev-files [a|b|…]` a chat's Files view, with those files open in tabs (`--dev-files-split` opens the last to the side too).
- `--dev-compose "/co"` types into the composer (`--dev-load-prompt "name"` loads a saved prompt into it; `--dev-save-prompt` / `--dev-delete-prompt "name"` save or delete one while the menu is open), `--dev-paste-image <file>` attaches an image or file, and
  `--dev-drag x1,y1,x2,y2 <seconds>` (repeatable) drags the mouse inside the window (clicks, text selection, a hover at the end; add
  `--dev-drag-ctrl` for a Ctrl+click, `--dev-drag-middle` for a middle-button autoscroll left held; drags are Windows-only,
  `--dev-scroll <px> <seconds>` scrolls the transcript anywhere).
- `--dev-key Ctrl+B <seconds>` presses a key on the focused control. Every capture waits 600 ms
  after `--dev-after`, so to catch an animation press the key about that long after it.
  `--dev-type "abc{Enter}{Ctrl+S}" <seconds>` types into the focused control (keys in braces are pressed, `{Wait}` pauses 1.5 s); click
  into a file's text first with `--dev-drag x,y,x,y <seconds>` to edit it. `--dev-close <seconds>` closes the window as its X does.
- `--dev-prompt "..." --dev-model claude-haiku-5-5 --dev-lean --dev-wait-turn --dev-after 60` runs a
  real turn on the cheapest model before the shot. `--dev-backend opencode --dev-model opencode/big-pickle` runs it on
  OpenCode instead, on a free OpenCode Zen model (no key needed); `--dev-backend codex --dev-model gpt-6-luna` on Codex
  (the user's ChatGPT plan, so keep it short; `--dev-log` records its JSON-RPC lines). `--dev-lean` leaves out the Workflow tool: for a workflow, drop it
  and add `--dev-answer allow` (the turn ends at launch, so time the shot with `--dev-after`).
- `--dev-settings <copy of %APPDATA%\Nomad\settings.json>` tries settings without touching the user's.
- `--dev-hub` lets a scripted run connect to the hub in its settings (point `CLAUDE_CONFIG_DIR`, `CODEX_HOME` and `XDG_DATA_HOME` at
  empty scratch folders first, so it can't sync the user's chats); with `--dev-settings-open hub`, `--dev-add-phone` then presses
  Add phone once the hub is connected, to show the phone's QR code.
- `--dev-overlays` draws the FPS counter and the render / layout frame-time graphs in the window's corner: check frame rate and
  jank with it (during a `--dev-prompt` turn, a `--dev-drag-middle` autoscroll, a `--dev-type` edit), not by guessing.
- `--dev-cwd <scratch folder>` keeps test sessions out of real projects.

Screenshot runs don't save the window size or placement.

Start the app visibly only when the user asks for it (`dotnet run --project Nomad.App`).
