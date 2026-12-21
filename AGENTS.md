# AGENTS.md

Glint — a tiny always-resident Windows and macOS agent tool (C# / .NET 10 / Avalonia 11.3.23).
Hotkey **Ctrl+Alt+Shift+G** opens a centered prompt bar; the agent runs the prompt against a
local OpenAI-compatible endpoint with real tools; a top window shows progress, then becomes
a summary card; clicking it opens the session window where the conversation can continue.

## Layout

- `Program.cs` — GUI entry point (WinExe): parses the shared argument suite for
  its small GUI set (`--workdir`, `--debug`/`--log`, positional directory; CLI-only
  args are reported, not rejected), single-instance mutex (`Glint.SingleInstance`).
  Headless runs live in `Glint.Cli.exe`.
- `Glint.Cli/` — the CLI as a **separate console-subsystem executable**
  (`Glint.Cli.exe`): thin `Main` over `Cli.Parse`/`Cli.RunAsync` from the Glint
  assembly via `ProjectReference` (which is why the CLI folder carries the Avalonia
  dlls — cosmetic). Split out so shells wait for CLI runs (exit codes, redirection)
  while `Glint.exe` stays a pure WinExe: no console window, no terminal blocking,
  no stdin-mode guessing. Both projects are in `Glint.slnx` (`dotnet build` at the
  root builds both); `Glint.csproj` excludes `Glint.Cli/**` from its compile globs.
- `App.axaml.cs` — orchestration: hotkey, tray icon (Open · Settings · Start/Stop server · Quit),
  compact session, and shared computer-use frame. `App.Session.cs` owns the window,
  runner, and history for each session. `App.Scheduling.cs` admits one prompt run at a
  time and dispatches due timers when the desktop runner is free.
- `Windows/SessionWindow` — one window per session. It animates position and height
  and fades between its views. Ctrl+Alt+Shift+G starts at center, submit docks it at the
  top, and opening the conversation expands it. Local provider startup confirmation is inline.
  The window honors the Windows animation setting and stays excluded from captures.
- `Windows/PromptView` — initial composer (Enter runs, Shift+Enter inserts a line
  break, Esc or click-away closes). The compact window grows with the editor up
  to its scroll limit. The conversation composer uses the same keys.
- `Windows/RunView` — live status, pulsing activity dot and streaming preview, or
  the markdown summary. Click or Enter expands the conversation, including mid-run.
  Right-click closes the session.
- `Windows/ConversationView` — selectable markdown transcript and follow-up composer.
  Continued runs stream here with re-renders coalesced via the UI dispatcher.
  Drag the window by its header or double-click it to dock at the top, including
  during an active run. Esc stops an active request or closes an idle session.
  Ctrl+N resets the conversation in place, and the first model reply triggers a new title.
  The ✕ button closes the session. A right-aligned footer
  shows the real server-reported completion tokens over measured wall time for each
  exchange when usage is available. The footer stays out of the transcript and Copy.
- `Windows/MarkdownRenderer.cs` — hand-rolled markdown → Avalonia controls (headings, lists,
  fenced code, quotes, pipe tables, rules; inline bold/italic/code/strike/links). Shared by
  the summary card and the session transcript; themed per window via `MarkdownStyle`.
- `Windows/WindowPlacement.cs` — window border focus cue and capture exclusion. SessionWindow handles DPI-aware placement.
- `Windows/ComputerUseFrame.cs` — the thick blue frame around the whole virtual desktop while
  the agent drives the computer (ChatGPT-style). Raw Win32 layered window: per-pixel alpha via
  `UpdateLayeredWindow`, click-through (`WS_EX_TRANSPARENT`), never activates
  (`WS_EX_NOACTIVATE` + `SW_SHOWNOACTIVATE`), out of taskbar/Alt-Tab, excluded from captures.
  Shown by `App` while a run owns desktop access, from its first `computer` tool call
  until the run ends or its session closes.
- `Services/HotkeyListener.cs` — `RegisterHotKey` Ctrl+Alt+Shift+G on a dedicated thread;
  the same thread hosts a `WH_KEYBOARD_LL` hook: while the computer-use frame is up,
  a real-keyboard Esc fires `EscapePressed` and is swallowed (injected keys pass
  through untouched).
- `Services/AgentRunner.cs` — tool-calling loop; persistent session history (`BeginSession`),
  rolls back history on cancel/failure. Tools execute on the thread pool (`Task.Run`) —
  they block (GDI capture, SendInput, file I/O) and the GUI drives the runner from the
  UI thread. Tool results carrying an `ImageAttachment`
  (screenshots) are followed by a multimodal user message — tool messages are text-only
  on the wire (`ChatMessage.UserContent` + `ImageAttachment` in `LlmClient.cs`).
  Round budget `MaxRounds` (default 64, init property); exhausting it — or detecting a
  stuck loop (3 identical turns in a row) — triggers a tool-less wrap-up call so the
  user always gets a real report, never just "tool-round limit reached". When `Log` is
  set (debug mode) every round is recorded — thinking, tool calls/results, stuck-loop
  and wrap-up notes, errors — into `SessionLog`; the log reference is captured at run
  start so a session swap mid-run never pollutes another session's log. `LastResponseStats`
  exposes the real tok/s measurement of the turn that produced the final answer (the app
  hangs it off the transcript exchange as a footer).
- `Services/LlmClient.cs` — SSE streaming chat + incremental tool-call assembly;
  multipart (text + image_url) message content; returns the turn's full
  reasoning text (`AssistantTurn.Reasoning`) for debug logging. Every request asks
  for `stream_options.include_usage`, so each turn carries a real generation
  measurement (`AssistantTurn.Stats` → `TurnStats`: completion tokens from the
  usage chunk over the request's measured wall time; null when the endpoint
  doesn't report usage). The usage chunk's `prompt_tokens`/`total_tokens` ride
  along on `TurnStats` (`ActiveTokens`) as compaction's server-reported anchor.
  `GetContextWindowAsync` reads the endpoint-declared window once per client
  (cached) from model metadata — llama.cpp `meta.n_ctx`, vLLM `max_model_len`,
  hosted `context_length`/`context_window`, OpenCode-style `limit` — trying the
  single-model route, then `/models`.
- **Context compaction** (in `AgentRunner`, Codex/OpenCode-style): when the
  estimated active context reaches the trigger derived from the model's
  **declared** window, the older history is replaced by a model-written
  handoff summary marked with `SummaryPrefix`, keeping the system prompt and a
  recent verbatim tail (≤15k tokens, cut only where tool calls/results stay
  together; screenshots are never tail heads and never enter the summary
  request — they render as placeholders). Checked before the first turn of a
  run, at every mid-run round boundary, and before the wrap-up call; a
  provider "too long" rejection triggers one forced compaction + retry even
  with no declared window. Usage accounting anchors on the last reported
  `prompt+completion` and estimates only the delta since; failed/aborted
  compactions cool down instead of retrying every round. A run works on a
  shallow copy and commits history only on success, so cancellation restores
  the pre-run conversation even when the prompt itself was summarized.
  Trigger = window − max(10% of window, min(16k, window/4)): 90% on large
  windows (Codex), earlier on small local windows so a reply still fits.
  Declared-window precedence: CLI `--context-tokens` → per-model **Declared
  context** setting (`ConfiguredModel.ContextTokens`, Settings → Models) → `GLINT_CONTEXT_TOKENS`
  → OpenCode `limit.context`/`limit.input` for the automatic endpoint (only
  when the env model/URL overrides still match that config entry) → the
  endpoint's own model metadata. Nothing declared anywhere → no automatic
  compaction (overflow recovery still applies); Glint never guesses a window.
  The visible transcript is untouched — compaction is model-visible history
  only, and debug logs record the summary (`COMPACTED`) plus before/after
  estimates. There is no manual `/compact`: the GUI composer is not a command
  line, and the automatic pass fires at the same safe points the harnesses use.
- `Services/Cli.cs` — the shared command-line front end: `CliOptions` parsing
  (workdir, effort, max-rounds, debug/log, stream, quiet, prompt positional args,
  help/version), separate usage texts (`PrintCliUsage` / `PrintGuiUsage`) and
  `Cli.RunAsync` — the headless run (answer → stdout, progress → stderr deduplicated,
  stdin read until EOF when redirected, Ctrl+C cancels, exit codes 0/1/2/130).
  NB: inside `namespace Glint.Cli` the bare name `Cli` resolves to the namespace —
  the CLI project fully qualifies `Glint.Services.Cli`.
- `Services/SessionLog.cs` — debug-mode session recorder: thinking blocks,
  tool calls + args, tool results (timing, error flag, screenshots as byte
  counts), notes and errors; one file per session in `%TEMP%\Glint`.
- `Services/ComputerUse.cs` — computer use: GDI screen capture → hand-rolled PNG
  encoder (no packages), `SendInput` mouse/keyboard injection, window
  enumeration/focus. Pure physical-pixel virtual-desktop space; dependency-free
  (compiles into standalone test harnesses).
- `Services/BuiltinTools.cs` — tool facade (`Create`, workdir, shared helpers) +
  domain partials `BuiltinTools.FileTools.cs` (list_directory, read_file, write_file,
  edit_file, glob, search — glob/search skip `.git`/`.vs`/`bin`/`obj`/`node_modules` and
  bound the regex with a match timeout + search budget), `BuiltinTools.WebTools.cs`
  (fetch_url, web_search: DuckDuckGo html + retry + Instant-Answer-API fallback, or a
  self-hosted SearXNG via `GLINT_SEARXNG_URL` — selected per call with `provider` or
  app-wide via `GLINT_SEARCH_PROVIDER`; no API keys; Bing deliberately absent — it serves
  bot-filler results; one pooled HttpClient, per-call timeouts),
  `BuiltinTools.ShellTools.cs` (run_shell, open_path), `BuiltinTools.ComputerTool.cs`
  (computer: screenshot, click/drag/scroll, type, key/hotkey, list/focus windows —
  13 actions behind one tool) and `BuiltinTools.MemoryTools.cs` (remember, forget —
  the memory skills, backed by `MemoryStore`).
- `Services/BuiltinTools.TimerTools.cs` — desktop tools `schedule_prompt`, `list_timers`,
  and `cancel_timer`, backed by one in-memory `PromptTimers` list for the resident app.
  A due prompt follows its originating conversation while it is expanded or starts in
  a fresh compact session. Repeating intervals skip missed ticks and retain their cadence.
- `Services/MemoryStore.cs` — long-term memory: `%APPDATA%\Glint\memory.md` (override:
  `GLINT_MEMORY`), one `- ` bullet line per note, entries capped at 500 chars. The
  remember/forget tools mutate it; `AgentRunner` appends `SystemSection()` (the
  convention + current entries) to the system prompt of every run and refreshes the
  live session's system message when memory changes mid-session (only when it differs).
  An explicit persistence exception, by user request.
- `Services/PromptEffort.cs` — five thinking levels with per-model names and a default.
  F1–F5 select a level directly. Each leading `!` steps up from the current or default
  level, capped at F5. `EffortMarker` colors the prompt-box ❯ by level
  (gray → blue → yellow → orange → red).
- `Windows/Transcript.cs` — session-transcript exchange formatting (`❯ prompt` blocks),
  shared by App and ConversationView so preview and finished transcript never drift;
  `SplitExchanges` cuts a transcript back into its ❯-delimited exchanges so each
  response can carry its own tok/s footer.
- `Services/OpenCodeEndpoint.cs` — automatic endpoint resolution: the selected model
  and provider in OpenCode config, with `GLINT_BASE_URL`, `GLINT_API_KEY`, and
  `GLINT_MODEL` overrides. The fallback base URL is `http://127.0.0.1:8080/v1`.
- `Windows/SettingsWindow` — tray Settings with Providers and Models panels.
  `Services/ModelSettings.cs` saves the configuration to `%APPDATA%\Glint\settings.json`
  and resolves the default for new GUI sessions and CLI runs. Automatic uses
  `OpenCodeEndpoint`. `ProviderKey` encrypts saved keys using Windows DPAPI.
  Ctrl+Tab in a session cycles the configured models, saves the new default, and
  briefly shows the selection. Each run captures its model connection at submit.
- `Services/LocalProviderLauncher.cs` — runs a saved launch command in hidden
  Command Prompt for a loopback provider and waits up to two minutes for its
  OpenAI-compatible `/models` route. Concurrent callers share the startup.
  The tray probes the selected provider every four seconds and can stop the
  process tree it launched. Menu items are found by header because the XAML
  name generator only emits fields for StyledElement roots.
- `App.axaml` — tray icon + context menu (Open · Settings · Start server / Stop server · Quit) and
  global styles (kills the Fluent TextBox focus/pointerover border).

## Build & run

```powershell
dotnet build -c Release -m:1   # Glint.slnx builds the GUI, CLI and offline checks
# GUI exe: bin\Release\net10.0\Glint.exe (WinExe)
# CLI exe: Glint.Cli\bin\Release\net10.0\Glint.Cli.exe (console)
```

Kill the running instance **before rebuilding** (it locks the exe):
`Get-Process Glint | Stop-Process -Force`. The app is headless until the hotkey is pressed.

**After finishing any task, relaunch the freshly built exe** so the resident
instance is current. On Windows, check the launch path with
`icacls .\bin\Release\net10.0\Glint.exe`. For an ordinary checkout, relaunch
the build with `Start-Process .\bin\Release\net10.0\Glint.exe -WindowStyle Hidden`.

**Missing tray icon in a Codex checkout.** Check the executable's integrity
label before changing tray code. A sandboxed checkout can pass an inherited
`Low Mandatory Level` label to `Glint.exe`. Windows then runs Glint at low
integrity and Explorer can reject its tray registration with access denied.
The process can stay resident with no icon. If the build output has that label,
publish from the successful Release build to a normal per-user Programs folder.
Use approved access to write outside the workspace when required.

```powershell
$glintPublish = Join-Path $env:LOCALAPPDATA 'Programs\Glint-LocalBuild'
dotnet publish .\Glint.csproj -c Release -m:1 --no-build --no-restore -o $glintPublish
if ($LASTEXITCODE -ne 0) { throw 'Glint publish failed.' }
$glintExe = Join-Path $glintPublish 'Glint.exe'
icacls $glintExe
```

Once the published executable has normal integrity, launch it with
`Start-Process -FilePath $glintExe -Verb Open -WindowStyle Hidden`.
If SmartScreen prompts for the unsigned build, let the user make the choice in
Windows. After launch, verify that the expected executable is resident and that
the Glint tray menu is available, including in the notification-area overflow.
`Shell_NotifyIconGetRect` returning `S_OK` for Glint's notification icon also
confirms shell registration.

`Glint.exe` is a pure WinExe (no console window, terminal launches return immediately);
`Glint.Cli.exe` is console-subsystem so shells wait for it and exit codes work.

On macOS, the same solution builds `Glint` and `Glint.Cli` without `.exe`. Xcode command line tools
are required to compile `Mac/GlintMac.m`. `Mac/package.sh` builds an app bundle on a native
Apple silicon or Intel machine. Tag builds publish the Windows ZIP and both macOS ZIPs together.
Glint uses a Carbon global hotkey, zsh, and the login Keychain on macOS. Desktop screenshots use
ScreenCaptureKit, input uses Core Graphics, and both share the desktop's logical point space.

## CLI mode & debug mode

- `Glint.Cli.exe "prompt"` — headless run with the full tool set: answer → stdout,
  progress → stderr (deduplicated), Ctrl+C cancels. Suite: `--workdir`,
  `--effort low|medium|high|xhigh|max`, `--max-rounds`, `--debug`, `--log <path>`,
  `--stream`, `--quiet`, `--help`, `--version`. A leading `!` steps effort up
  from the model's default, capped at the fifth level. `--effort` selects a level
  directly. Stdin is read when redirected or with `-`. Exit codes: 0 ok · 1 error ·
  2 usage · 130 cancelled. `GLINT_DEBUG=1` / `GLINT_LOG=<path>` mirror the flags.
  `Glint.exe` is the resident agent — a prompt passed to it is redirected with a
  note pointing at Glint.Cli.exe.
- `--debug` records the **full session** — thinking blocks, tool calls + args, tool results
  (timing, error flags, screenshots as byte counts), notes, errors — to
  `%TEMP%\Glint\glint-<session>.log`. GUI: one file per session (flushed after every run
  and on session destroy; path shown on the summary card and once in the transcript).
  CLI: path printed at the end. These logs show where the agent struggles — use them to
  build better tools.

## Memory — the remember/forget skills

- Glint's first skills: **remember** and **forget** — tools backed by `MemoryStore`.
- When the user explicitly asks to remember something, the agent calls `remember` with a
  brief note (a few sentences max, normalized to one line); it is appended to
  `%APPDATA%\Glint\memory.md` (`GLINT_MEMORY` overrides the path; duplicates are skipped).
  `forget` removes entries whose line contains a distinctive phrase (case-insensitive
  substring) and reports what was removed — or lists current entries when nothing matched.
- The file is auto-loaded: entries + the remember/forget convention are appended to the
  system prompt of every run (`AgentRunner.BuildSystemPrompt` → `MemoryStore.SystemSection`),
  and a running session's system message is refreshed when memory changes mid-session.
- The memory file is hand-editable; only `- ` bullet lines are managed by the tools,
  everything else in the file is preserved.

## Product rules (do not regress)

- **One compact session at a time**: Ctrl+Alt+Shift+G dismisses an open prompt or replaces
  a top card with a fresh prompt. Expanded conversations stay open and can each run
  follow-ups with their own history.
- **Closing a session** through idle Esc, prompt click-away, top-card right-click, ✕, or
  compact-session replacement closes its window and cancels its active model request.
  The same window stays visible while switching views. Only one run can drive the
  desktop at a time. While the computer-use frame is up, real-keyboard Esc cancels the
  request that owns it and keeps its session open. Injected Esc still reaches the app being driven.
- **No Windows toasts** — the top window is the report surface. Conversation history
  and timers stay in memory. Persistence is limited to opt-in debug logs in `%TEMP%\Glint`,
  explicit notes in `memory.md`, and the saved provider and model settings.
- Continuation runs start in the expanded session. Double-clicking its header
  can dock the same window and show live progress without interrupting the run.
- The session window is 820 DIPs wide where the display allows; UI font sizes were bumped ×1.25 — keep proportions consistent.

## Avalonia 11.3.23 gotchas (hard-won)

- No `Avalonia.Media.Animation` DoubleAnimation/CubicEase — use `DispatcherTimer` fades.
- No `MouseDown` event — use `Tapped` (`TappedEventArgs`) or `PointerPressed`.
- Fluent theme paints an accent border on focused TextBoxes via template part
  `Border#PART_BorderElement`; it overrides `BorderThickness=0` TemplateBindings.
  App-level styles in `App.axaml` neutralize it — keep them if you touch TextBox styles.
- Borderless window drag: `Window.BeginMoveDrag(PointerPressedEventArgs)`.
- Visual-tree helpers live on `Avalonia.VisualTree.VisualExtensions`
  (`GetVisualDescendants` / `GetVisualAncestors`), not `VisualTreeExtensions`.
- TextBox has no `ScrollToEnd` — fetch the template `ScrollViewer` part instead.
- No markdown control and no hyperlink inlines in Avalonia 11.3 — `Windows/MarkdownRenderer.cs`
  hand-rolls it (no packages added). `Run` carries `FontWeight`/`FontStyle`/`TextDecorations`/
  `FontFamily`; `SelectableTextBlock` derives from `TextBlock` and supports `Inlines`.
  `TextBlock.Inlines` is never null at runtime despite its nullable annotation — grab it once.
- `Window.Position` is physical pixels while `Width/Height` are DIPs; `WindowPlacement`
  re-measures after `Show()` to center correctly.
- Color emoji need the `FontManagerOptions.FontFallbacks` **Segoe UI Emoji** entry registered
  in `Program.cs` — without it Avalonia 11.3 renders faces as monochrome outlines, hearts as
  white and some glyphs as hatched tofu. With it: full color, no regressions on normal glyphs
  (flags stay letter tiles — a shaper limitation, not fixable here). String cuts must go
  through `Strings.SafeEnd`/`SafeStart` so truncation never splits a surrogate pair.

## Computer use

The `computer` tool gives the agent eyes and hands on the desktop. On Windows:

- **Coordinates** are physical pixels of the virtual desktop (origin may be negative
  for side monitors). `Program.cs` forces Per-Monitor-V2 DPI awareness at startup —
  don't remove it; capture, clicks and window rects all depend on one consistent space.
- **Screenshots** are captured with GDI BitBlt, box-downscaled to ≤1600 px and encoded
  with the hand-rolled PNG encoder in `ComputerUse.cs` (no packages — and remember:
  a PNG chunk's length field is the *data* byte count only, not type+data). The scale
  factor back to screen pixels is reported in the tool result so the model can map
  image coords → click coords.
- **Glint's session window** is marked
  `WDA_EXCLUDEFROMCAPTURE` on `Opened` — keep those hooks, otherwise the agent sees
  its own UI in every screenshot. The computer-use frame gets the same treatment
  (at creation) — the agent must never see its own indicator.
- **The blue frame** (`ComputerUseFrame`) shows from the first `computer` tool call
  until the run ends/Glint closes. It must stay click-through and
  never steal focus, or the agent's typing/clicks land on the wrong window.
- **Esc is the interrupt while in computer use**: with the frame up, a real-keyboard
  Esc cancels the request driving the desktop, keeps the window open, and is swallowed,
  so the app being driven never sees it. Detection is a `WH_KEYBOARD_LL` hook that
  ignores injected keys — the agent's own Esc presses in the target app still work
  and don't shut Glint down.
- **Input** is `SendInput` (mouse absolute/virtual-desktop, keyboard unicode + VK).
  It cannot reach UAC prompts, the secure desktop or elevated windows; Ctrl+Alt+Del
  is rejected with a clear error.
- **`type` converts newlines to real Enter presses** — edit controls ignore an
  injected Unicode LF, which silently collapses multi-line text into one line (this
  made the model see "broken" typing and clear-and-retype in a loop).
- **`focus_window`** uses AttachThreadInput (calling thread ↔ foreground thread —
  other pairings do nothing) plus a polled check; when Windows still refuses
  (console foreground, elevated targets) the result says so and suggests clicking —
  a click always activates a window, and the model falls back to that reliably.
- **Window-targeted screenshots**: `screenshot` with the `window` argument captures
  one window at full resolution; the result gives the exact `screen = origin + image*scale`
  mapping so the model can verify typed text up close on big screens.
- Screenshots stay in the session history as multimodal user messages; they die with
  the process (zero-trace rule applies).

## Testing notes

- `dotnet run --project Glint.Tests -c Release --no-build` runs offline service
  checks. On Windows append `-- --ui` for desktop checks, or `-- --ui --overlay`
  to also briefly show and close the blue computer-use frame.
- `pwsh -File Scripts/Test-ContextCompaction.ps1` runs the CLI against a
  loopback Python stub with isolated Glint and OpenCode configuration.

- CLI smoke tests run headlessly against the local endpoint:
  `Glint.Cli.exe --debug "..."` — check the exit code and the `%TEMP%\Glint\*.log`
  it prints (thinking blocks, tool calls/results). `--quiet` for clean output;
  pipe a prompt in via stdin to test that path too.
- Headless checks: enumerate windows per-PID + inject keys via `keybd_event` (pwsh 7).
  Synthetic input focus is flaky (Windows foreground lock); physical hotkeys always work.
- Service-level E2E without the UI: a temp console project with a `ProjectReference`
  to `Glint.csproj` can drive `AgentRunner` + `BuiltinTools` + `LlmClient` directly
  against the local endpoint (used to validate computer use: screenshot → vision →
  answer). `ComputerUse.cs` is dependency-free, so it also compiles into a standalone
  harness for capture/input unit checks.
- Screenshots (BitBlt + System.Drawing) require **Windows PowerShell 5.1**; its Add-Type
  compiler is C#5 (no `out uint`, no string interpolation). pwsh 7 lacks System.Drawing refs.
- Debug logs read the model's context window when the endpoint provides it.
- DuckDuckGo rate-limits burst queries (HTTP 202 anomaly pages); the tool retries once and
  falls back to the Instant Answer API before reporting failure.
