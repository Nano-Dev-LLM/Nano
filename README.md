# Nano (NanoSky) — Cross-Platform .NET 10 MAUI, Linux & JavaScript AI Agent

**NanoSky** is a lightweight, low-CPU, cross-platform desktop & mobile AI agent built with **.NET 10 MAUI + HTML5/CSS3/JavaScript** (`NanoSky.Maui`), a native **Linux desktop host** (`NanoSky.Linux`), and a pure platform-independent core (`NanoSky.Core`).

---

## Supported Operating Systems

- **Windows 10/11** (`net10.0-windows10.0.19041.0`) — Frameless draggable capsule (`SetBorderAndTitleBar(false, false)`), full native desktop automation (COM UIA3 + Win32 + WinRT JPEG capture + pure managed `ImageOverlayDrawer` + `winmm` mic & 24 kHz live audio + on-demand takeover hooks + `Ctrl+Shift+Space` hotkey + DPAPI encryption + zero WPF/WinForms).
- **macOS (Mac Catalyst)** (`net10.0-maccatalyst`) — Hidden titlebar (`UITitlebarTitleVisibility.Hidden`, unified compact toolbar) with JS-driven dragging, `screencapture`, System Events input (`osascript`), `pbcopy` clipboard, `open` app/URL launcher, window minimize, and AES-256-GCM secret protection (`0600` key file).
- **Linux** (`NanoSky.Linux`, `net10.0`) — Native desktop host sharing `NanoSky.Core` and the exact same `WebUI/` assets over loopback HTTP + WebSocket in a compact Chromium `--app` window. Uses `xrandr` (displays), `scrot`/`import`/`gnome-screenshot` (capture), `xdotool` (mouse/click/drag/scroll/keys/type/window drag/resize/minimize), `xclip`/`xsel`/`wl-copy` (clipboard), `xdg-open` (browser/files), optional `arecord`/`aplay` (voice), and AES-256-GCM `0600` secret protection.
- **Android** (`net10.0-android`, API 24+) & **iOS** (`net10.0-ios`, 15.0+) — Full Chat/Streaming AI, frameless icon-first JS UI, 4 themes, 85%-opacity modals, Male/Female 6-accent Web Speech voice, approvals, history, plus native Android display info, clipboard copy, and URL launching. (Cross-app mouse/screen injection is restricted by mobile OS sandboxes.)

---

## UI Highlights

