<p align="center"><img src="assets/icon-512.png" width="200" alt="HubScreen icon"></p>

<h1 align="center">HubScreen</h1>

<p align="center">
A native Windows app for USB hubs with a screen: the <b>HMLab HUB Pro</b>, <b>HM AudioX</b>, <b>HM HubX</b><br>
and <b>Jadot V1 / V1 Pro</b>, replacing the hmlab.tech and jadot.cn web tools.<br>
Put images and GIFs on the hub's screen, change its display settings, and on the HUB Pro<br>
watch the bus voltage and per-port current live. No browser needed.
</p>

<p align="center">
<a href="https://github.com/toasty-wheeler/HubScreen/releases/latest"><b>Download the latest release</b></a><br>
<sub>Windows 10/11 · a single 250 KB exe, nothing to install (uses the .NET Framework 4.8 built into Windows)</sub>
</p>

<p align="center"><img src="docs/hub.gif" width="560" alt="The hub showing an image put on it with HubScreen"></p>

## Compatible devices

HubScreen finds whichever of these is plugged in and shows the settings that device has.

| Device | USB ID | Connects as | Images & GIFs | Screen settings | Power graph | Status |
|---|---|---|---|---|---|---|
| **HMLab HUB Pro** (shows up as “HM HUB”) | `C019:0401` | COM port | Album of separate images, read back | Startup page, orientation, brightness, sleep, slideshow, gestures, page styles | Voltage + current per port | Tested on real hardware |
| **HM AudioX** | `C019:B100` | COM port | One animation | Brightness, sleep, glitch effect, current page, power page style | Shown on the hub only | Built from the hmlab.tech web driver, not tested on hardware yet |
| **HM HubX** | `C019:B300` | COM port | One animation | Brightness, sleep, glitch effect, current page, tilt to change page | Shown on the hub only | Built from the hmlab.tech web driver, not tested on hardware yet |
| **Jadot V1 / V1 Pro** (佳点, jadot.cn) | `0483:66AA`, `0483:66AB`, `2E3C:5753` | WinUSB | One animation | Brightness, orientation, sleep | Not sent to the PC | Built from the jadot.cn web tool, not tested on hardware yet |

Not supported: the HM LinkX, the 320×240 Jadot V2, and Jadot firmware that only accepts its compressed GFM3 format (HubScreen says so when it connects). HubScreen never updates a device's firmware; use the maker's web tool for that.

If an untested device misbehaves, open an issue and paste the log (the Hub tab › Copy log).

## Screenshots

### HMLab HUB Pro
<p align="center"><img src="docs/window.png" alt="HubScreen with an HMLab HUB Pro"></p>

### HM AudioX
<p align="center"><img src="docs/audiox.png" alt="HubScreen with an HM AudioX"></p>

### HM HubX
<p align="center"><img src="docs/hubx.png" alt="HubScreen with an HM HubX"></p>

### Jadot V1 / V1 Pro
<p align="center"><img src="docs/jadot.png" alt="HubScreen with a Jadot V1 Pro"></p>
