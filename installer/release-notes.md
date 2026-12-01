**Install:** download `XProtect-EdgeRec-Axis-{version}.msi` and run it on every computer with an XProtect Recording Server, Event Server or Management Client. It installs only what each computer needs:

- Recording Server: the EdgeRec Axis driver, with the camera app it installs on cameras (the Recording Server restarts).
- Event Server: the EdgeRec Axis plug-in, which sets up newly added cameras (the Event Server restarts).
- Management Client: the EdgeRec node under Devices (restart the Management Client to see it).

Then add cameras: Management Client → Add hardware → Manual → driver **EdgeRec Axis** (group EdgeRec), with an administrator login of the camera. Each camera needs an SD card. This build is not signed by Axis yet, so the camera must allow unsigned apps (camera web page → Apps → Allow unsigned apps).

**Update cameras:** Management Client → Devices → EdgeRec → Check for updates → Update selected or Update all. Settings and recordings on the cameras are kept.

`XProtect_EdgeRec_Axis_{version}_aarch64.eap` is the camera app on its own (AXIS OS 12, ARTPEC-8/9). The installer and the update button use it; you do not need to download it.
