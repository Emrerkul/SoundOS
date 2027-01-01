# SoundOS Privacy Policy

**Last Updated:** December 2026

SoundOS is an offline-first Windows desktop audio application. Your privacy is respected by design.

## 1. Data Collection
SoundOS **does not collect, store, transmit, or sell** any personal data, telemetry, analytics, crash reports, usage metrics, or audio recordings to any external server.

## 2. Audio & Microphone Processing
* **System Loopback & Per-App Routing:** All audio capture, resampling, EQ, delay compensation, and routing happen strictly in volatile RAM on your local Windows PC. No audio is ever recorded to disk or sent to the internet.
* **Microphone Noise Suppression & Auto-Sync:** Microphone input is processed strictly in real time in memory and discarded immediately after output.
* **LAN Audio Bridge (DeviceConnect):** When you explicitly start Host or Receiver mode, audio is streamed solely across your **local area network (LAN / Wi-Fi)** to the IP address you enter over TLS/TCP using a host certificate code and a six-digit pairing PIN. Verify the code directly on the host. Only enable hosting on a trusted local network. No cloud relay servers are used.

## 3. Local Settings Storage
SoundOS stores only your preferences (language, theme, saved device levels, EQ presets, and automation toggles) locally on your PC at `%AppData%\SoundOS\settings.json`. One previous readable version is kept beside it as `settings.json.bak` for local recovery.

## 4. Optional software updates
Manual checks and optional daily checks contact GitHub. GitHub receives the IP address and an HTTP user agent with the app version. No account, audio, device list or settings are sent. Automatic checks and downloads are off by default. Checks store local timestamps and the offered version. Signed update files are staged next to SoundOS.exe. A local settings backup is retained at settings.json.before-update during installation.

## Local diagnostics
Up to 100 categorized events are kept in memory. No raw error messages or audio samples are logged by Diagnostics. The dashboard reads process and audio metrics locally. A silent scan does not contact any server or open the microphone. The app only saves a report when you select a file location. A report contains the app and OS versions, timestamps, device types and formats, settings checks, aggregate connection statistics, categorized events and findings. IP addresses, endpoint IDs, PINs and TLS pairing codes are excluded. Device names are opt-in and may contain personal information. A folder synced by another service may upload files independently of SoundOS.

## 5. Contact
For privacy or support inquiries, please open an issue on the official GitHub repository: https://github.com/Emrerkul/SoundOS/issues.
