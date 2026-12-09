# Glint

Glint is a Windows tray agent for quick tasks. Press **Ctrl+Shift+H** from anywhere, give it a prompt, and watch the answer stream in a compact card at the top of your screen. Open the card to continue the conversation in the same window.

Use your own OpenAI-compatible model, either on your machine or through a hosted provider. Glint can work with files, run PowerShell, search the web, and interact with your desktop. A separate CLI brings the same agent to scripts and terminals.

![An example Glint conversation with a Markdown reply and a follow-up composer](Assets/glint-session.png)

## Get started

You'll need a Windows desktop, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), and an OpenAI-compatible endpoint. Choose a model that supports tool calling for agent tasks and image input for desktop screenshots.

From the repository root, build and launch the tray app:

```powershell
dotnet build -c Release
Start-Process .\bin\Release\net10.0-windows10.0.26100.0\Glint.exe
```

1. Right-click Glint in the system tray and open **Settings**.
2. In **Providers**, add **Local**, **OpenRouter**, or a **Custom** OpenAI-compatible provider. Enter the API base URL, such as `http://127.0.0.1:8080/v1`, and an API key if the provider requires one.
3. In **Models**, add a model using the exact API model ID your provider expects. Choose **Set as default** and **Save changes**.
4. Press **Ctrl+Shift+H**, type a prompt, and press **Enter**.

For a loopback provider, you can add a **Launch command** in Windows Command Prompt syntax. When Glint detects that the provider is offline, it asks before running the command, then waits for a successful response from the provider's `/models` route. The tray can also start the selected provider and stop a process Glint launched.

To start Glint automatically at sign-in, open `shell:startup` with **Win+R** and place a shortcut to the built `Glint.exe` there.

## The prompt window

| Shortcut or action | What it does |
| --- | --- |
| **Ctrl+Shift+H** | Open a fresh prompt from anywhere. |
| **Enter** / **Shift+Enter** | Send the prompt or insert a line break. Both composers grow as you type. |
| **Ctrl+V** | Paste clipboard text into the prompt, or attach a clipboard image. |
| **Attach** | Pick image or text files. Click an attachment to remove it before sending. |
| **Ctrl+Tab** | Cycle through configured models and save the selection for future sessions and CLI runs. The current conversation uses it on the next request. |
| **Click the card** | Expand the conversation, including while a reply is streaming. |
| **Drag / double-click the header** | Move the expanded window or dock it at the top. An active request continues while docked. |
| **Ctrl+N** | Start a new conversation in the same window. |
| **Esc** | Stop the active request or close an idle session. |

Prefix a prompt with `!`, `!!`, or `!!!` to request medium, high, or max reasoning effort. The default is low. Type `$` first to run a PowerShell command directly and include its output in the conversation.

Both composers accept up to four attachments per message. Images can be PNG, JPEG, WebP, or GIF, up to 5 MB each, and require a model that supports image input. UTF-8 text files can be up to 64 KB each. Attachments are sent to the selected model endpoint when you submit and stay in the in-memory conversation for follow-ups. You can also send attachments with an empty prompt.

Open a run's action count in the conversation to see the tools Glint used, short results, and any failures or interrupted steps. Each run keeps its activity in the conversation, including after cancellation.

## Command line

The solution also builds `Glint.Cli.exe`, a console executable with the same model settings and agent tools. Answers go to stdout and progress goes to stderr.

```powershell
$glint = '.\Glint.Cli\bin\Release\net10.0-windows10.0.26100.0\Glint.Cli.exe'
& $glint --quiet --workdir . "Summarize this repository"
"Suggest a test plan for these changes" | & $glint --stream -
& $glint --help
```

Use `--effort low|medium|high|max` to set reasoning effort, `--max-rounds N` to bound tool rounds, and `--debug` or `--log <path>` to record a session. **Ctrl+C** cancels a run. Exit codes are `0` for success, `1` for a run error, `2` for a usage error, and `130` for cancellation.

### Environment configuration

**Use automatic** in **Settings → Models** selects the OpenCode model and provider when available, with a fallback base URL of `http://127.0.0.1:8080/v1`.

| Variable | Purpose |
| --- | --- |
| `GLINT_BASE_URL` | Override the automatic API base URL. |
| `GLINT_MODEL` | Override the automatic API model ID. |
| `GLINT_API_KEY` | Supply a bearer token in automatic mode. |
| `GLINT_WORKDIR` | Set a default working directory. `--workdir` takes precedence. |
| `GLINT_DEBUG` / `GLINT_LOG` | Enable debug logs or choose the log path. |
| `GLINT_SEARCH_PROVIDER` / `GLINT_SEARXNG_URL` | Select `duckduckgo` or `searxng` for web search. For SearXNG, use an instance with JSON search enabled. |

## Tools and data

- **Files and shell.** Glint can list, search, read, and edit files, open paths, and run PowerShell. These tools run with your Windows account's permissions. The working directory is the starting location for relative paths.
- **Web.** Glint can fetch URLs and search with DuckDuckGo or a self-hosted SearXNG instance.
- **Desktop.** Glint can capture the desktop, a window's visible bounds, or a region. It can click, draw continuous strokes, drag, scroll, type, and switch windows. A blue frame indicates desktop control in the tray app. Press **Esc** to interrupt it. Windows limits injected input on elevated windows and the secure desktop.

For quicker screenshots on high-resolution displays, use `{"action":"screenshot","window":"Paint"}` or `{"action":"screenshot","foreground":true}`. Glint captures the visible area within the window bounds. Use `max_dimension` to request a smaller image when you need less detail.

The `computer` tool uses physical screen pixels. For a continuous stroke in Paint, select a brush, take a screenshot, and pass canvas points to `mouse_path`. Choose points inside the canvas using the screenshot's coordinate mapping. For example, this traces a triangle if all three points are on the canvas.

```json
{"action":"mouse_path","button":"left","duration_ms":900,"points":[{"x":420,"y":340},{"x":510,"y":490},{"x":330,"y":490},{"x":420,"y":340}]}
```

Each path takes 2–128 points. Glint holds the selected button for one path and releases it at the end or on cancellation. Omit `button` to move without pressing. Use `drag` for a two-point gesture, `mouse_position` to read the cursor, or `screenshot` with `region: {"x":330,"y":340,"width":200,"height":170}` to verify the result up close.
- **Model requests.** The selected endpoint receives the conversation and relevant tool results, which may include file contents, shell output, or screenshots. Choose a provider appropriate for that data.
- **Persistence.** Conversation history stays in memory. Settings live in `%APPDATA%\Glint\settings.json`, with API keys encrypted for the current Windows user. Explicit memory notes go to `%APPDATA%\Glint\memory.md`. Opt-in debug logs can contain prompts, model output, and tool arguments and results. The default log directory is `%TEMP%\Glint`.

## Repository layout

| Path | Contents |
| --- | --- |
| [Glint.slnx](Glint.slnx) | Solution for the Windows tray app and CLI. |
| [Windows/](Windows/) | Avalonia views, session window, and Markdown renderer. |
| [Services/](Services/) | Model client, agent loop, tooling, settings, and logging. |
| [Glint.Cli/](Glint.Cli/) | Console entry point. |
| [AGENTS.md](AGENTS.md) | Architecture notes and development workflow. |
