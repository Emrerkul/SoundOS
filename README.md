# SoundOS

**Zero-driver Windows multi-output audio router, per-app audio controller, spectral microphone denoiser, and cross-PC LAN audio bridge.**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6?logo=windows)](https://github.com/Emrerkul/SoundOS)
[![Release](https://img.shields.io/github/v/release/Emrerkul/SoundOS?label=Download&color=2EA043)](https://github.com/Emrerkul/SoundOS/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Languages](https://img.shields.io/badge/Languages-40%20(incl.%20RTL)-2EA043)](Locales/)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-orange)](LICENSE)

---

## Download SoundOS v1.3.1 for Windows x64

[Download the Windows ZIP](https://github.com/Emrerkul/SoundOS/releases/download/v1.3.1/SoundOS-1.3.1-win-x64.zip). Extract the archive and run **SoundOS.exe**. The .NET runtime is included. For DeviceConnect, update both PCs to v1.3.1.

Upgrading from 1.2 or earlier? Install this ZIP manually once. On v1.3.0, open **Settings → Updates** and check for the signed update. Daily checks and downloads are optional. See [Update guide](UPDATES.md).

Run the offline regression suite with
`dotnet run --project Tests -c Release` on Windows with .NET 8. The tests do not open
speakers or microphones. For hardware validation use a low playback level first.

## Diagnostics in v1.3

Open **Diagnostics** and select **Silent scan**. This reads the current playback device list, checks saved audio settings in memory, and compares the endpoints with SoundOS. It never starts routing, a recording, playback or a network connection. Channel playback and microphone calibration remain separate actions in their existing tools.

The dashboard samples SoundOS process CPU and working set approximately once per second while visible. Its rolling graphs cover up to 60 seconds. The audio engine supplies output buffer duration and underrun counts. The delay setting is a software offset. Neither this setting nor the buffer duration measures acoustic latency or Bluetooth radio strength. Reconnection counts use observed Windows endpoint removals and returns during this session.

DeviceConnect shows the local network adapter state, current connections, audio blocks and receiver buffer. Transfer counters include completed PCM reads and writes across this session, excluding TLS overhead. They count each connected peer separately. An available network adapter does not establish reachability of the other PC.

The local rules flag three or more observed underruns in a minute, five consecutive CPU readings at or above 25% of total processor capacity, or a working set increase of at least 64 MiB between the first and last ten readings of a window with at least 45 samples. These are investigation prompts. A memory increase alone cannot establish a leak.

Use **Diagnostic report** to save a TXT or JSON snapshot. Device names are excluded by default. Review the report before sharing. See [Privacy](PRIVACY.md).

## Overview

**SoundOS** is a native, offline-first Windows desktop application built with **.NET 8 (C# / WPF)** and **WASAPI** that lets you play Windows audio through multiple speakers or headphones simultaneously — including **multiple Bluetooth headsets**, USB DACs, HDMI/DisplayPort monitors, and wired outputs — **without installing virtual audio drivers**.

Beyond multi-output playback, SoundOS includes a full real-time DSP suite, per-application audio routing and single-app multi-sharing, a spectral microphone noise suppressor, an acoustic latency sync assistant, and a PIN-paired LAN audio bridge between Windows PCs.

---

## Key Features

### Multi-Output Audio Routing
* **Zero Virtual Drivers:** Captures system audio directly via low-latency WASAPI Loopback and fans out to any number of secondary playback devices simultaneously.
* **Adaptive Jitter Buffer & Hardware Clock-Drift Compensation:** Independent sound cards (e.g., Realtek + Bluetooth A2DP) run on separate hardware clocks. SoundOS continuously tracks smoothed buffer fill (EWMA) and applies inaudible fractional micro-resampling (±0.5%) with click-free fade/crossfade ramps so outputs stay drift-free over hours of listening.
* **Hot-Plug & Transient Recovery:** Automatically handles device connect/disconnect events, keeps streams alive during silence (`SilentKeepAliveStream`), and uses 1 ms multimedia timer resolution while routing.
* **Smart Bluetooth Hint & One-Click Swap:** Automatically detects when a Bluetooth headset lags behind a wired output and offers a one-click swap so you can delay the faster wired output for tight sync.
* **Saved Profiles / Presets:** Save, load, and switch complete routing, volume, delay, and EQ setups in one click or via global hotkeys.

### Per-Output Studio DSP
* **Volume Boost (0% – 200%):** Independent per-device gain with a smooth **soft-knee limiter** to prevent harsh digital clipping.
* **10-Band Peaking Biquad Equalizer:** Zero-allocation Direct Form II Transposed IIR EQ (`31 Hz` – `16 kHz`, `±12 dB`) with 6 built-in presets (*Flat, Bass, Vocal, Cinema, Treble, Night*) and automatic 0% CPU bypass when flat/disabled.
* **Delay Compensation:** Per-device millisecond delay line for lip-sync and multi-headphone alignment.
* **Stereo Pan / Ear Separation & Mono Mixdown:** Route audio to Left, Center, or Right ear independently, or mix down to Mono when sharing a single pair of earbuds.
* **Lock-Free VU Metering:** Real-time peak metering with zero heap allocations on the audio thread.

### Synchronization Assistant
* **Metronome Click Test:** Plays crisp transient clicks through all routed outputs so you can dial each delay slider by ear until they merge into a single beat.
* **Dual Bluetooth sync:** Select a separate source, enable exactly two unmuted Bluetooth outputs, pause playback and place one earbud from each near the PC microphone. Auto-Sync compares the routed earbuds using three alternating chirp pairs. Two estimates must agree within 12 ms. This aligns the headphones with each other, independently of the primary speaker. The primary speaker is not delayed.
* **Acoustic Auto-Sync via Microphone** (other configurations): Start system routing, pause music and place all audible outputs near the mic. Each unmuted secondary is measured separately through the running audio pipeline with 700 and 950 ms probe delays. Estimates must agree within 12 ms. If the secondary lags, its added delay is cleared and the app recommends switching the primary. Stop routing to cancel. Single-app sharing must be off.

### Per-Application Audio Control & Multi-Share
* **Per-App Output Routing:** Assign individual running apps (Spotify, Chrome, Discord, games, etc.) to specific Windows playback devices using Windows' per-app audio policy interface (`IAudioPolicyConfigFactory`), with per-app mute and one-click reset.
* **Single-App Multi-Share:** Isolate and stream **only one specific application's audio** to multiple headphones/speakers simultaneously using the native Windows 10 (Build 20348+) / Windows 11 WASAPI **Process Loopback** API (`ActivateAudioInterfaceAsync`).

### Real-Time Microphone Noise Suppressor
* **3-Stage Low-CPU DSP Pipeline:**
  1. `85 Hz` 2nd-order Butterworth High-Pass Filter (removes fan rumble, AC hum, desk bumps).
  2. `512`-point 50% Overlap-Add **FFT Spectral Wiener Suppressor** with adaptive noise-floor tracking and temporal gain smoothing (eliminates stationary fan/room hiss without harsh musical noise).
  3. Smooth RMS Noise Gate + Soft Limiter.
* **4 Strength Levels & Live Comparison:** Switch between *Light, Medium, High, Aggressive*, toggle instant **Raw vs. Clean Bypass**, and route cleaned audio to headphones for monitoring or a virtual cable (e.g., VB-Cable) for Discord, Zoom, or OBS.

### DeviceConnect — Cross-PC LAN Audio Bridge
* **Local Wi-Fi / LAN Audio Streaming:** Use v1.3.1 on both PCs. The new protocol is incompatible with v1.1.0. Start the host, then enter its IP, six-digit PIN and 32-character TLS code on the receiver. Copy the code directly from the host display over a trusted channel. A new code is created each time hosting starts. Five failed PIN attempts in a minute pause pairing for up to one minute. Audio uses ordered PCM16 over TLS/TCP port 47820. Packet retransmission can increase latency on unreliable Wi-Fi. Each receiver has a bounded queue that discards stale audio if it falls behind.
* **Receiver Mixing Controls:** Adaptive jitter buffering, 0–200% gain, mono mixdown, and **Left / Center / Right ear separation** (e.g., listen to PC 1 in your left ear and PC 2 in your right ear on the same headset).

### Automation, Hotkeys, Themes & Localization
* **Global Hotkeys** (works minimized or in fullscreen games):
  * `Ctrl + Alt + S` — Start / Stop Multi-Output Routing
  * `Ctrl + Alt + 1 / 2 / 3` — Activate Saved Preset #1, #2, or #3
* **Smart Automation:** Start minimized with Windows, auto-start routing on launch, auto-trigger multi-output when 2+ Bluetooth headphones connect, and minimize to system tray with quick output/preset toggles.
* **Dynamic Dark & Light Themes:** Custom studio WPF control templates that automatically follow Windows' Light/Dark system preference or toggle manually.
* **40 Languages (with RTL Support):** Built-in instant language switching across 40 locales including English, Turkish, Arabic (RTL), Persian (RTL), Hebrew (RTL), Urdu (RTL), Japanese, Korean, Chinese, German, French, Spanish, and more.

---

## System Requirements

* **Operating System:** Windows 10 (64-bit) or Windows 11 (64-bit)
  * *Per-App Output Routing* requires Windows 10 1803+ / Windows 11.
  * *Single-App Multi-Share (Process Loopback)* requires build 20348 or newer. **Windows 10 22H2 (build 19045) does not support this feature.** Use Windows 11 for single-app sharing. System-wide multi-output routing is separate.
* **Build Tools (to compile from source):** [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows.
* **Dependencies:** Only one NuGet package — [NAudio 2.2.1](https://github.com/naudio/NAudio) (MIT License). All DSP, COM/WinRT interop, LAN streaming, and custom UI controls are implemented natively in C# and XAML.

---

## Building from Source

```powershell
# 1. Clone the repository
git clone https://github.com/Emrerkul/SoundOS.git
cd SoundOS

# 2. Run in Debug / Release mode
dotnet run -c Release

# 3. Publish a standalone single-file executable (win-x64)
dotnet publish MultiAudioRouter.csproj -c Release -r win-x64 --self-contained true -o ./publish
```

The standalone `SoundOS.exe` will be generated in the `./publish` folder.

---

## Project Structure

```text
SoundOS/
├── Audio/
│   ├── AudioRouterEngine.cs            # Core WASAPI multi-output routing & hot-plug recovery engine
│   ├── AdaptiveJitterBufferProvider.cs # Ring buffer, EWMA clock-drift compensation & micro-resampling
│   ├── ProcessLoopbackCapture.cs       # Native Win10/11 WASAPI Process Loopback COM interop
│   ├── AppAudioPolicyService.cs        # WinRT IAudioPolicyConfigFactory per-app output switching
│   ├── AppAudioSessionService.cs       # Active audio session enumeration & per-app volume/mute
│   ├── AudioPolicyConfig.cs            # Core Audio IPolicyConfig default device switching
│   ├── EqualizerSampleProvider.cs      # Zero-allocation 10-band Peaking Biquad EQ
│   ├── MicNoiseSuppressorService.cs    # 85 Hz Butterworth HPF + 512-pt FFT Spectral Wiener Denoiser
│   ├── GainSampleProvider.cs           # 0–200% gain, soft-knee limiter, stereo pan, mono & VU metering
│   ├── DelaySampleProvider.cs          # Click-free circular delay line
│   ├── SyncAssistantService.cs         # Metronome click test & acoustic microphone auto-sync
│   ├── LanDeviceConnectService.cs      # TLS PIN-paired PCM cross-PC LAN audio bridge
│   └── ...                             # Loopback wrapper, keep-alive stream, 1 ms multimedia timer
├── Services/                           # Global hotkeys, single instance, tray icon, theme, startup, settings
├── ViewModels/                         # MVVM state management (Main, AppRouting, OutputDevice, Tools)
├── Themes/                             # Custom StudioControls.xaml, DarkTheme.xaml, LightTheme.xaml
├── Localization/ & Locales/            # Runtime localization engine & 40 JSON language packs
├── MainWindow.xaml(.cs)                # Main studio interface
└── MultiAudioRouter.csproj             # .NET 8 WPF project definition (outputs SoundOS)
```

---

## Privacy

SoundOS is **offline-first**. The [update checker](UPDATES.md) only contacts GitHub on request or if you enable daily checks. Automatic downloads are optional. Installation always requires confirmation. It collects **zero telemetry, analytics, or audio recordings**. All DSP, routing, and microphone processing occur strictly in volatile RAM, and DeviceConnect streams exclusively over your local LAN. See [PRIVACY.md](PRIVACY.md) for details.

---

## License & Commercial Use

SoundOS is licensed under the **[PolyForm Noncommercial License 1.0.0](LICENSE)**.

* **Permitted:** You are free to view, clone, compile, use, modify, and share SoundOS for **personal, educational, research, and other noncommercial purposes**, provided you retain the license and copyright notices ([LICENSE](LICENSE), [NOTICE](NOTICE), and [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)).
* **Prohibited without permission:** **Commercial use, resale, paid redistribution, or bundling into a commercial product is strictly prohibited** without a separate written commercial license from the author.

> Required Notice: Copyright (c) 2026 Emre Erkul (https://github.com/Emrerkul/SoundOS)

For third-party open-source attributions (`NAudio`, `.NET 8 Runtime`, `Material Design Icons`), see [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). For binary end-user terms, see [EULA.txt](EULA.txt).
