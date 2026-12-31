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
SoundOS stores only your preferences (language, theme, saved device levels, EQ presets, and automation toggles) locally on your PC at `%AppData%\SoundOS\settings.json`.

## 4. Optional software updates
Manual checks and optional daily checks contact GitHub. GitHub receives the IP address and an HTTP user agent with the app version. No account, audio, device list or settings are sent. Automatic checks and downloads are off by default. Checks store local timestamps and the offered version. Signed update files are staged next to SoundOS.exe. A local settings backup is retained at settings.json.before-update during installation.

## 5. Contact
For privacy or support inquiries, please open an issue on the official GitHub repository: https://github.com/Emrerkul/SoundOS/issues.
