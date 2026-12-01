# EdgeRec Axis

EdgeRec Axis is an ACAP for Axis cameras (AXIS OS 12, aarch64) that records the camera's own H.264 video and
analytics metadata to its SD card and serves recordings and live streams over HTTP, so an
XProtect driver can use the camera as its storage. Its internal name is `edgerec`: the ACAP package, the API path `/local/edgerec/api` and the folder on the SD card keep that name.

- Build (on a Linux host with Docker): `./build.sh` → `build/EdgeRec_Axis_*.eap`
- Install: camera web page → Apps → Add app (requires "Allow unsigned apps" for dev builds)
- API and on-disk format: [docs/FORMAT.md](docs/FORMAT.md)

Source layout (`app/`): `edgerec.c` main loop and SD card handling, `video.c` capture,
`meta.c` metadata subscriptions, `writer.c` segment writing, `segstore.c` index, recovery
and retention, `live.c` live buffers, `api.c` HTTP API, `common.c` format encoding.
