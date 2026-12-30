# Architecture

Kiyo Control for Windows is a C#/.NET port of [kiyo-control](https://github.com/f0ns/kiyo-control) for macOS. The
camera logic is kept separate from the UI so it can be tested without hardware and reused by other front ends.

## Projects

| Project | What it is |
|---|---|
| `src/Kiyo.Core` | Platform-independent logic: control map, Razer commands, profiles, backups, zoom presets, `CameraController`, and the assistant tools (`CameraTools`, `McpServer`). Talks to hardware only through `ICameraBackend`. |
| `src/Kiyo.Windows` | `ICameraBackend` for Windows, through the in-box camera driver (`usbvideo.sys`), so other apps keep streaming. Also the named pipe between `kiyoctl mcp` and the app. |
| `src/KiyoControl` | WPF app: settings panel, live preview (`Windows.Media.Capture` frame reader), tray icon. |
| `src/kiyoctl` | Command-line tool, including a read-only `probe` that dumps what the driver reports, and `mcp`, the server AI assistants start. |
| `tests/Kiyo.Core.Tests` | xUnit tests for `Kiyo.Core`, against an in-memory fake camera. |
| `tests/Kiyo.Windows.Tests` | xUnit tests for the named pipe. |

## Build and test

Requires the .NET 10 SDK.

```powershell
dotnet test
dotnet run --project src\KiyoControl
```

Set the environment variable `KIYO_CONTROL_DATA` to a folder to keep profiles, backups and app settings there instead
of in `%APPDATA%\KiyoControl`, so testing doesn't touch your own.

CI runs the tests and builds the app and CLI on every push (`.github/workflows/build.yml`).

## Releases

Releases are built by `.github/workflows/release.yml` when a version tag is pushed:

1. Add a `## x.y.z — date` section to `CHANGELOG.md` and commit it. It becomes the release notes.
2. Tag and push:

   ```powershell
   git tag v0.3.0
   git push origin v0.3.0
   ```

