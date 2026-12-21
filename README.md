# Glint

Glint is a tray and menu-bar agent for Windows and macOS. Press **Ctrl+Alt+Shift+G** from anywhere, give it a prompt, and watch the answer stream in a compact card at the top of your screen. Open the card to continue the conversation in the same window.

Use your own OpenAI-compatible model, either on your machine or through a hosted provider. Glint can work with files, run shell commands, search the web, and interact with your desktop. A separate CLI brings the same agent to scripts and terminals.

![An example Glint conversation with a Markdown reply and a follow-up composer](Assets/glint-session.png)

## Get started

Download the ZIP for your platform and processor from [GitHub Releases](https://github.com/keebus/Glint/releases/latest). Each download includes the .NET runtime. Choose an OpenAI-compatible model that supports tool calling for agent tasks and image input for desktop screenshots.

- **Windows x64.** Extract the ZIP and open `Glint.exe`.
- **macOS 14 or later.** Choose `osx-arm64` for Apple silicon or `osx-x64` for Intel. Extract the ZIP, move `Glint.app` to **Applications**, and open it. If Gatekeeper blocks the ad-hoc signed bundle, try opening it once, then use **System Settings → Privacy & Security → Open Anyway**.

1. Open **Settings** from Glint’s tray or menu-bar icon.
2. In **Providers**, add **Local**, **OpenRouter**, or a **Custom** OpenAI-compatible provider. Enter the API base URL, such as `http://127.0.0.1:8080/v1`, and an API key if the provider requires one.
3. Select **Find models**, pick an ID, and choose **Add model**. If your provider does not list models, enter its exact API model ID in **Models**. Choose **Set as default** and **Save changes**.
4. Press **Ctrl+Alt+Shift+G**, type a prompt, and press **Enter**.

For a loopback provider, you can add a **Launch command** in Command Prompt syntax on Windows or zsh syntax on macOS. When Glint detects that the provider is offline, it asks before running the command, then waits for a successful response from the provider's `/models` route. The menu can also start the selected provider and stop a process Glint launched.

To start Glint automatically at sign-in, add a shortcut to `Glint.exe` in `shell:startup` on Windows or add `Glint.app` in **System Settings → General → Login Items & Extensions** on macOS.

## The prompt window

| Shortcut or action | What it does |
| --- | --- |
| **Ctrl+Alt+Shift+G** | Open a fresh prompt from anywhere. |
| **Enter** / **Shift+Enter** | Send the prompt or insert a line break. Both composers grow as you type. |
| **Ctrl+V** / **⌘V** | Paste clipboard text into the prompt, or attach a clipboard image. |
| **Attach** | Pick image or text files. Click an attachment to remove it before sending. |
| **Ctrl+Tab** | Cycle through configured models and save the selection for future sessions and CLI runs. The current conversation uses it on the next request. |
| **Click the card** | Expand the conversation, including while a reply is streaming. |
| **Drag / double-click the header** | Move the expanded window or dock it at the top. An active request continues while docked. |
| **Ctrl+N** / **⌘N** | Start a new conversation in the same window. |
| **Esc** | Stop the active request or close an idle session. |
| **Stop** | Cancel the current run while keeping the conversation open. |
| **↓ Latest** | Jump back to the newest message after scrolling up. |
| **Copy reply** / **Copy** | Copy one reply or the conversation as Markdown. |

Press **F1–F5** in either prompt editor to select a thinking level. In **Settings → Models**, edit the five effort names your provider expects and choose a default for each model. The built-in names are `low`, `medium`, `high`, `xhigh`, and `max`. Each leading `!` steps up one level from the current selection, stopping at F5. New conversations start at the model's default, and the selected level carries over to follow-ups. Type `$` first to run a command directly and include its output in the conversation. Glint uses PowerShell on Windows and zsh on macOS.

Both composers accept up to four attachments per message. Images can be PNG, JPEG, WebP, or GIF, up to 5 MB each. UTF-8 text files can be up to 64 KB each. Attachments stay in the in-memory conversation for follow-ups. You can also send attachments with an empty prompt.

While a task is running, press **Enter** in the conversation to steer it before the next model turn. Press **Ctrl+Enter** or **Cmd+Enter** to queue a separate follow-up. Pending messages appear above the composer. Queued messages run in order, and you can remove one before it starts. A cancellation or failure pauses the queue. Use **Run next** to resume it.

Open a run's action count in the conversation to see the tools Glint used, short results, and any failures or interrupted steps. Each run keeps its activity in the conversation, including after cancellation.

In **Settings → Voice**, enable **Read completed summaries aloud**, choose a voice model, and set the speech rate. Darian Pico, Nano, Clear, and Kokoro run on the CPU. Glint reads the result summary when a task finishes with its window collapsed. When Glint asks the model to condense a longer reply, voice mode uses a short, conversational summary without punctuation or formatting. Opening or closing the card stops the audio. [Darian Voice](https://github.com/AustinAWay/Darian-Voice) · [Kokoro](https://huggingface.co/hexgrad/Kokoro-82M)

Glint downloads the selected voice to its `voice` folder the first time it needs to speak. Pico needs about 128 KiB, Nano and Clear each need less than 1 MB, and Kokoro needs about 140–150 MB including its runtime. Later playback runs offline and keeps the synthesized audio in memory. [Kokoro CPU packages](https://k2-fsa.github.io/sherpa/onnx/tts/pretrained_models/kokoro.html)

Glint compacts long conversations automatically, the way Codex and OpenCode do: when the context approaches the model's declared maximum size, older conversation is replaced by a summary written by the model (goal, progress and decisions, constraints, key files and data, next steps), and the most recent exchanges stay verbatim beside it so work continues seamlessly — including in the middle of a long tool-using or computer-use run. The size Glint compacts against is always a declared one: `--context-tokens` on the CLI, the per-model **Declared context** value in Settings → Models, an OpenCode `limit` for the automatic endpoint, `GLINT_CONTEXT_TOKENS`, or what the endpoint itself reports in its model metadata. If nothing declares a size, Glint does not guess one; it still compacts once and retries if the provider rejects a request as too long. Compaction changes only what the model sees — your on-screen conversation is untouched. Progress shows “Compacting context…” while it runs.

## Model specialists

Open **Settings → Specialists** to turn model delegation on or off and see the models available for handoffs. Select a specialist to edit it, or use **Manage models** and fill in **Delegated specialty** to add one. Glint's planner waits for the specialist's answer before continuing. Start the specialist's provider before delegating to it. Each specialist receives the focused task and any images the planner explicitly includes.

Clear **Accepts images and screenshots** for a text-only model. Its requests carry attachment names and screenshot metadata as text. It can ask an image-capable specialist to inspect the current run's attached images or latest desktop screenshot.

### Dexter-1 and Basalt

Run the [Dexter server](https://github.com/Steelman-Labs/dexter#running-the-server) on a CUDA-capable Linux host or under WSL with CUDA, or on Apple silicon with MLX. In **Settings → Specialists**, turn on **Dexter‑1 0.8B** and enter its WebSocket URL, or choose **Use local address** for `ws://127.0.0.1:8765/ws`. Enter an API key if required and use **Test connection** to check the server before saving. Glint stores saved keys using the platform's credential protection and uses `GLINT_DEXTER_API_KEY` as a fallback. Glint streams frames of the target window to the server during a gesture. Use `wss://` for a remote server with TLS and keep `computer` enabled under **Tools**.

The planner can delegate a gesture such as “drag the volume slider to 75%” in a visible desktop or browser window. Glint waits while Dexter drives the mouse, then the planner can verify the result and continue. Keyboard input uses the `computer` tool. The desktop Esc interrupt cancels a running gesture.

Use a Basalt model as the planner by adding its OpenAI-compatible `/v1` endpoint under **Providers**. Enable Basalt vision for an image-capable planner or specialist. Dexter runs alongside Basalt through its own server. Native Basalt hosting would need a model adapter for Dexter's action heads and its streaming protocol. [Basalt model support](https://github.com/jesdga95/basalt#models) · [Dexter-1 model card](https://huggingface.co/SteelmanLabs/Dexter-1-0.8B)

## Scheduled prompts

Ask the desktop app to run a prompt once (“In 10 minutes, check whether the build finished”) or on a fixed interval (“Every hour, check whether the build finished”). Glint runs one prompt at a time. A due prompt waits for the current run to finish, then continues in the conversation that scheduled it if that conversation is still expanded. Otherwise, Glint opens a new compact card.

Ask “List my timers” or “Cancel the build timer” from any desktop conversation. Cancelling removes future runs, including a tick still waiting to start. Repeating timers keep their original cadence and run once for missed ticks. The timer list stays in memory until Glint quits.

Timers wait while the prompt bar is open so a draft or file picker stays intact. Scheduled text always goes to the model, including text beginning with `$`. Direct shell mode belongs to the interactive composer.

## Skills

Open **Settings → Skills** to browse the root skills and preview your saved instructions. Ask “Create a skill called `review-notes` that ...” to save a workflow, or “Delete the skill `review-notes`” to remove it. Mention a skill by name or describe the task it handles to use it. Keep **read_file** enabled under **Tools** so the planner can load it.

Glint stores user skills as Markdown under `%APPDATA%\Glint\skills` on Windows and `~/Library/Application Support/Glint/skills` on macOS. On Windows with CUDA-enabled WSL, `Scripts\Start-Dexter.ps1` starts the local Dexter sidecar from a Glint checkout.

## Google services

Glint can search Gmail and read threads with the read-only `gmail` tool. In **Settings → Tools**, scroll to **Google services**, click **Connect Gmail**, and approve access in your browser. The desktop app and CLI share the connection. Ask Glint “Find Gmail threads from the last week about invoices and summarize the latest one.”

If the button says **Import OAuth client**, this build needs a one-time setup. For your own Google account, use **Personal mode** in Google Cloud, enable the Gmail API, and download a **Desktop app** client JSON. Import it in Glint to open Google sign-in. [Personal mode](https://support.google.com/cloud/answer/15544987) · [Gmail API setup](https://developers.google.com/workspace/gmail/api/quickstart/go#set_up_your_environment)

Use **Disconnect** to revoke access and remove the saved credentials. For an external project in Testing, Google expires the refresh token after seven days. Use **Reconnect Gmail** if authorization expires. [Google OAuth token expiration](https://developers.google.com/identity/protocols/oauth2#expiration)

Glint protects credentials with Windows DPAPI or macOS Keychain. Glint sends retrieved email text to the configured model endpoint, and opt-in debug logs can record that text.

## Command line

The CLI uses the same model settings and general-purpose agent tools. Scheduled prompts are available in the resident desktop app. Answers go to stdout and progress goes to stderr. On Windows, run `Glint.Cli.exe` from the extracted ZIP. On macOS, with the app installed in **Applications**, use `/Applications/Glint.app/Contents/MacOS/Glint.Cli`.

```powershell
$glint = '.\Glint.Cli.exe'
& $glint --quiet --workdir . "Summarize this repository"
"Suggest a test plan for these changes" | & $glint --stream -
& $glint --help
```

Use `--effort low|medium|high|xhigh|max` to select one of the model's five thinking levels. Each leading `!` steps up from the model's default when `--effort` is omitted. Use `--max-rounds N` to bound tool rounds and `--debug` or `--log <path>` to record a session. **Ctrl+C** cancels a run. Exit codes are `0` for success, `1` for a run error, `2` for a usage error, and `130` for cancellation.

### Environment configuration

**Use automatic** in **Settings → Models** selects the OpenCode model and provider when available, with a fallback base URL of `http://127.0.0.1:8080/v1`.

| Variable | Purpose |
| --- | --- |
| `GLINT_BASE_URL` | Override the automatic API base URL. |
| `GLINT_MODEL` | Override the automatic API model ID. |
| `GLINT_API_KEY` | Supply a bearer token in automatic mode. |
| `GLINT_CONTEXT_TOKENS` | Declare the model's maximum context size for automatic compaction. |
| `GLINT_DEXTER_API_KEY` | Supply a fallback bearer token when Dexter has no saved key. |
| `GLINT_WORKDIR` | Set a default working directory. `--workdir` takes precedence. |
| `GLINT_DATA_DIR` | Set an absolute directory for Glint settings, Google connection, skills and memory. `GLINT_MEMORY` can override the memory file separately. |
| `GLINT_DEBUG` / `GLINT_LOG` | Enable debug logs or choose the log path. |
| `GLINT_SEARCH_PROVIDER` / `GLINT_SEARXNG_URL` | Select `duckduckgo` or `searxng` for web search. For SearXNG, use an instance with JSON search enabled. |

## Tools and data

- **Files and shell.** Glint can list, search, read, and edit files, open paths, and run shell commands with your account's permissions. The working directory is the starting location for relative paths.
- **Web.** Glint can fetch URLs and search with DuckDuckGo or a self-hosted SearXNG instance.
- **Desktop.** Glint can capture the desktop, a window's visible bounds, or a region. It can click, draw continuous strokes, drag, scroll, type, and switch windows. A blue frame indicates desktop control. Press **Esc** to interrupt it. macOS requires **Screen & System Audio Recording** for captures and **Accessibility** for input and the global Esc interrupt. Windows limits injected input on elevated windows and the secure desktop.

For quicker screenshots on high-resolution displays, use `{"action":"screenshot","window":"Paint"}` or `{"action":"screenshot","foreground":true}`. Glint captures the visible area within the window bounds. Use `max_dimension` to request a smaller image when you need less detail.

The `computer` tool uses physical screen pixels on Windows and desktop points on macOS. For a continuous stroke in a drawing app, select a brush, take a screenshot, and pass canvas points to `mouse_path`. Choose points inside the canvas using the screenshot's coordinate mapping. This traces a triangle if all three points are on the canvas.

```json
{"action":"mouse_path","button":"left","duration_ms":900,"points":[{"x":420,"y":340},{"x":510,"y":490},{"x":330,"y":490},{"x":420,"y":340}]}
```

Each path takes 2–128 points. Glint holds the selected button for one path and releases it at the end or on cancellation. Omit `button` to move without pressing. Use `drag` for a two-point gesture, `mouse_position` to read the cursor, or `screenshot` with `region: {"x":330,"y":340,"width":200,"height":170}` to verify the result up close.
- **Model requests.** The selected endpoint receives the conversation and relevant tool results, which may include file contents, shell output, or screenshots. Choose a provider appropriate for that data.
- **Persistence.** Conversation history stays in memory. Settings and saved notes live in `%APPDATA%\Glint` on Windows and `~/Library/Application Support/Glint` on macOS. API keys use Windows DPAPI or macOS Keychain. Opt-in debug logs can contain prompts, model output, and tool arguments and results. Glint stores them under the operating system’s temporary directory.

## Build from source

To enable one-click Gmail sign-in, supply Glint's Desktop OAuth client JSON via the `GlintGoogleOAuthClientFile` build property. The release workflow reads its two clients from `GLINT_GOOGLE_OAUTH_WINDOWS_JSON` and `GLINT_GOOGLE_OAUTH_MACOS_JSON`. The JSON ships inside the app, so use a Desktop client registered for Glint in a Google Cloud project that enables Gmail and is approved for the requested scope. [Google verification requirements](https://support.google.com/cloud/answer/13464321)

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). On macOS, also install the Xcode command line tools.

- **Windows.** Install LLVM Clang and the Visual Studio C++ Build Tools with a Windows SDK to build the included Darian engine. Run `dotnet build -c Release -m:1`, then open `bin\Release\net10.0\Glint.exe`.
- **macOS.** Run `dotnet build -c Release -m:1`, then run `./bin/Release/net10.0/Glint`. To produce a self-contained app bundle and ZIP, run `bash Mac/package.sh v0.4.0 osx-arm64` on Apple silicon or use `osx-x64` on an Intel Mac.

## Run the checks

After a Release build, run `dotnet run --project Glint.Tests -c Release --no-build` for offline service checks. They use a temporary profile, disposable files and scripted model replies.

On Windows, append `-- --ui` for Avalonia control checks. Run `pwsh -File Scripts/Test-ContextCompaction.ps1` with Python on PATH for end-to-end CLI checks against a loopback server.

## Repository layout

| Path | Contents |
| --- | --- |
| [Glint.slnx](Glint.slnx) | Solution for the desktop app and CLI. |
| [Windows/](Windows/) | Avalonia views, session window, and Markdown renderer. |
| [Services/](Services/) | Model client, agent loop, tooling, settings, and logging. |
| [Glint.Cli/](Glint.Cli/) | Console entry point. |
| [Glint.Tests/](Glint.Tests/) | Offline service and desktop checks. |
| [Mac/](Mac/) | Native macOS desktop tools and app bundle packaging. |
| [AGENTS.md](AGENTS.md) | Architecture notes and development workflow. |
