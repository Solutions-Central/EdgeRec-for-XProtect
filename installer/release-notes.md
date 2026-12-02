**Install:** EdgeRec for XProtect is a single installer per server. Download `EdgeRec-for-XProtect-{version}.msi` and run it on each XProtect server and Management Client computer, starting with the Management Server. It installs only what each computer needs, and it upgrades earlier versions in place:

- Management Server: puts the installer at the bottom of the administrator download page (`http://<management server>/installation/admin/`), so the other computers can download it from there.
- Recording Server: the EdgeRec drivers (EdgeRec Axis), each with the camera app it installs on cameras (the Recording Server restarts).
- Event Server: the EdgeRec plug-in, which sets up newly added cameras (the Event Server restarts).
- Management Client: Devices → EdgeRec (restart the Management Client to see it).

**Add Cameras:** Management Client → Add Hardware → Manual → driver **EdgeRec Axis** (group EdgeRec), with an administrator login of the camera. Each camera needs an SD card. The Axis camera app is not signed by Axis yet, so the camera must allow unsigned apps (camera web page → Apps → Allow unsigned apps).

**In the Management Client:** Devices → **EdgeRec** shows every EdgeRec camera: storage, recording time on each card, data written and video recorded per day, health, and reports (HTML or CSV). Devices → EdgeRec → **Cameras** lists the cameras by camera family (EdgeRec Axis); select the family for its camera app updates, or a camera for its own page.

**Update Cameras:** EdgeRec Axis → Check for Updates → Update Selected or Update All. Settings and recordings on the cameras are kept.

`EdgeRec_for_XProtect_<app version>_aarch64.eap` is the Axis camera app on its own (AXIS OS 12, ARTPEC-8/9). The installer and the update button use it; you do not need to download it.