The workflow runs the tests, publishes the app and `kiyoctl` self-contained for win-x64 (users need no .NET), packages
them with [Velopack](https://velopack.io) (`vpk`, pinned in `dotnet-tools.json`) and publishes a GitHub Release with
`KiyoControl-win-Setup.exe`, a portable zip and the update packages. Installed copies find new releases there.

`Program.Main` runs `VelopackApp.Build().Run()` before anything else, which handles install, update and uninstall
hooks. `Updater` checks GitHub 30 seconds after start and every 12 hours, downloads in the background, and applies
the update on quit or from **Restart to Update** in the tray. Copies run from source don't check for updates.

To try packaging locally:

```powershell
dotnet tool restore
dotnet publish src\KiyoControl -c Release -r win-x64 --self-contained -o publish
dotnet publish src\kiyoctl -c Release -r win-x64 --self-contained -o publish
dotnet vpk pack --packId KiyoControl --packVersion 0.0.1 --packDir publish --mainExe KiyoControl.exe --packTitle "Kiyo Control" --icon src\KiyoControl\Assets\app.ico --shortcuts StartMenuRoot
```

Releases are not code-signed yet, so SmartScreen warns on first run. `vpk pack` accepts `--signParams` (signtool)
or Azure Trusted Signing options once a certificate is available.

## How the Windows backend reaches the camera

- **Standard controls** (zoom, pan, tilt, focus, exposure, brightness, white balance…) go through DirectShow's
  `IAMCameraControl` and `IAMVideoProcAmp` on the camera's capture filter.
- **Anti-flicker** is the video proc-amp power-line-frequency property (id 13), which DirectShow has no enum value for.
- **Razer settings** are 8-byte commands written to the camera's vendor extension unit
  (GUID `23e49ed0-1178-4f31-ae52-d2fb8a8d3b48`, selector 1) through `IKsControl` with a `KSP_NODE` request; the camera
  acknowledges on selector 2, which can't be used to read the current settings. Command layouts come from USB captures of Synapse documented in
  [cameractrls issue #19](https://github.com/soyersoyer/cameractrls/issues/19).
- **Firmware version** comes from a read-only Razer command (`c0 03 01`), in the numbering Razer's updater uses
  (`1.0.6.1`). Without an answer it falls back to `REV_xxxx` in the hardware id, which is numbered differently (`8.21`).

## Settings that need the video stopped

The Pro Ultra picks up HDR, lens correction and MJPEG quality only when a stream starts, and ignores the command while
it streams. `RazerCommand.StreamSettingOf` marks these commands. `CameraController` sends them through
`WithStreamStopped`, which the app sets to `PreviewController.WhileStopped`: stop the preview, send, start it again,
and only when the camera doesn't have the value yet. Checked on a Pro Ultra on Windows: sent while streaming, HDR
changed nothing; sent with the preview stopped, HDR and lens correction took effect. An app other than Kiyo Control
that is streaming can't be stopped, so the setting is lost then.

`WhileStopped` blocks the UI thread (about 0.6 s) so that a SAVE right after includes the new setting. For that to be
safe, `PreviewController` does its camera work on background threads and never waits for the UI thread.

## AI assistants

An assistant starts `kiyoctl mcp`, which speaks MCP over stdin and stdout (`McpServer`) and passes each tool call to
the running app over a named pipe (`AssistantPipe`). The app runs it on the UI thread with `CameraTools`, on the same
`CameraController` the window uses. If the app isn't running, `kiyoctl` starts it in the tray, but only when the user has
allowed assistants.

The pipe exists only while that switch is on. Its access list allows the current user and denies network logons, the
name contains the user's SID, and the app refuses to share a name that is already taken.

## Finding cameras

`WindowsCameraBackend.ListCameras()` reads DirectShow's video devices and keeps those whose device path names a
USB vendor and product id (virtual cameras such as OBS's have none). `CameraDiscovery` in the core classifies them
(supported, unsupported Razer, other) and chooses which one to connect to: the one the user picked last, else the
first supported one. A camera is identified by its device path; Media Foundation (used by the preview) lists the
same camera under a different interface GUID, so paths are compared up to that GUID (`CameraDiscovery.SameDevice`).

Adding a model means adding a `KiyoDevice` with its USB ids, whether it can stream 4K, and `RazerCommands: false`
unless its extension-unit commands are documented. On Windows the standard controls go through DirectShow, so no
UVC unit ids are needed.

## Keeping in sync with the macOS version

This project has its own version numbers and records which macOS version it is based on (currently 0.9.0).
When [f0ns/kiyo-control](https://github.com/f0ns/kiyo-control) changes the command list, the control map or the
profile format, port the change to `Kiyo.Core` with its tests. After porting a new upstream release, update:

- `ProjectInfo.UpstreamVersion` in `Kiyo.Core`, shown in the app's ⋯ menu and tray menu ("based on macOS 0.9.0")
- the "based on" sentence near the top of the README
- the "Based on …" line of the new changelog entry, which also becomes the release notes

## Differences from the macOS version

The macOS app sends raw UVC requests over USB. Windows doesn't allow that while its camera driver owns the device,
so some things are expressed differently:

| | macOS | Windows |
|---|---|---|
| Razer extension unit | UVC unit 6 | A kernel-streaming topology node, found on connect by probing the device-specific nodes (node 2 on the tested camera). |
| Auto exposure / focus / white balance | Separate UVC controls | An *auto* flag on the value property. `Kiyo.Core` keeps the UVC values (auto exposure 8 = auto, 1 = manual) so profiles read the same. |
| Pan / tilt | Arc-seconds (±36000) | Degrees (±10) |
| Anti-flicker | Off / 50 Hz / 60 Hz | The Kiyo Pro Ultra reports 50 Hz and 60 Hz only, so the app offers only those. |
| USB firmware version | `bcdDevice` from IOKit | `REV_xxxx` from the hardware id |
| Assistant connection | Unix socket | Named pipe |

## Rules for changes

- Never send guessed commands to the Razer extension unit. Add only command layouts confirmed from USB captures of
  Synapse or already used by the macOS version, with a byte-layout test like those in `RazerCommandTests`.
- The app never sends the save-to-camera command on its own; it does so only when the user presses SAVE (or lets an
  assistant save) after changing a Razer setting, after taking a backup.
- Changes to the shared camera logic (Razer commands, control map, profile format) are worth proposing upstream in
  [f0ns/kiyo-control](https://github.com/f0ns/kiyo-control) too.