- **Crisp smoked-obsidian & liquid-glass theme (`96%` floating / `85%` flyout opacity)**: Frosted dark obsidian glass shell with 1px specular bevel rims, liquid-glass pill docks/tabs, glowing status indicators, darker theme-matched **`WinBorderHex`** (`#04060A` midnight, `#030605` emerald, `#0D1017` nord, `#94A3B8` light), and native OS window opacity (`96%` capsule `alpha=245`/`Alpha=0.96`, `85%` flyout `alpha=217`/`Alpha=0.85`) without double-compounding.
- **Right-aligned, theme-neutral window controls & frameless draggable windows**: Minimize (`─`), Expand/Restore, and Close (`×`) sit on the **right** side of the capsule, drawers, inline modals, native MAUI flyouts, and Linux `/flyout` using neutral smoked-obsidian/glass styling (zero macOS red/yellow/green dots; native Mac Catalyst `standardWindowButton:` controls are hidden). OS title/caption bars are removed on Windows (`SetBorderAndTitleBar(false, false)` + Win32 style strip), hidden on macOS (`UIWindowScene.Titlebar` hidden), and stripped on Linux X11 (`_MOTIF_WM_HINTS` on both `NanoSky` and `NanoSky Flyout` in isolated `ui-flyout-profile`).
- **Ultra-compact, icon-first & tight control-anchored tooltips**: Tight **`380×74`** 2-row floating capsule using crisp inline SVG vector icons with custom `#ns-tooltip` popovers anchored `~3px` from the hovered/focused control (replacing distant OS tooltips).
- **Auto-fitting (`<= 800×600`) Draw, Annotation, Message, Confirmation & Input flyouts**: Confirm, Input, Annotation, Message, and Inspect open as separate frameless 85%-opacity MAUI `Window`s on Windows & Mac Catalyst with **zero extra WebView2 process**, and as standalone draggable `/flyout` Chromium windows on Linux (including an interactive **Pen / Box / Arrow Draw & Annotate Pad**), auto-sizing cleanly to content up to **`800×600`** with automatic scrollbars on overflow.
- **5-tab Settings (`560×495`) with opt-in MCP Tools & Vector DB**: Tabs — **Chat API**, **Streaming**, **Voice**, **General**, and **MCP & DB** (pinned Save/Test/Voice footer, live green dot on active API/tools modes, and one-click local Ollama model discovery `↻` via `/api/tags`). MCP servers (Stdio JSON-RPC 2.0 + Streamable HTTP/SSE) and Vector DB / RAG stores (`localjson`, Qdrant, Chroma, Pinecone, Custom HTTP) are **strictly opt-in** — zero subprocesses, HTTP calls, disk I/O, extra tool schemas, or RAG prompts unless enabled by the user.
- **Taskbar multi-window restore & formatted line-number code insertion**: Parses requests like `"restore first visual studio from the right"` (including common typos) across Windows taskbar thumbnails/windows, macOS Dock windows, and Linux `wmctrl`/`xdotool` windows ordered left-to-right. Inserts multi-line indented code at exact line numbers (`Ctrl+G` → `Home`/`Enter`/`Up` → clipboard paste → `Ctrl+K, Ctrl+D` / `Shift+Alt+F` Format Document) via `CodeFormatter` and `KeyCombo.TryParseSequence`.
- **Single-emit completion, hardware mic suppression & English-locked TTS**: Eliminates repeated responses after task completion across Chat (`ChatStreamSession`), Live (`_liveCompletionDelivered`, `GeminiLiveClient` skipping `thought: true` parts, `OpenAiRealtimeClient` skipping post-`finish_task` `response.create`), `NanoSkyShellController` (`CollapseImmediateDuplicate` for `2×/3×/N×` repeats + `_lastTaskMessageNorm`), native audio drain cooldowns, `IMicCapture.SetSuppressed(true)`, and `nanosky-voice.js` (`4500ms` punctuation-normalized dedupe + English-only voice filtering).
- **Deterministic counted browser tab close & immediate stop**: Parses and executes commands like `"close last 3 tabs in chrome"` (`google chrome`, `3 last tabs`, etc.) deterministically against Chrome/Chromium/Edge/Firefox (`Ctrl+9`/`Ctrl+W` or `Cmd+9`/`Cmd+W`) and enforces exact close counts in `RepeatGuard` before stopping immediately.
- **4 curated low-CPU themes**: **Midnight Sky** (default), **Obsidian Emerald**, **Nordic Slate**, and **Daylight Pearl** — cycle instantly from the palette icon or pick in **Settings → General**.
- **Ultra-low CPU/GPU & RAM**: Zero `backdrop-filter: blur(...)`, zero `@keyframes`, reused locked `WinScreenCapture` BGRA buffer freed when idle (`TrimIdleBuffer`), `1280px`/`960px` capture caps, 1s idle-skipped Live frame loop, `20s` idle memory trim, lean Chromium flags (`--js-flags=--max-old-space-size=48`), and `ConserveMemory=9`.

---

## Build & Run

### 1. Run Automated Core, Parity, Theme & JS-Bridge Tests (No API Key Required)

```bash
dotnet build NanoSky.Core/NanoSky.Core.csproj -c Release
dotnet run --project Tests/NanoSky.Tests -c Release
```

### 2. Run on Linux (`NanoSky.Linux`)

```bash
dotnet run --project NanoSky.Linux -c Release
# Or publish a self-contained linux-x64 bundle:
chmod +x publish-linux.sh && ./publish-linux.sh
```

Headless / smoke-test mode: `dotnet run --project NanoSky.Linux -c Release -- --no-browser --port 18445`

