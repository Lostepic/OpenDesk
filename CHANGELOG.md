# Changelog

## 0.9.1 — 3 December 2026

- Added the OpenDesk logo to the Windows dashboard, taskbar and executable, and to the Android viewer’s launcher icon.

## 0.9.0 — 3 December 2026

- Select either connected display from a live preview of its desktop. View decoded FPS and estimated draw delay, and choose touch and audio separately for each paired device.
- Added a 60 fps LAN profile for Echo Show panels, frame-driven capture, and a two-frame delivery window. The Android WebView presents decoded images directly and acknowledges static-screen heartbeats.
- Paired viewers measure their offset from the host clock and gently correct audio timing during playback. Physical speaker delay varies by device and network. The Android viewer requests low-latency Wi-Fi during foreground streaming, including muted sessions.

## 0.8.1 (source)

- Play encrypted stereo audio through Android’s native low-latency output with timestamped packets, bounded buffering and Wi-Fi latency optimization while mirroring.
- Discard stale audio on congested connections and keep silent sessions ready for playback.

## 0.8.0 (source)

- Mirror a selected Windows playback device to one or both paired Android displays while it continues playing locally.
- Remember each viewer’s audio setting and the selected parent across reconnects. Android viewer 0.8.0 can start playback automatically.

## 0.7.4 (Windows source)

- Use per-monitor Windows Graphics Capture for Android streams and fall back to GDI where capture is unavailable.
- Skip identical frames and reduce capture work on static displays.
- Document the tested signed virtual display driver build with the multi-monitor stutter fix and Windows sign-in setup.

## 0.7.3 (Windows host)

- Hold the last frame on each Android display while a window is dragged on another monitor.

## 0.7.2

- Reorganized the Windows host into Android displays, connection settings and browser sharing sections.
- Added a persistent footer with the Windows build version and a GitHub repository link.
- Includes Android viewer 0.7.1.

## 0.7.1

- Compare a pairing code on both screens and confirm on Android.
- Remember the virtual monitor assigned to each paired viewer.
- Receive newer frames during decoding so slow viewers can skip stale frames.

## 0.7.0

- Encrypts pairing, screen sharing and touch input with TLS.
- Pairs Android devices using a verified host fingerprint and Windows approval. Existing devices pair again once.
- Requires Android 8.0 or later and matching 0.7.0 host and viewer builds.

## 0.6.0

- Added multi-touch gestures, including pinch-to-zoom in supported Windows apps.
- Added live streaming quality controls for Android viewers and reduced encoding work for unchanged frames.
- Preserved remembered devices, automatic reconnection, display positions and per-device virtual displays from earlier versions.
- Includes Android viewer 0.5.0.
