# OpenDesk

**Use your Android devices as extra Windows screens, with touch and optional stereo audio.**

![License](https://img.shields.io/badge/license-MIT-2ea44f) ![Windows](https://img.shields.io/badge/host-Windows%2010%2F11-0078d4) ![Android](https://img.shields.io/badge/viewer-Android%208%2B-3ddc84) [![Release v0.9.0](https://img.shields.io/badge/release-v0.9.0-2ea44f)](https://github.com/Lostepic/OpenDesk/releases/tag/v0.9.0)

OpenDesk extends your Windows desktop to Android devices over your local network. It is free, open source, and works without an account or cloud service. The Windows host uses the separately installed open-source Virtual Display Driver to create up to two independent displays.

![OpenDesk 0.9.0 Windows dashboard with live previews of a Show 5 and a Show 8 using sample desktops](https://raw.githubusercontent.com/Lostepic/OpenDesk/b0d98ef7aa0319820010612d66f6bf6b77eb6657/docs/images/windows-host.png)

## Why OpenDesk?

I wanted to extend my Windows desktop onto my Echo Show devices, which I had flashed with Android, and use them as external displays. The other solutions I found were paid or offered only a free trial, so I built OpenDesk with the help of AI.

## Downloads

**OpenDesk 0.9.0**

| Device | Download |
| --- | --- |
| Windows PC (x64) | [Windows host ZIP](https://github.com/Lostepic/OpenDesk/releases/download/v0.9.0/OpenDesk-0.9.0-win-x64.zip) |
| Echo Show running Android or another Android 8.0+ device | [Android viewer APK](https://github.com/Lostepic/OpenDesk/releases/download/v0.9.0/OpenDesk-Viewer-0.9.0.apk) |

Extract the ZIP and launch **OpenDesk.exe**. Install the same APK on each Android display. The Windows host includes its .NET runtime. Extended displays also require the separate [Virtual Display Driver](#virtual-display-driver).

[Release notes](https://github.com/Lostepic/OpenDesk/releases/tag/v0.9.0) · [Changelog](CHANGELOG.md)

## Features

- Discover a Windows PC on the local network or enter its IP address.
- Extend Windows to two Android devices, with display positions remembered between connections.
- Reconnect approved viewers automatically while their app is open.
- Use tap, drag and multi-touch gestures in compatible Windows applications.
- Mirror a Windows playback device to either or both paired Android displays.
- Select a live device preview to see its decoded FPS and draw delay, or change touch and audio for that display.
- Choose a stream quality under **Connection**. The LAN profile targets 60 fps at up to 1280 × 800. Static desktops send heartbeats until the image changes.
- Share a selected display with a browser using a session link.

## The Windows dashboard

Select a display card to see its stream and change its audio or touch settings. The previews, addresses and measurements in these screenshots are examples.

**Draw delay** estimates the time from the start of Windows capture to the Android viewer’s next rendering opportunity after decoding the image. It includes encoding, transmission, decoding and the feedback packet’s return trip. Physical panel scanout adds further delay. The value clears when the viewer stops drawing fresh frames.

![Selectable Echo Show cards with example desktop previews](https://raw.githubusercontent.com/Lostepic/OpenDesk/b0d98ef7aa0319820010612d66f6bf6b77eb6657/docs/images/connected-devices.png)

## Getting started

1. Install the signed Virtual Display Driver and configure one virtual monitor per Android viewer. See [Virtual Display Driver](#virtual-display-driver) for the recommended build and setup.
2. Extract the Windows ZIP and open **OpenDesk.exe**. Under **Connection**, select the network adapter connected to your devices.
3. Install the viewer APK on Android 8.0 or later with Android System WebView. Open **OpenDesk Viewer**, select your PC, and compare the code shown under **Pair Android viewer** on Windows and tap **Code matches** on Android. Approve each device on Windows. Devices paired before 0.7.1 need to pair again.
4. Arrange the new screens in Windows Display Settings. OpenDesk remembers the positions. Touch **Show controls** to reveal viewer controls in full-screen mode.

The host and viewers need to be on the same local subnet. Allow the host on a Private Windows network for UDP 47825 and TCP 47825–47827. Browser sharing uses TCP 47824. Starting with the 0.7 series, pairing credentials, video and touch use TLS. The Android app verifies the host certificate against the certificate saved during pairing. Verify the same fingerprint before accepting the self-signed certificate in a browser. Discovery uses UDP to advertise the host and port. Earlier releases use unencrypted transport. Approved viewers can control Windows while touch control is enabled. Keep your Android app signing key private when building your own updates.

### Play PC audio on the Shows

With the 0.9.0 host and viewer, choose the speakers, headphones or HDMI output your apps play through under **Connection → Audio mirroring → Parent playback device**. Under **Displays**, select a Show and tick **Mirror PC audio on this display**. Repeat for the second Show. Clear either checkbox to stop sound on that device. OpenDesk remembers the parent and each paired Show’s choice.

Windows continues playing locally. OpenDesk copies the selected output’s shared-mode mix once and sends 48 kHz stereo audio over each enabled viewer’s encrypted session. The Show’s media volume controls its speaker level. The Android viewer uses the native low-latency audio output and skips stale packets after Wi-Fi stalls. There is still a delay relative to the local speakers. If you unplug or change the Windows output, click **Refresh outputs** and select the device you want to copy.

## Virtual Display Driver

For two extended displays, use a signed driver build that includes [the upstream multi-monitor swapchain fix](https://github.com/VirtualDrivers/Virtual-Display-Driver/pull/482). The upstream 25.7.23 release predates that fix and can cause stutter on physical monitors while two virtual displays are active, even when OpenDesk is closed.

The tested build is **26.9.19.60 x64** from upstream commit `68043d9`. With two Echo Shows streaming, the longest measured frame interval in a repeatable bottom-edge window drag fell from 558 ms to 23 ms after updating the driver. [Upstream build and artifacts](https://github.com/VirtualDrivers/Virtual-Display-Driver/actions/runs/35440900023)

- For a first install, use the upstream [Virtual Display Driver setup instructions](https://github.com/VirtualDrivers/Virtual-Display-Driver) to create the Windows device. Configure one virtual monitor per viewer and add each panel's native resolution if it is missing. The Echo Show 8 uses 1280 × 800 and the Echo Show 5 tested here uses 960 × 480.
- For an existing installation, sign in to GitHub and download **VDD-x64-Release-signed** from the upstream build. GitHub lists 18 December 2026 as the artifact's expiry date. After it expires, use a newer signed package once the maintainers publish one that includes the fix.
- The SHA-256 of the tested GitHub artifact ZIP is `e4ab035d559ee24026c30413fcf008ee8f32d607764b277c25d560b0d0782c8e`. Check it with `Get-FileHash` and verify that the extracted `MttVDD.cat` has a valid **SignPath Foundation** signature. Update the existing driver from the extracted package with the command below in an administrator PowerShell window. Windows may briefly reset the displays.

```powershell
pnputil /add-driver .\MttVDD.inf /install
```

### Start OpenDesk at sign-in

Keep the Windows build in a permanent folder. Press **Win+R**, enter `shell:startup`, and add a shortcut to `OpenDesk.exe` in the folder that opens. After Windows sign-in, approved Shows reconnect automatically while OpenDesk Viewer is open.

## Build

The current Windows source targets Windows 10 version 2004 or later. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and build the host on Windows:

```powershell
dotnet publish .\Windows\OpenDesk.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -o .\dist\win-x64
```

`Windows/` contains the host and browser viewer. `Android/` contains the native viewer. `docs/images/` contains the README screenshots.

For Android, install a JDK, Android 35 platform and Build Tools 35.0.0. Create a PKCS#12 signing key with alias `opendesk-viewer`, set `OPENDESK_SIGNING_PASSWORD` in your shell and run:

```powershell
.\Android\build.ps1 -PlatformJar "$env:ANDROID_HOME\platforms\android-35\android.jar" -BuildTools "$env:ANDROID_HOME\build-tools\35.0.0" -SigningKey "C:\path\to\opendesk-viewer.p12"
```

Retain the signing key securely to install future builds over existing installations. The app uses JPEG streaming. Frame rates are targets and depend on the PC, network and viewer. Pinch-to-zoom requires support in the Windows application receiving the gesture.

## AI and contributions

OpenDesk was made with the help of AI and is provided without guarantees or warranty. Pull requests, fixes, improvements and other contributions are welcome.

## License

OpenDesk is available under the [MIT License](LICENSE). The separate Virtual Display Driver and .NET runtime have their own licenses. Runtime notices are included in the Windows download.
