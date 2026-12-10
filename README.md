# ChaffSplitter v2.0

**Zero-Cable Tactical Comms HUD Overlay, Ear-Cup Mixer & Native Caller ID** for Star Citizen & fleet operations (`SR-ClientRadio.exe` + Discord).

---

## Core Capabilities

- **Zero Virtual Cables Required:** Captures `SR-ClientRadio.exe` (and optionally Discord) directly via Windows 10/11 native WASAPI Per-Process Loopback — works seamlessly on multi-endpoint headsets (Astro A50 Game/Voice, SteelSeries Sonar, USB DACs) without re-routing audio devices.
- **100% Local GPU Speech-to-Text (`Whisper.net` Vulkan) + Game-Priority Pacing:** Runs Whisper locally out of the box on NVIDIA, AMD, or Intel Arc GPUs via Vulkan (with automatic CPU fallback), `BelowNormal` game-priority thread scheduling, and backpressure-aware live mid-sentence previews so Star Citizen frame times stay smooth.
- **Optional Zero-VRAM Remote Whisper Offload (`/v1/audio/transcriptions`):** Optionally offload STT to any OpenAI-compatible Whisper endpoint — a 2nd PC / LAN server (`whisper.cpp`, `Speaches` / `faster-whisper-server`, `LocalAI`), an Org-shared relay, or a fast cloud endpoint (Groq `whisper-large-v3-turbo`, OpenAI) — unloading local GPU VRAM completely with automatic **Primary → Failover → Local Offline** fallback.
- **One-Click Tactical Ear-Cup Separation:** Route **SRS Left / Discord Right** (or vice-versa) directly in the Windows Audio Session Mixer (`IChannelAudioVolume`) and automatically restore stereo balance on exit.
- **Native API Caller ID (Zero Voice Training):**
  - **SRS Radio (`127.0.0.1:7080` / `:7082` UDP JSON):** Automatically reads the active transmitting pilot's callsign (`SentBy`) and radio/frequency (`[SRS·R1 251.0]`, `[SRS·R2 30.0]`, `[SRS·INT]`) directly from `SR-ClientRadio`'s built-in local EAM telemetry — **zero setup, zero OAuth, zero polling**.
  - **Discord Local IPC (`\\.\pipe\discord-ipc`):** Optional local pipe connection for exact `[DISC]` speaker attribution by immutable Discord User ID (works while Discord is minimized).
- **Split Chat & Dual-Box HUD:**
  - Keep fast-moving comms separated by **Channel (`SRS vs. Discord`)**, **Priority (`⚠ Command & Alerts vs. General`)**, or **Multi-Radio (`SRS Radio 1 vs. Radios 2–10 / Guard`)**.
  - Display as **Solid Docked Panes** (*Top / Bottom* or *Left / Right* with a draggable divider) or break out a **2nd Independent HUD Box** positioned anywhere on screen.
- **Freely Adjustable HUD Overlay:** When unlocked (`Ctrl+Shift+L`), drag the header to move and grab **any of the 4 edges or 4 corners** (or use the pixel sliders in Tab 2) to resize. Lock it in 1 click for 100% click-through gameplay.

---

## Privacy & Security Architecture

ChaffSplitter is designed for security-conscious organizations:
- **100% Offline Audio Processing by Default:** Out of the box, audio never leaves your machine. Whisper models are downloaded once directly from official HuggingFace `ggerganov/whisper.cpp` weights into `%LOCALAPPDATA%\ChaffSplitter\models\`. *(Audio is only sent to a remote `/v1/audio/transcriptions` URL if you explicitly switch Tab 3 from **Local Built-in Engine** to **Remote Whisper API**.)*
- **Zero Screen Scraping / Zero Cloud Telemetry:** There are no external backend servers, analytics, telemetry beacons, or UI Automation window scrapers.
- **Strictly Local Loopback Interfaces:**
  - SRS caller & frequency metadata is read passively from `SR-ClientRadio`'s standard localhost UDP datagrams (`127.0.0.1:7080` & `:7082` with `SO_REUSEADDR` so Stream Deck / flight panels can share the ports).
  - Optional Discord caller metadata uses Discord's official local desktop named pipe (`\\.\pipe\discord-ipc-0..9`) with OAuth2 PKCE (`S256`).
- **Local Encrypted Credential Vault:** Settings and squad rosters are stored locally under `%LOCALAPPDATA%\ChaffSplitter\`, with Discord OAuth tokens, client secrets, and optional remote Whisper API keys encrypted at rest via Windows DPAPI (`CurrentUser`).

---

## Quickstart (Pilots)

1. Download **`ChaffSplitter.exe`** from the [**Releases**](../../releases) page and run it (standalone single-file Windows x64 executable — no `.NET`, CUDA, or Python installation required).
2. Run **Star Citizen** in **Borderless Windowed** mode so transparent desktop overlays render above the game.
3. With the HUD **Unlocked**, drag it into position and drag any edge or corner to size it for your MFD layout, then click **LOCK HUD** (or press `Ctrl+Shift+L`) to enable click-through.
4. Launch **`SR-ClientRadio.exe`** and connect to your org's SRS server in **EAM** mode — ChaffSplitter auto-attaches to SRS audio and `:7082` telemetry automatically.
5. *(Optional — Discord `[DISC]` Caller ID)* Open **Tab 4 (`Caller ID & Squad Roster`)**, click **`⚡ Connect Discord IPC`**, and click **Authorize** inside Discord:
   - **Org Pilots:** Pre-configured out of the box once your Discord username is added to the org's App Testers list.
   - **External Orgs:** Click **`⚙ Custom App ID`** to paste your own Discord Developer Application ID (`OAuth2` → `Public Client = ON`, Redirect URI `http://127.0.0.1/callback`, and add up to 50 org members under `App Testers`).

> **SRS Server Admin Tip:** For `SR-ClientRadio` to include transmitter callsigns (`SentBy`) in its local telemetry, ensure **`Show Transmitter Name = ON`** (`SHOW_TRANSMITTER_NAME = true`) is enabled on your SRS Server as well as in each pilot's SRS Client settings.

---

## Global In-Game Hotkeys

| Hotkey | Action |
| :--- | :--- |
| `Ctrl + Shift + L` | **Lock / Unlock HUD** (Click-Through ON vs. Drag, Resize & Split Controls) |
| `Ctrl + Shift + O` | **Show / Hide HUD** overlay |
| `Ctrl + Shift + E` | **Cycle SRS Ear Cup** (`Both` → `Left Cup` → `Right Cup`) |

---

## Building from Source

Requires the **.NET 8.0 SDK** on Windows x64:

```powershell
# Build Release
dotnet build ChaffSplitter.sln -c Release

# Publish standalone self-contained single-file executable
dotnet publish src/ChaffSplitter/ChaffSplitter.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist
```
