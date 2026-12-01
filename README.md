# EdgeRec Axis

EdgeRec Axis is an ACAP for Axis cameras (AXIS OS 12, aarch64) that records the camera's own H.264/H.265 video and
analytics metadata to its SD card and serves recordings and live streams over HTTP, so an XProtect driver can use
the camera as its storage. On the camera it is listed as "XProtect EdgeRec Axis"; its internal name is
`edgerec_axis` (the ACAP package, the API path `/local/edgerec_axis/api` and its folder on the SD card).

- Build (on a Linux host with Docker): `./build.sh` → `build/XProtect_EdgeRec_Axis_*.eap`
- Install: the EdgeRec Axis driver installs the app when the camera is added in XProtect, upgrades it when the
  driver ships a newer version, and starts it if it is stopped (the hardware login must be an administrator).
  By hand: camera web page → Apps → Add app. Development builds are unsigned, so the camera needs
  "Allow unsigned apps" turned on; releases must be signed.
- API and on-disk format: [docs/FORMAT.md](docs/FORMAT.md)

Source layout (`app/`): `edgerec_axis.c` main loop and SD card handling, `video.c` capture,
`meta.c` metadata subscriptions, `writer.c` segment writing, `segstore.c` index, recovery
and retention, `live.c` live buffers, `api.c` HTTP API, `common.c` format encoding.

XProtect side (`xprotect/`): `EdgeRecAxisDriver` (MIP Driver Framework driver, shown as "EdgeRec Axis" in group
"EdgeRec"), `EdgeRecAxisSetup` (Event Server plug-in that gives newly added cameras their XProtect settings),
`EdgeRecAxis.Client` (API client), `EdgeRecAxis.XpCheck` and `EdgeRecAxis.Probe` (test tools), `tools/` (install
and configuration scripts).
