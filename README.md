# EdgeRec Axis

EdgeRec Axis is an ACAP for Axis cameras (AXIS OS 12, aarch64) that records the camera's own H.264/H.265 video and
analytics metadata to its SD card and serves recordings and live streams over HTTP, so an XProtect driver can use
the camera as its storage. On the camera it is listed as "XProtect EdgeRec Axis"; its internal name is
`edgerec_axis` (the ACAP package, the API path `/local/edgerec_axis/api` and its folder on the SD card).

- Build (on a Linux host with Docker): `./build.sh` → `build/XProtect_EdgeRec_Axis_*.eap`
- Install: camera web page → Apps → Add app (requires "Allow unsigned apps" for dev builds)
- API and on-disk format: [docs/FORMAT.md](docs/FORMAT.md)

Source layout (`app/`): `edgerec_axis.c` main loop and SD card handling, `video.c` capture,
`meta.c` metadata subscriptions, `writer.c` segment writing, `segstore.c` index, recovery
and retention, `live.c` live buffers, `api.c` HTTP API, `common.c` format encoding.

XProtect side (`xprotect/`): `EdgeRecAxisDriver` (MIP Driver Framework driver, shown as "EdgeRec Axis" in group
"EdgeRec"), `EdgeRecAxisSetup` (Event Server plug-in that gives newly added cameras their XProtect settings),
`EdgeRecAxis.Client` (API client), `EdgeRecAxis.XpCheck` and `EdgeRecAxis.Probe` (test tools), `tools/` (install
and configuration scripts).
