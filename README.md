# Glint

A tiny always-resident agent for Windows: press **Ctrl+Shift+H**, type a prompt,
and a local LLM runs it with real tools — then reports back in a small
always-on-top card at the top of the screen.

- **Ctrl+Shift+H** → a slick prompt bar appears top-most, centered on the screen.
  Every invocation destroys the current session — Glint keeps exactly
  **one session at a time**.
- **↵** runs the agent. A minimal, rounded, always-on-top window (top-center)
  shows a pulsing dot, cross-fading status lines and the tail of the model's
  streaming output.
- **Esc** closes the bar. **Ctrl+Shift+H again while running** cancels the run.
- When done, that same top window turns into a **summary card** — no toasts.
  **Click it** to open the session window: the full response on top, an empty
  prompt box at the bottom (drag the window around by its background or
  header). Type a follow-up and press **↵**: the session continues entirely
  inside that window — status and the reply stream right in the transcript.
  The card stays until clicked, **right-clicked** (dismisses the card and
  wipes the session), or replaced by the next Ctrl+Shift+H.
- Results render as **markdown** — headings, **bold**, `code`, lists, tables,
  links — in both the summary card and the session window.
- **No traces**: no logs, no temp files, no history, no registry entries.
  Everything lives in memory and dies with the process.

## Model endpoint

By default Glint runs on **Qwen4 35B A3B (Basalt)**, resolved at startup
from OpenCode's configuration:

- `~/.config/opencode/opencode.json(c)` → provider `basalt` → `options.baseURL`
- `~/.local/share/opencode/auth.json` → API key (if any)
- fallback: `http://127.0.0.1:8080/v1`

Overrides (environment variables):

| Variable             | Purpose                        |
|----------------------|--------------------------------|
| `GLINT_BASE_URL` | OpenAI-compatible base URL     |
| `GLINT_API_KEY`  | Bearer token                   |
| `GLINT_MODEL`    | Model id (default `qwen4-35b-a3b`) |
| `GLINT_WORKDIR`  | Agent working directory        |

You can also pass a starting directory as the first CLI argument:
`Glint.exe D:\dev\myproject`

## Tools

The agent has the typical local coding / computer-use harness tools:

`list_directory`, `read_file`, `write_file`, `edit_file`, `glob`, `search`
(regex), `run_shell` (PowerShell, with timeout), `fetch_url`,
`web_search` (DuckDuckGo or a self-hosted SearXNG — no API keys), `open_path`,
`computer`.

Relative paths resolve against the working directory (default: your user
profile). Tool output is truncated to keep the context small. Note that
`run_shell` and `write_file` are **not sandboxed** — the agent can modify your
system; use judgment with prompts.

## Computer use

The `computer` tool lets the agent **see and drive your desktop** (your model
endpoint must accept image input — the default Basalt model does):

- **`screenshot`** — captures the screen; the image is sent to the model,
  which reports the scale factor so it can map what it sees onto click
  coordinates. Glint's own windows are excluded from captures.
- **Mouse** — `click`, `double_click`, `right_click`, `middle_click`,
  `mouse_move`, `drag`, `scroll` at physical screen pixels (multi-monitor:
  the whole virtual desktop).
- **Keyboard** — `type` (any Unicode text; newlines become Enter presses),
  `key` (`enter`, `esc`, `f5`, … — combinations like `ctrl+a` also work),
  `hotkey` (`ctrl+s`, `alt+tab`, `win+d`, …).
- **Windows** — `list_windows` and `focus_window` (bring a window to the
  front by title). `screenshot` with a `window` argument captures just that
  window at full resolution — use it to verify what was typed up close.

Typical GUI task loop: screenshot → act → screenshot again to verify.
Injected input follows Windows rules: it cannot reach UAC prompts, the
secure desktop or elevated (admin) windows, and Ctrl+Alt+Del can't be
injected at all.

## Web search: SearXNG provider

`web_search` runs on **DuckDuckGo** by default — keyless, nothing to set up.
It can instead run on a self-hosted [SearXNG](https://docs.searxng.org)
instance: free, no account, no API key. Glint then queries
`GET /search?q=…&format=json` on your instance and returns the same
title/link/snippet results (up to 5).

Setup (only if you want the SearXNG provider):

1. **Run a SearXNG instance**, e.g. with Docker:

   ```powershell
   docker run -d --name searxng -p 127.0.0.1:8888:8080 searxng/searxng
   ```

2. **Enable the JSON format** — in SearXNG's `settings.yml`:

   ```yaml
   search:
     formats: [html, json]
   ```

   then restart SearXNG. Without `json` in `formats` the JSON endpoint
   answers HTTP 403, and Glint reports that explicitly.

3. **Check it can search with your VPN on** — SearXNG reaches its search
   engines over the same network path as everything else, so test while the
   VPN is connected:

   ```powershell
   curl.exe "http://127.0.0.1:8888/search?q=test&format=json"
   ```

   The reply should be JSON with a non-empty `results` array.

4. **Select the provider** — environment variables (no keys anywhere):

   | Variable                | Meaning                                              |
   |-------------------------|------------------------------------------------------|
   | `GLINT_SEARCH_PROVIDER` | `searxng` → default provider (default: duckduckgo)   |
   | `GLINT_SEARXNG_URL`     | Instance base URL (default `http://127.0.0.1:8888`)  |

   The agent can also pick the provider per call with the `provider`
   argument (`duckduckgo` or `searxng`). If the selected provider is down,
   slow, or misconfigured, `web_search` fails with a clear error instead of
   silently switching providers.

## Build & run

Requires the .NET 10 SDK.

```powershell
cd Glint
dotnet build -c Release
dotnet run -c Release        # or run bin\Release\net10.0-windows10.0.26100.0\Glint.exe
```

The app runs hidden (no tray icon, no window) until the hotkey is pressed.
To use it after a reboot, add `Glint.exe` to your startup apps
(Settings → Apps → Startup).

## Notes

- If Ctrl+Shift+H is already taken by another app, Glint shows the warning
  in the top card at startup and the hotkey stays unregistered.
