# EdgeRec for XProtect

A Solutions Central solution. Not a Milestone Systems product.

EdgeRec provides on camera SD Card recording to save server hardware resources that would have otherwise been needed for motion detection and video storage.

EdgeRec turns each camera's SD card into the recorder for XProtect. The camera records its own H.264/H.265
video and analytics metadata to the card; XProtect plays recordings back from the card, shows live video from the
camera, and records only the metadata (for metadata search). No video is stored on the recording server.

## Camera Families

| Family | Status | Camera Side |
|--------|--------|-------------|
| **EdgeRec Axis** | Available | Camera app (ACAP) for AXIS OS 12, ARTPEC-8/9 (aarch64), shown on the camera as "EdgeRec for XProtect" |
| Others to follow | | |

Every family uses the same XProtect plug-in, the same Management Client pages and the same single installer; each has
its own XProtect driver and camera app.

## Installing

EdgeRec for XProtect is a single installer per server: download **`EdgeRec-for-XProtect-<version>.msi`** from
[Releases](../../releases) and run it on each XProtect server and Management Client computer. It looks at what XProtect
has on the computer and installs only what that computer needs (it never restarts the computer). Install it on the
Management Server first: it adds itself to the bottom of the Management Server's administrator download page
(`http://<management server>/installation/admin/`), where the Recording Server, Event Server and Management Client
computers can download it.

| On a Computer With | It Installs | And |
|--------------------|-------------|-----|
| Management Server | the installer on the administrator download page | |
| Recording Server | the EdgeRec drivers, each with the camera app it puts on cameras | restarts the Recording Server |
| Event Server | the EdgeRec plug-in (sets up newly added cameras) | restarts the Event Server |
| Management Client | the EdgeRec plug-in (Devices → EdgeRec) | restart the Management Client to see it |

It upgrades earlier versions in place (XProtect EdgeRec 0.8-0.9, XProtect EdgeRec Axis 0.7).

**Adding Axis cameras:** Management Client → Add Hardware → Manual → driver **EdgeRec Axis** (group EdgeRec), with an
administrator login of the camera. The driver installs the camera app; the plug-in sets the camera up (no recording on
the recording server, playback from the SD card, both live streams "When needed", metadata recorded for search).
Each camera needs an SD card. Until the app is signed by Axis, the camera must allow unsigned apps (camera web page →
Apps → Allow unsigned apps).

## In the Management Client

- **Devices → EdgeRec:** every EdgeRec camera on the site: cameras online, shortest recording time, storage used, data
  written and video recorded per day (30 days), recording time on each card, SD card storage and card life, and a
  camera table. **Create Report** writes a complete, storage and retention, recording history, or health and versions
  report for all cameras, a family's or one camera's, over 7, 14 or 30 days, as HTML (with charts; print it to PDF) or CSV.
- **Devices → EdgeRec → Cameras → EdgeRec Axis:** the family's cameras with firmware, app versions and streams, and
  camera app updates: *Check for Updates*, then *Update Selected* or *Update All*. The Management Client downloads the
  camera app from the latest release here and the recording servers install it; settings and recordings are kept.
- **A camera:** status, recording time on the card, card use and life, video recorded per hour (24 hours), data
  written per day (30 days), camera, app, recording and SD card details, app update, the camera's web page.

To update the XProtect side, run the newer MSI.

## Repository

| Folder | What It Is |
|--------|-----------|
| `cameras/axis/` | EdgeRec Axis camera app (C, Axis ACAP Native SDK); `build.sh` builds it in Docker; `tools/` camera test scripts |
| `xprotect/EdgeRec.Plugin/` | The EdgeRec plug-in (Event Server and Management Client), for every family; `Products.cs` lists the families |
| `xprotect/axis/` | EdgeRec Axis on the XProtect side: `EdgeRecAxisDriver` (MIP Driver Framework), `EdgeRecAxis.Client` (camera API client), `EdgeRecAxis.Probe` (test tool) |
| `xprotect/tools/` | `EdgeRec.XpCheck` (checks a site through the MIP SDK; renders the Management Client pages), install and configuration scripts |
| `xprotect/lib/` | Compiled `XpMetadata.Core` (used when `../xp-metadata` is not checked out next to this repository) |
| `installer/` | The EdgeRec for XProtect single installer (WiX 5) and `DownloadPage.ps1`, which puts it on the Management Server's download page |
| `docs/FORMAT.md` | The EdgeRec camera API and recording format every camera app implements |
| `VERSION` | The suite version (each camera app has its own) |

## Building

GitHub builds everything on every push (`.github/workflows/build.yml`): each camera app on Linux (one job per family;
EdgeRec Axis uses Axis's ACAP SDK in Docker), then the drivers, the plug-in and the MSI on Windows. Pushing a tag
`vX.Y.Z` that matches `VERSION` publishes a release; `vX.Y.Z-rc.1` publishes a pre-release, which the update button
ignores.

By hand: `cameras/axis/build.sh` (Linux with Docker) → `cameras/axis/build/EdgeRec_for_XProtect_<version>_aarch64.eap`,
then on Windows with the .NET SDK and WiX 5: `installer\build-msi.ps1` → `dist\`.

**Adding a Camera Family:** a camera app under `cameras/<family>/` that implements [docs/FORMAT.md](docs/FORMAT.md), a
driver under `xprotect/<family>/` that answers the same driver commands under its own prefix, an entry in
`xprotect/EdgeRec.Plugin/Products.cs`, the family in the workflow's matrix, and its files in `installer/EdgeRec.wxs`.