Optional Linux desktop utilities: `xdotool` (automation & drag/resize), `scrot` or `imagemagick` (`import`, screen capture), `xclip`/`xsel`/`wl-copy` (clipboard), `alsa-utils` (`arecord`/`aplay`, native mic/audio).

### 3. Build Self-Contained Deployable Bundles (Windows / macOS / Android)

Requires the **.NET 10 SDK** and the .NET 10 MAUI workload for your OS:

```bash
dotnet workload update
dotnet workload install maui
```

By default, `NanoSky.Maui` targets your **current desktop OS** so Windows devs do **not** hit missing Android/Xcode SDK errors (pass `-p:IncludeMobileTargets=true` for Android/iOS targets). All projects share unified `<Version>2.0.0</Version>` / `<PackageVersion>2.0.0</PackageVersion>`.

#### Windows (Self-Contained Unpackaged Folder + Zip)
Double-click **`publish-windows.bat`**, or run:
```powershell
.\publish-windows.ps1              # win-x64 (default)
.\publish-windows.ps1 -Runtime win-arm64
```
Output: `dist\NanoSky-Windows-win-x64\NanoSky.Maui.exe` and `dist\NanoSky-Windows-win-x64.zip`.

#### macOS (Self-Contained Mac Catalyst `.app` Bundle)
```bash
chmod +x publish-macos.sh
./publish-macos.sh                 # maccatalyst-arm64 (default)
./publish-macos.sh maccatalyst-x64 # Intel Mac
```

#### Android / iOS
```bash
dotnet build NanoSky.Maui/NanoSky.Maui.csproj -p:IncludeMobileTargets=true -f net10.0-android -c Release
```

---

## Solution Architecture

```text
NanoSky.sln
├── NanoSky.Core/              # Pure net10.0 core (Windows, macOS, Linux, Android, iOS)
│   ├── Abstractions/          # Display, Capture, Input, Accessibility, Policy, Verifier, Voice, Popup, Mic, LiveAudio, Overlay, Annotation, InterruptGuard
│   ├── Models/                # LlmSettings (with Theme & UiThemes), IntegrationModels (MCP/VectorDB/Taskbar/Code), AgentState, RiskModels, VoiceModels, JsBridgeModels
│   ├── Safety/                # RiskAssessor (Delete/Remove/Money/Cart approval), CaptchaGuard, RepeatGuard (default single-shot close), ActionValidator (incl. insertcode), ApprovalManager, ActionVerifier, AgentStateMachine
│   └── Services/              # NanoSkyShellController (single-emit completion, taskbar restore, code insertion, opt-in MCP/RAG), McpClientService, VectorDbService, TaskbarCommandParser, CodeFormatter, KeyCombo (TryParseSequence), ImageOverlayDrawer, NotificationPolicy, LlmConfigStore, ConfigurableLlmClient, ChatStreamSession, GeminiLiveClient, OpenAiRealtimeClient, BrowserCommandParser & AppCommandParser, ScrollPlanner, ScreenSettle, UtteranceDetector, EchoFilter, LiveTools
├── NanoSky.Linux/             # Native Linux net10.0 desktop host (cached HTML, loopback HTTP+WS, standalone /flyout windows w/ right-aligned close & tight tooltips, lean Chrome flags, safe windowclose excluding NanoSky)
├── NanoSky.Maui/              # .NET 10 MAUI + Single-WebView JavaScript app (no WPF / no WinForms)
│   ├── App.xaml(.cs)          # Ultra-compact 380x74 desktop window defaults
│   ├── MainPage.xaml(.cs)     # Frameless rounded host (DWMWA_BORDER_COLOR + WebView2 DefaultBackgroundColor, Mac standardWindowButton hidden), DPI-aware dragging, flyout dispatch
│   ├── FlyoutWindowHost.cs    # Native zero-WebView flyout windows (Confirm/Input/Annotation/Message/Inspect, 85% opacity, right-aligned neutral close button)
│   ├── Services/              # PlatformServiceFactory
│   ├── Platforms/
│   │   ├── Windows/           # Win32 + WinRT capture (reused BGRA buffer, 1280px/960px caps, TrimIdleBuffer), COM UIA3 scanner (sorted taskbar icons + thumbnail items + FindWindows), EnumWindows WM_CLOSE excluding NanoSky, chord sequences & newline-aware TypeText, winmm mic/audio cooldown, low-level hooks, DPAPI
│   │   ├── MacCatalyst/       # screencapture, osascript, pbcopy, open, minimize, Dock restore, code insertion, AES-256-GCM
│   │   ├── Android/           # Real display dims, MAUI Clipboard/Launcher integration
│   │   └── iOS/               # iOS MAUI host
│   └── Resources/Raw/WebUI/   # Single-source index.html (380x74 capsule + 5-tab 560x495 Settings incl. MCP & DB), nanosky-ui.css (neutral right controls, #ns-tooltip, 4 themes, zero blur/@keyframes), nanosky-app.js, nanosky-voice.js (English-only + 4500ms dedupe)
└── Tests/
    └── NanoSky.Tests/         # Automated core, parity, Round 2 MCP/VectorDB/Code/Taskbar/Tooltip/Repeat/Theme & WebUI contract tests
```

