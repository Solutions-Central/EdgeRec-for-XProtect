# XProtect EdgeRec Axis

EdgeRec provides on camera SD Card recording to save server hardware resources that would have otherwise been needed for motion detection and video storage.

EdgeRec Axis turns an Axis camera's SD card into the recorder for Milestone XProtect. The camera records its own
H.264/H.265 video and analytics metadata to the card; XProtect plays recordings back from the card, shows live video
from the camera, and records only the metadata (for metadata search). No video is stored on the recording server.

| Part | Where it runs | What it does |
|------|---------------|--------------|
| `app/` — camera app (ACAP), shown as "XProtect EdgeRec Axis" | Axis camera, AXIS OS 12, ARTPEC-8/9 (aarch64) | Records video, scene metadata and activity to the SD card; serves recordings and live streams (full resolution, plus a small live-only stream for multi-camera views) over HTTP |
| `xprotect/EdgeRecAxisDriver` — driver "EdgeRec Axis" (group "EdgeRec") | Recording Server (MIP Driver Framework) | Live video and metadata, playback from the card, stream and image settings from XProtect; installs, upgrades and starts the camera app |
| `xprotect/EdgeRecAxisPlugin` — plug-in "EdgeRec Axis" | Event Server and Management Client (MIP plug-in) | Gives newly added cameras their XProtect settings; turns on adaptive streaming in the Smart Client profiles; adds the **EdgeRec** node under Devices: every EdgeRec Axis camera with its app version, SD card use, card life and recording time, and updates of one, several or all cameras from this repository's releases |

## Installing a release

Download `EdgeRecAxis-XProtect-<version>.zip` from [Releases](../../releases) and unzip it on the XProtect server.

1. **Recording Server:** in an administrator PowerShell, `tools\deploy-driver.ps1 -Source .\MIPDrivers\EdgeRecAxis`
   (installs to `%ProgramFiles%\Milestone\MIPDrivers\EdgeRecAxis` and restarts the Recording Server).
2. **Event Server:** `tools\deploy-plugin.ps1 -From .\MIPPlugins\EdgeRecAxis` (installs to
   `%ProgramFiles%\Milestone\MIPPlugins\EdgeRecAxis` and restarts the Event Server).
3. **Every Management Client computer:** close the Management Client, then
   `tools\deploy-plugin.ps1 -From .\MIPPlugins\EdgeRecAxis -ManagementClientOnly`.
4. **Add cameras:** Management Client → Add hardware → Manual → driver **EdgeRec Axis** (group EdgeRec), with an
   administrator login of the camera. The driver installs the camera app; the plug-in sets the camera up (no recording
   on the recording server, playback from the SD card, both live streams "When needed", metadata recorded for search).

The camera needs an SD card. Until releases are signed by Axis, the camera must allow unsigned apps (camera web page →
Apps → Allow unsigned apps).

**Updating cameras:** Management Client → Devices → **EdgeRec** → *Check for updates*, then *Update selected* or
*Update all*. The Management Client downloads the camera app from the latest release here and the recording server
installs it; settings and recordings on the cameras are kept.

## Building

- Camera app (Linux with Docker): `./build.sh` → `build/XProtect_EdgeRec_Axis_<version>_aarch64.eap`
- XProtect parts (.NET SDK; targets .NET Framework 4.8 and .NET Standard 2.0): `dotnet build -c Release` in
  `xprotect/EdgeRecAxisDriver` and `xprotect/EdgeRecAxisPlugin`. The driver uses `XpMetadata.Core` from the
  xp-metadata repository, checked out next to this one (`../xp-metadata`).
- Release files: `./release.sh` → `dist/`

API and on-disk format: [docs/FORMAT.md](docs/FORMAT.md).

Camera app source (`app/`): `edgerec_axis.c` main loop and SD card handling, `video.c` recording stream,
`substream.c` small live stream, `meta.c` metadata subscriptions, `writer.c` segment writing, `segstore.c` index,
recovery and retention, `live.c` live buffers, `api.c` HTTP API, `config.c` settings, `common.c` format encoding.

XProtect side (`xprotect/`): `EdgeRecAxisDriver`, `EdgeRecAxisPlugin`, `EdgeRecAxis.Client` (camera API client),
`EdgeRecAxis.XpCheck` and `EdgeRecAxis.Probe` (test tools), `tools/` (install and configuration scripts).
