> [!NOTE]
> **This project is derived from and modified based on [LiteMonitor](https://github.com/Diorser/LiteMonitor) (original author Diorser, MIT License).**
> Upstream project home: https://litemonitor.cn ｜ This is an unofficial version, not affiliated with the original author.
> Full license text: [LICENSE](./LICENSE) · Capability differences from upstream: [NOTICE](./NOTICE) · Architecture documentation: [docs/](./docs/).

[中文文档](./README.md)

# <img src="./resources/screenshots/logo.png"  width="28" style="vertical-align: middle; margin-top: -4px;" /> LiteMonitor++
A lightweight, customizable open-source desktop hardware monitoring tool — real-time monitoring of CPU, GPU, memory, disk, network, and other system performance.

A lightweight and customizable desktop hardware monitoring tool — real-time monitoring of system performance such as CPU, GPU, memory, disk, and network.

Supports horizontal / vertical / taskbar / web display, theme switching, multiple languages, opacity display, three-color alerts, and more — with a clean and highly configurable interface.
> **Download the latest version now:** [GitHub Releases → LiteMonitor++ Latest](https://github.com/mojingjing-git/LiteMonitorPlus/releases/latest)

> Memory cleanup and custom plugins are already supported. See: [Plugin development guide (no programming required)](./resources/plugins/PLUGIN_DEV_GUIDE.md)


![LiteMonitor++ 6 GPU Shader Families Showcase](./resources/screenshots/overview.png)

### Bento 2-Column Grid · 300° Ring Gauges · 90s Inline Trends
![LiteMonitor++ Bento Grid and Ring Gauges](./resources/screenshots/bento.png)

### GPU Horizontal Bar & Win11 DirectComposition Taskbar
![LiteMonitor++ horizontal bar and Win11 taskbar](./resources/screenshots/overview3.png)


# System Monitoring Features

| Category | Monitored Metrics |
|------|-----------|
| **Processor (CPU)**  | Real-time monitoring of CPU usage, temperature, frequency, power consumption, fan speed, water cooling, and more. |
| **Graphics (GPU)**  | GPU usage, core temperature, VRAM, frequency, power consumption and fan speed; compatible with NVIDIA / AMD / Intel GPUs. |
| **Host (HOST)** | System memory usage, FPS refresh rate, disk temperature, motherboard temperature, case fans, total system power consumption, and more — a clear view of your whole system. |
| **Battery (Battery)** | Battery status (charging state, level, power consumption, current, voltage, etc.). |
| **Disk (Disk)**   | Disk read and write speeds (KB/s, MB/s), helping you analyze storage I/O activity. Automatic / manual disk selection supported. |
| **Network (Network)** | Real-time upload and download speeds (KB/s, MB/s), providing lightweight network traffic monitoring. Automatic / manual NIC selection supported. |
| **Traffic (Traffic)** | Daily upload and download totals, helping you analyze your network usage habits. |
| **Plugin (Plugin)** | Monitors weather, stocks, cryptocurrencies, proxy latency, exchange rates, and more; supports custom plugins to extend monitoring items and functionality. |
| **Sensors (Sensors)** | The hardware details panel shows and monitors all system hardware sensor data. |


> LiteMonitor++ is under active development. If you need more monitoring items or feature support, please share your suggestions in [GitHub Issues](https://github.com/mojingjing-git/LiteMonitorPlus/issues)!

---

### Theme Studio (Live GPU Preview & Full Optical Inspector)
![LiteMonitor++ theme studio](./resources/screenshots/studio.png)

### Modern Settings Center (Win11 Native Dark Chrome & Resizable Layout)
![LiteMonitor++ modern settings center](./resources/screenshots/settings.png)


### Monitoring history
![LiteMonitor++ monitoring history](./resources/screenshots/overview9.png)

### Historical traffic statistics
![LiteMonitor++ historical traffic statistics](./resources/screenshots/overview7.png)

### Modern Web Monitor (60s Live Waveform & Remote Control)
![LiteMonitor++ web monitor](./resources/screenshots/web.png)

---

# Product Features

| Feature | Description |
|---|---|
| Custom themes & open CLI | 6 dedicated GPU shader families (60 open parameters) with 10 built-in flagship themes; `LiteMonitor.Cli` enables AI/scripted schema export, scaffolding, validation, and headless GPU offscreen rendering. |
| **Theme Studio** | Dynamically driven by `ThemeSchemaRegistry`: one-click 6-family switcher, full font & palette editing across all themes, Basic/Advanced optical toggle, 5 preview backdrops, and live GPU pass/latency readout. |
| **Theme Market** | Browse the community pure-GPU theme index with shader family badges, live preview, and one-click install/uninstall with SHA-256 and schema verification. |
| **Three-color alerts** | Monitoring items automatically switch the color of their progress bar / value based on thresholds, with customizable colors and independent thresholds for network / disk. |
| **Rule-based alerts** | Besides the three-color thresholds, alerts can be defined by combining a "condition + duration + action"; actions include popups, sounds, and writing to the alert log. |
| **Scenario modes** | Save a group of settings as a configuration profile, pre-check it and then apply it as a whole; ideal for one-click switching between "gaming", "office", and "power saving" scenarios. |
| **Diagnostics Center** | Records runtime events and can export a diagnostic package (configuration, hardware info, event logs, screenshots) to make troubleshooting easier. |
| **Trend statistics** | Metrics such as temperature, load, power consumption, frequency, and FPS are bucketed per second for short-term trends and written to history files per day, so long-term curves can be reviewed. |
| Multilingual UI | Multiple languages are built in; all menus, short labels, and monitoring items are internationalized on the fly. |
| Monitoring item management | Show or hide the CPU, GPU, VRAM, memory, disk, and network modules as needed. |
| **Multi-GPU monitoring** | Monitor several independent GPUs at the same time; temperature, usage, power consumption, and VRAM metrics are shown per card and grouped by card. |
| **Horizontal mode** | Redesigned GPU horizontal bar with per-column measured widths, card safe padding, dynamic label/value allocation, single/two-row modes, and screen-width auto-wrap. |
| Panel width adjustment | Adjust the panel width instantly; the layout reflows automatically. |
| **UI scaling** | Adaptive DPI plus user-defined scaling; the interface and fonts scale proportionally. |
| **Smooth animations** | Value updates are animated smoothly, reducing the jumpiness of sudden changes; the speed is adjustable. |
| Window and interface | Rounded corners, opacity adjustment, shadows, and high-quality font rendering for a clean and elegant look. |
| Auto-hide near screen edges | Automatically collapses toward the screen edge and pops back out as you approach it, with correct detection across multiple monitors. |
| **Clamp to screen** | When the option is enabled, the window cannot be dragged outside the visible screen area. |
| Mouse click-through mode | Once enabled, the window does not intercept mouse events, so the apps behind it can be operated directly. |
| Instant UI and theme switching | Switching a theme or language refreshes the interface immediately, with no restart needed. |
| Smart value formatting | Units and decimal places are formatted automatically; horizontal mode supports smart "/s" removal, rounding for values >= 100, and more. |
| Automatic update check | Checks for new versions silently on startup and shows a popup for manual checks. Both a domestic mirror and GitHub are supported as sources. |
| Auto-start on boot | Implemented through a scheduled task, providing administrator-level auto-start. |
| Configuration file storage | All settings are written to `settings.json` in real time, with migration and backup support. |


## Modular GPU Rendering, 6 Shader Families & Dual-Extreme Architecture

The LiteMonitor++ main panel (vertical and horizontal) runs on a multi-pass Direct3D 11 + Direct2D 1.1 + DirectComposition GPU render graph, while Taskbar mode uses its own lightweight independent renderer and Web monitoring runs independently. When DirectX 11 is unavailable, safe mode is active, or theme configuration is invalid, the main panel shows a neutral GPU-unavailable placeholder with reason codes while Taskbar and Web modes remain usable.

- **6 Dedicated Shader Families (10 Built-In Flagship Themes)**: `liquid_glass` (3D convex meniscus Snell refraction, RGB dispersion, Dual Kawase linear blur, and adaptive contrast), `cyber_hud` (brushed armor & circuit traces), `vapor_synth` (sunset horizon & perspective laser grid), `nixie_brass` (brushed brass rivets, hex cathode mesh & warm tungsten bloom), `crt_terminal` (curved bezel & full-frame 3px scanlines/aperture grille), and `frosted_minimal` (ultra-low-GPU `Mat+Post` two-pass Swiss minimal).
- **HDR-Aware Desktop Capture & Fullscreen Smart Eco**: On HDR displays, `IDXGIOutput5.DuplicateOutput1` (FP16 scRGB) combines with Windows CCD `SDRWhiteLevel` tone mapping to prevent washed-out glass; `Auto` power mode pauses capture or applies a transient fullscreen scenario during games/videos or battery operation and restores automatically without dirtying saved settings.
- **Bento 2-Column Grid, Precision Ring Gauges & 90s Inline Trends**: Automatically switches to a balanced 2-column Bento grid at `>= 340 DIP`, supporting linear bars, 300° `RingGauge` dials, and `SparklineCard` layouts; pointer hover displays a zero-resize `↓MIN · ~AVG · ↑PEAK` badge and clicking expands a 90s inline waveform; declarative plugins natively support `bar`, `ring`, and `sparkline` outputs.
- **Win11 Taskbar DirectComposition + Direct2D 1.1 & Native Window Chrome**: Hardware-composited true-alpha taskbar rendering on Windows 11+ with `Clean`, `GlassPill`, and `MiniSparkline` styles; resizable lazy-loaded Settings window with modern pill toggles, themed dropdowns, and Win11 DWM rounded dark/light title bars.
- **Modern Embedded Web Dashboard & Opt-In Remote Control**: Strict zero-`'unsafe-inline'` CSP external asset architecture synchronized with all 6 theme families, featuring `Grid / Deck / Compact` views, a 60s live Canvas waveform, and opt-in CSRF-protected allowlisted theme/scenario switching (disabled by default).
- **AI-Friendly CLI (`LiteMonitor.Cli`)**: `theme-schema`, `theme-init`, `theme-validate`, `theme-inspect`, `theme-list`, and headless GPU `theme-render`.

### Rendering routes

| Route | Preconditions | Result |
|---|---|---|
| **GPU fixed background** (enum `GpuFixedInput`) | Valid GPU theme + DirectX 11 available + safe mode off | Renders all 6 GPU shader families (`liquid_glass`, `cyber_hud`, `vapor_synth`, `nixie_brass`, `crt_terminal`, `frosted_minimal`) over procedural or wallpaper/fixed textures |
| **GPU live desktop background** (enum `GpuLiveBackground`) | Everything above + `liquid_glass` (live-capable) + "Live desktop background" enabled + WDA policy accepted | A **live blurred desktop** behind the glass (with HDR tone mapping); works with DirectComposition and layered windows |
| **GPU unavailable placeholder** (enum `GpuUnavailable`) | `--safe` / `--disable-gpu` active, invalid theme rendering configuration, or DX11/device creation failure | Neutral placeholder panel displaying the reason code and guidance; Taskbar and Web modes remain usable |

Settings → **Main panel**: the live desktop background switch and GPU retry control sit below the theme selector, and the route status line shows the active route and reason code in real time; the **System & Hardware** page includes adapter and presentation diagnostics.

### Support matrix

| Item | Requirement | When not met |
|---|---|---|
| Operating system | Windows 10 / 11 | Not supported |
| Runtime | .NET 8 desktop runtime (the release package is framework-dependent) | Cannot start |
| GPU | Provides a DXGI hardware adapter supporting DirectX 11 | Main panel shows the unavailable placeholder with a reason code (Taskbar and Web remain usable) |
| Theme | The theme JSON declares `rendering.backend = "gpu"` and passes validation | Non-GPU themes are rejected by loader and validator; legacy saved skin names migrate automatically to `LiquidGlass_GPU` |
| Multi-monitor / mixed DPI | Supported; the panel can be dragged to a secondary display (including a negative coordinate origin) | — |
| Live desktop background | Requires DXGI Desktop Duplication and WDA support | On capture failure a readable fixed material is kept |

### WDA (window capture exclusion) behavior

With "Live desktop background" enabled, the app uses `WDA_EXCLUDEFROMCAPTURE` to exclude the **entire top-level window** from supported screen capture:

- Supported screenshot and screen-recording tools **do not show LiteMonitor++**; that area shows the background itself
- **Fixed-input mode** (live background not enabled) is unaffected
- **Non-capture shader families (`cyber_hud`, `vapor_synth`, `nixie_brass`, `crt_terminal`, `frosted_minimal`) always perform zero desktop capture** and never request it
- The first enable shows a "Live Glass Capture Notice" confirmation; declining keeps it off

### Fallback and degradation behavior

- When DirectX 11 is unsupported, safe mode is active, or device creation fails → the main panel enters the neutral unavailable placeholder with a reason code; Taskbar mode and Web monitoring remain usable
- If live background capture fails → the **window-level capture exclusion is withdrawn** (the panel shows up in screenshots / recordings again) while the readable fixed GPU material is kept, so no "hole" is left behind
- After a failed GPU start the app does not retry automatically; use the retry action or re-apply settings to try again
- The `--safe` / `--safe-mode` / `--disable-gpu` launch arguments disable GPU presentation (the main panel enters the unavailable placeholder for troubleshooting)

---

## Installation and Usage

### Prerequisites

| Item | Requirement | Notes |
|---|---|---|
| Operating system | Windows 10 / 11 | — |
| Runtime | .NET 8 desktop runtime (Desktop Runtime) | The release package is framework-dependent; without the runtime installed it cannot start |
| Permissions | Administrator rights | The program manifest declares `requireAdministrator`; used to install the PawnIO driver, write to the program directory, and register the auto-start scheduled task |
| Driver | PawnIO | The official installer `resources/assets/PawnIO_setup.exe` ships with the package; used to read sensor data that standard APIs such as MSR / SuperIO / SMBus / PCI registers cannot access |

### Installation steps

1. Go to the [Releases page](https://github.com/mojingjing-git/LiteMonitorPlus/releases) and download the latest archive
2. Extract it and run `LiteMonitor++.exe`
3. The app automatically loads the matching language file based on the system language

---

## Plugin Market

Settings → Plugin Market lets you install plugins from the community plugin repository with one click.

| Item | Details |
|---|---|
| Plugin source | Fixed to [awesome-litemonitor-plugins](https://github.com/mojingjing-git/awesome-litemonitor-plugins); the app provides no way to change it |
| Install location | `resources/plugins/` under the program directory, alongside the built-in plugins |
| Uninstall | Click "Uninstall" on the market page; only plugins installed through the market are removed — built-in plugins can never be uninstalled |
| Integrity check | Every plugin carries a SHA-256 in the index; the raw bytes of the download are verified on install and a mismatch aborts the installation |

Installed plugins are **purely declarative JSON configuration** (they only declare *where to fetch data, how to extract it, and how to display it*) and **cannot execute third-party scripts or code**. They do make network requests according to their configuration, which may send the API keys you entered to the endpoints they declare — check the request domains listed in each plugin's README before installing.

> Writing to the program directory requires permission. If the program is installed under `C:\Program Files\`, installation will fail — run the app as administrator.

Want to write your own plugin? See [`resources/plugins/PLUGIN_DEV_GUIDE.md`](./resources/plugins/PLUGIN_DEV_GUIDE.md).

---

## Theme System

Theme files live in the `resources/themes/` directory. There are 10 built-in pure-GPU flagship themes spanning all 6 shader families (`LiquidGlass_GPU` default, plus `CosmicAurora_Nebula_GPU`, `CyberPunk_GPU`, `CyberHud_Crimson`, `VaporSynth_GPU`, `NixieTube_Brass_GPU`, `RetroCRT_Phosphor_GPU`, `RetroCRT_Amber`, `FrostedMinimal_Dark`, and `FrostedMinimal_Light`). Every theme must declare `rendering.backend = "gpu"` and pass rendering validation.

Example:
```json
{
  "name": "LiquidGlass_GPU",
  "layout": { "rowHeight": 40, "cornerRadius": 12 },
  "color": {
    "background": "#0E1726",
    "textPrimary": "#F7FBFF",
    "barLow": "#58E5C2"
  },
  "rendering": {
    "version": 1,
    "backend": "gpu",
    "material": "liquid_glass",
    "parameters": { "liveBackground": false, "cornerRadius": 26, "refraction": 1.8 }
  }
}
```

> Theme system highlights:
> - Unified layout fields with independent font and layout scaling
> - Automatic DPI and user scale handling via `Theme.Scale`
> - Material optical parameters, named visual presets, and progress bar styling via `rendering.parameters`

See [docs/architecture/rendering.md](docs/architecture/rendering.md) and [docs/specs/theme-system.md](docs/specs/theme-system.md) for parameter ranges and validation rules.

---

## Settings File (settings.json)

The configuration file is written as `settings.json` in the **program directory** (portable layout, next to the executable). All persisted items are defined by the serializable writable properties of `src/Core/Settings.cs`; the table below groups the common ones by meaning, and the remaining ones can keep their defaults.

| Group | Common fields | Description |
|---|---|---|
| Appearance | `Skin` | Current theme name (defaults to `LiquidGlass_GPU`; legacy or missing skins migrate automatically on load) |
| Appearance | `UIScale` | User interface scaling factor |
| Appearance | `Opacity` | Opacity (0.1 ~ 1.0) |
| Appearance | `HorizontalMode` | Horizontal / vertical display mode |
| Appearance | `PanelWidth` | Panel width (shared by both modes) |
| Appearance | `AnimationSpeed` | Value smoothing animation speed |
| Appearance | `GpuLiveBackgroundEnabled` / `GpuWdaCapturePolicyAccepted` | GPU live desktop background switch and WDA capture exclusion consent |
| Interaction | `TopMost` | Whether the window stays on top |
| Interaction | `AutoHide` | Whether auto-hide near screen edges is enabled |
| Interaction | `ClampToScreen` | Keep the window on screen after dragging |
| Interaction | `ClickThrough` | Whether mouse click-through is enabled |
| Interaction | `MonitorItems` | Per-item switches, ordering, group titles, and custom upper / lower limits (`MonitorItemConfig`) |
| Collection | `RefreshMs` | Refresh interval (full presets supported) |
| Collection | `PreferredNetwork` / `PreferredDisk` / `PreferredGpu` | Manual NIC / disk / GPU selection (empty = auto) |
| Collection | `DiskProbeMode` | Disk probing level (off / counters only / full) |
| Collection | `MonitoredGpuCount` | Number of monitored GPUs |
| Alerts | `AlertRules` | Rule-based alert rule list |
| Alerts | `Thresholds` | Three-color threshold set for load, temperature, disk, and network |
| Alerts | `AlertTempEnabled` / `AlertTempThreshold` / `AlertMuteAll` | Temperature alert switch, threshold, and global mute |
| Plugins | `PluginInstances` / `MarketPlugins` | Plugin instance configurations and market-installed plugin records |
| Themes | `Themes` | Market-installed theme records |
| Security | `WebServerEnabled` / `WebServerPort` / `WebServerBindMode` / `WebServerPassword` | Web panel switch, port, bind scope, and access password |
| System | `Language` | Current language (auto-detected or switched manually) |
| System | `AutoStart` / `AutoCheckUpdate` | Start on boot and automatic update check switches |
| System | Remaining items | All remaining items can be changed in the settings UI and are written to disk in real time |

> Passwords and plugin secrets are never stored in plain text: passwords are protected with DPAPI (CurrentUser), configuration writes use a "temporary file + atomic replace", and a failed write never leaves plain text on disk.

---

## Architecture Overview

The source code lives under `src/`. `src/Contracts`, `src/HardwareHost`, and `src/Cli` are separate projects; all other directories are compiled into the main assembly `LiteMonitor++`; `LiteMonitor.Updater/` sits at the repository root.

| Module | Responsibility |
|------|------|
| `System/Program.cs` | Entry point: single-instance mutex, global exception capture, DPI initialization, driver pre-check |
| `UI/MainForm_Transparent.cs` | Main form, dragging, tray menu, auto-hide, opacity, position persistence |
| `UI/UIController.cs` | Theme loading, DPI/UIScale scaling, layout rebuild, GPU presentation scheduling, unavailable placeholder, timed refresh |
| `UI/TaskbarForm.cs` / `UI/TaskbarRenderer.cs` | Embedded taskbar form and lightweight renderer |
| `UI/UILayout.cs` / `UI/HorizontalLayout.cs` | Dynamic vertical layout calculation / horizontal and taskbar column width calculation |
| `UI/WindowAppearanceController.cs` | DWM corner preference and window clip region derived from the active GPU shader branch |
| `UI/Settings/` | Settings panel pages (main panel, taskbar, monitor items, thresholds, system & hardware, plugins, plugin market, theme market, scenarios, diagnostics) |
| `UI/RenderingTransitionCoordinator.cs` | State machine, controlled HWND recreation, and capture-policy cleanup handover for GPU presentation ↔ unavailable placeholder transitions |
| `Core/Actions/` | Application action aggregation: program actions, settings switches, web-side actions |
| `Core/Alerts/` | Rule-based alerts: model, evaluator, runtime, and legacy threshold migration |
| `Core/Scenarios/` | Scenario modes: configuration profiles, pre-check, apply coordination, and projection |
| `Core/Trends/` | Trend data: short-term buffer, history storage (V2), and view metrics |
| `Core/ThemeManager.cs` | Theme loading, color parsing, font building |
| `Core/LanguageManager.cs` | Multi-language loading, flattened key access |
| `Core/Settings.cs` | `settings.json` configuration model; migration, encryption, and persistence of passwords and plugin secrets |
| `Core/MetricItem.cs` / `Core/MetricUtils.cs` | Monitoring item model, value formatting, three-color threshold evaluation, progress bar ratio |
| `System/HardwareMonitor.cs` | Collects CPU/GPU/MEM/NET/DISK information; automatic / manual device selection |
| `System/HardwareServices/` | Sampling coordinator (single ≤1 Hz entry point), sensor mapping and device routing, VRAM capacity, CPU voltage, committed memory, derived metrics (total system power), driver installation |
| `System/NetworkTraffic/` | ETW network traffic capture, zero-copy decoding, traffic exclusion by remote IP |
| `System/Pipe/` | Named pipe channel and supervisor for the hardware sampling subprocess |
| `System/WebServer/` | Web monitoring service: HTTP/1.1 + WebSocket, session and password protocol, theme CSS mapping |
| `System/UpdateChecker.cs` | GitHub + domestic mirror version detection, update metadata signature verification |
| `System/AutoStart.cs` | Manages scheduled tasks to implement auto-start on boot |
| `System/InfoService/` | System information queries (battery, system summary, etc.) |
| `Rendering/` | GPU rendering pipeline: contracts, configuration and route decisions, device and resource ledger, geometry, materials, scene, presentation, desktop duplication capture |
| `Rendering/Capture/` | Live desktop frame source (DXGI Desktop Duplication) |
| `Rendering/Power/` | Power-aware display and sampling cadence policies |
| `Plugins/` | Plugin model, network sandbox (method set / host allow-list / redirect re-check / concurrency cap / SSRF address policies), executor, market install and uninstall transactions |
| `ThemeEditor/` | Theme Studio: GPU property editing, GPU / taskbar preview, and theme file read/write service |
| `Diagnostics/` | Diagnostics center: event store, diagnostic hub, and diagnostic package collection (incl. extended providers) |
| `Contracts/` | Cross-process contract library: IPC encoding/decoding, message types, sampling model (separate project) |
| `HardwareHost/` | Hardware sampling subprocess: minimal sampling implementation and pipe session (separate project) |
| `Cli/` | Command-line tooling: theme package validation (shares `ThemeMarketValidator` sources with the main app) (separate project) |
| `LiteMonitor.Updater/` | Standalone updater: digest verification, transactional replacement, and rollback on failure |

Layer responsibilities, dependency direction, and contracts are detailed in [`docs/architecture/`](docs/architecture/):

| Document | Content |
|---|---|
| [overview.md](docs/architecture/overview.md) | Assembly and process topology, layered dependency graph, cross-process data flow |
| [layering.md](docs/architecture/layering.md) | Responsibility boundaries and dependency constraints of each layer |
| [process-isolation.md](docs/architecture/process-isolation.md) | Hardware sampling process isolation and pipe protocol |
| [rendering.md](docs/architecture/rendering.md) | GPU rendering routes, unavailable placeholder, rendering stack, and material parameters |
| [rendering-transition.md](docs/architecture/rendering-transition.md) | GPU presentation ↔ unavailable placeholder transition contract, controlled HWND recreation, and error codes |
| [plugin-sandbox.md](docs/architecture/plugin-sandbox.md) | The plugin sandbox and network access gates |
| [market.md](docs/architecture/market.md) | Trust boundaries and install transactions of the plugin market and theme market |
| [known-gaps.md](docs/architecture/known-gaps.md) | Known gaps and limitations |

---

## Build Instructions

### Requirements
- Windows 10 / 11
- .NET 8 SDK
- Visual Studio 2022 or Rider

### Build
```bash
git clone https://github.com/mojingjing-git/LiteMonitorPlus.git
cd LiteMonitorPlus
dotnet build -c Release
```

Output:
```
/bin/Release/net8.0-windows/LiteMonitor++.exe
```

---

## Open Source License

This project is released under the **MIT License** and may be freely used, modified, and redistributed.

- Full license text: [LICENSE](./LICENSE)
- Upstream project and capability differences: [NOTICE](./NOTICE)
- Upstream project: https://github.com/Diorser/LiteMonitor (original author Diorser)

---

## Contact
**Project author**: mojingjing-git
**Project home**: [https://github.com/mojingjing-git/LiteMonitorPlus](https://github.com/mojingjing-git/LiteMonitorPlus)

**Upstream project (original author Diorser, MIT License)**: [https://github.com/Diorser/LiteMonitor](https://github.com/Diorser/LiteMonitor)