---

## Key Features & Safety Guarantees

1. **Strict Single-Action Stop** — `RepeatGuard` defaults to single-shot close (`ctrl+w`, `cmd+w`, `ctrl+shift+w`, `cmd+q`, etc.) and `NanoSkyShellController` cancels queued Live calls & halts frame capture on `finish_task` or single-tab close unless the user explicitly asks to close multiple/all tabs.
2. **Important-Action Approval Policy (`Delete`, `Remove`, `Money`, and `Cart`)** — Destructive deletes, removals/cancellations, any money transaction, and **adding or removing items from a shopping cart/bag/basket** require explicit user approval via standalone 85%-opacity flyout windows.
3. **Self-Close Protection** — `AppCommandParser` normalizes commands like `"close chrome window"` → `"chrome"` (topmost window only) and strictly excludes NanoSky by PID, window handle, process name, and window title (`"NanoSky"`).
4. **Quiet Notification Policy (`Confusion`, `Approval`, and `CAPTCHA` Only)** — Normal replies stay quiet in the collapsible status strip / tooltip and via spoken voice.
5. **Universal LLM + Local Ollama Support (Mutually Exclusive Chat vs Streaming Modes)** — Separate Chat and Streaming API URLs, models, keys, and protocols across OpenAI, Anthropic, Gemini REST/Live WS, OpenAI Responses/Realtime WS, Groq, OpenRouter, Azure, LM Studio, and **local Ollama** (bare `http://localhost:11434` auto-normalization, 180s cold-load timeout, one-click `/api/tags` model discovery, and automatic text-only retry on HTTP 400 vision errors).
6. **Human Voice (Male & Female, 6 Accents)** — Built-in Web Speech (`nanosky-voice.js`) plus native Windows `winmm` / optional Linux `arecord`+`aplay` support with echo suppression.
7. **Browser Reliability & Safe CAPTCHA Handoff** — Gmail multi-select (`16px` row bucket), single-shot tab close, Amazon/below-the-fold page find (`Ctrl+F`/`Cmd+F`), and strict human-only handoff on CAPTCHAs (`CaptchaGuard`).

---

## Verification Scope Note
- In this Linux environment (no .NET MAUI workloads installed), `NanoSky.Core`, `NanoSky.Linux`, `NanoSky.Tests`, JS syntax, and the live WebUI (via headless loopback + browser inspection) are built and executed natively.
- `NanoSky.Maui` platform code (`WINDOWS`, `MACCATALYST`, `ANDROID`, `IOS`) is checked via Roslyn compilation against MAUI/WinUI/Android/iOS stubs with `TreatWarningsAsErrors=true`; native executable packaging requires `dotnet workload install maui` on Windows or macOS.


Better than Chatgpt opensky
