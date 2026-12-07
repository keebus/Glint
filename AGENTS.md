# AGENTS.md

Glint — a tiny always-resident Windows agent tool (C# / .NET 10 / Avalonia 11.3.23).
Hotkey **Ctrl+Shift+H** opens a centered prompt bar; the agent runs the prompt against a
local OpenAI-compatible endpoint with real tools; a top window shows progress, then becomes
a summary card; clicking it opens the session window where the conversation can continue.

## Layout

- `Program.cs` — entry point; single-instance mutex (`Glint.SingleInstance`).
- `App.axaml.cs` — orchestration: session lifecycle, hotkey, event routing.
- `Windows/PromptBar` — centered input bar (Enter runs; Esc or click-away closes Glint).
- `Windows/ProgressOverlay` — top-center window; dual mode: progress (pulse/status/stream)
  and summary card (`ShowSummary` — markdown-rendered `Strings.Excerpt` of the reply);
  left-click opens session window, right-click closes Glint (`Dismissed`).
  `SizeToContent="Height"`.
- `Windows/ResponseWindow` — session window: markdown-rendered transcript (SelectableTextBlocks,
  so text stays selectable) + prompt box docked at bottom; continuation runs stream in here
  (re-renders coalesced via the UI dispatcher); draggable via `BeginMoveDrag` (inputs excluded);
  Esc/✕ closes Glint (`Dismissed`).
- `Windows/MarkdownRenderer.cs` — hand-rolled markdown → Avalonia controls (headings, lists,
  fenced code, quotes, pipe tables, rules; inline bold/italic/code/strike/links). Shared by
  the summary card and the session transcript; themed per window via `MarkdownStyle`.
- `Windows/WindowPlacement.cs` — DPI-correct placement (physical px vs DIPs; measure after Show).
- `Windows/ComputerUseFrame.cs` — the thick blue frame around the whole virtual desktop while
  the agent drives the computer (ChatGPT-style). Raw Win32 layered window: per-pixel alpha via
  `UpdateLayeredWindow`, click-through (`WS_EX_TRANSPARENT`), never activates
  (`WS_EX_NOACTIVATE` + `SW_SHOWNOACTIVATE`), out of taskbar/Alt-Tab, excluded from captures.
  Shown by `App` on `AgentRunner.ComputerUsed` (first `computer` tool call of a run), hidden
  when the run ends or Glint closes.
- `Services/HotkeyListener.cs` — `RegisterHotKey` Ctrl+Shift+H on a dedicated thread;
  the same thread hosts a `WH_KEYBOARD_LL` hook: while the computer-use frame is up,
  a real-keyboard Esc fires `EscapePressed` and is swallowed (injected keys pass
  through untouched).
- `Services/AgentRunner.cs` — tool-calling loop; persistent session history (`BeginSession`),
  rolls back history on cancel/failure. Tool results carrying an `ImageAttachment`
  (screenshots) are followed by a multimodal user message — tool messages are text-only
  on the wire (`ChatMessage.UserContent` + `ImageAttachment` in `LlmClient.cs`).
  Round budget `MaxRounds` (default 64, init property); exhausting it — or detecting a
  stuck loop (3 identical turns in a row) — triggers a tool-less wrap-up call so the
  user always gets a real report, never just "tool-round limit reached".
- `Services/LlmClient.cs` — SSE streaming chat + incremental tool-call assembly;
  multipart (text + image_url) message content.
- `Services/ComputerUse.cs` — computer use: GDI screen capture → hand-rolled PNG
  encoder (no packages), `SendInput` mouse/keyboard injection, window
  enumeration/focus. Pure physical-pixel virtual-desktop space; dependency-free
  (compiles into standalone test harnesses).
- `Services/BuiltinTools.cs` — the 11 tools (incl. `computer`: screenshot, click/drag/
  scroll, type, key/hotkey, list/focus windows — 13 actions behind one tool; and
  `web_search`: DuckDuckGo html + retry + Instant-Answer-API fallback, or a self-hosted
  SearXNG via `GLINT_SEARXNG_URL` — selected per call with `provider` or app-wide via
  `GLINT_SEARCH_PROVIDER`; no API keys; Bing deliberately absent — it serves bot-filler
  results).
- `Services/OpenCodeEndpoint.cs` — endpoint resolution: OpenCode config (`~/.config/opencode/
  opencode.jsonc`, provider `basalt`) → env overrides `GLINT_BASE_URL` / `GLINT_API_KEY` /
  `GLINT_MODEL` / `GLINT_WORKDIR` → fallback `http://127.0.0.1:8080/v1`.
- `App.axaml` — global styles (kills the Fluent TextBox focus/pointerover border).

## Build & run

```powershell
dotnet build -c Release        # exe: bin\Release\net10.0-windows10.0.26100.0\Glint.exe
```

Kill the running instance **before rebuilding** (it locks the exe):
`Get-Process Glint | Stop-Process -Force`. The app is headless until the hotkey is pressed.

**After finishing any task: always kill the running instance and relaunch the freshly
built exe** so what's resident is always the latest build. Relaunch detached:
`Start-Process bin\Release\net10.0-windows10.0.26100.0\Glint.exe`.

## Product rules (do not regress)

- Exactly **one session at a time**: every Ctrl+Shift+H invocation cancels any run and
  closes the session (`App.CloseGlint`, generation counter `_sessionGen` guards stale runs).
- **Closing Glint is one path** (`App.CloseGlint`): Esc or click-away on the prompt bar,
  Esc/right-click on the top window, Esc/✕ on the session window — and the hotkey's clean
  slate — all cancel any run in flight (**model request included**), wipe the session and
  hide every window plus the computer-use frame. While the frame is up, a real-keyboard
  Esc anywhere routes here too (the agent's injected Esc presses don't). A window hiding
  through a close action always means Glint closed and nothing is left alive; only a live
  session's internal transitions (bar → overlay → session window) hide without closing.
- **No Windows toasts** — the top window is the report surface; no registry entries, no logs,
  no temp files, no history (zero traces; everything dies with the process).
- Continuation runs happen **only inside the session window** (no overlay, no card).
- All windows share width 820; UI font sizes were bumped ×1.25 — keep proportions consistent.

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

The `computer` tool gives the agent eyes and hands on the desktop:

- **Coordinates** are physical pixels of the virtual desktop (origin may be negative
  for side monitors). `Program.cs` forces Per-Monitor-V2 DPI awareness at startup —
  don't remove it; capture, clicks and window rects all depend on one consistent space.
- **Screenshots** are captured with GDI BitBlt, box-downscaled to ≤1600 px and encoded
  with the hand-rolled PNG encoder in `ComputerUse.cs` (no packages — and remember:
  a PNG chunk's length field is the *data* byte count only, not type+data). The scale
  factor back to screen pixels is reported in the tool result so the model can map
  image coords → click coords.
- **Glint's own windows** (prompt bar, overlay, session window) are marked
  `WDA_EXCLUDEFROMCAPTURE` on `Opened` — keep those hooks, otherwise the agent sees
  its own UI in every screenshot. The computer-use frame gets the same treatment
  (at creation) — the agent must never see its own indicator.
- **The blue frame** (`ComputerUseFrame`) shows from the first `computer` tool call
  until the run ends/Glint closes. It must stay click-through and
  never steal focus, or the agent's typing/clicks land on the wrong window.
- **Esc is the interrupt while in computer use**: with the frame up, a real-keyboard
  Esc runs `App.CloseGlint` (run + model request killed, frame down) and is swallowed,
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

- Headless checks: enumerate windows per-PID + inject keys via `keybd_event` (pwsh 7).
  Synthetic input focus is flaky (Windows foreground lock); physical hotkeys always work.
- Service-level E2E without the UI: a temp console project with a `ProjectReference`
  to `Glint.csproj` can drive `AgentRunner` + `BuiltinTools` + `LlmClient` directly
  against the local endpoint (used to validate computer use: screenshot → vision →
  answer). `ComputerUse.cs` is dependency-free, so it also compiles into a standalone
  harness for capture/input unit checks.
- Screenshots (BitBlt + System.Drawing) require **Windows PowerShell 5.1**; its Add-Type
  compiler is C#5 (no `out uint`, no string interpolation). pwsh 7 lacks System.Drawing refs.
- Endpoint: local Basalt server on `127.0.0.1:8080` (model `qwen4-35b-a3b`). Its KV pool is
  elastic — `--max-context` is a ceiling, not a reservation, so context size costs nothing idle.
- DuckDuckGo rate-limits burst queries (HTTP 202 anomaly pages); the tool retries once and
  falls back to the Instant Answer API before reporting failure.