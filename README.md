# FanPilot

[![Latest release](https://img.shields.io/github/v/release/kabalzo/FanPilot)](https://github.com/kabalzo/FanPilot/releases/latest)
[![License: Unlicense](https://img.shields.io/badge/license-Unlicense-blue.svg)](LICENSE)
![Windows 10/11 x64](https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

A lightweight, modern hardware monitor and fan controller for Windows. It combines the
sensor coverage of [Open Hardware Monitor](https://github.com/openhardwaremonitor/openhardwaremonitor)
(through its maintained successor, LibreHardwareMonitor) with
[FanControl](https://github.com/Rem0o/FanControl.Releases)-style fan curves. It adds
always-on logging, a history that shows which programs were running at any moment, alerts,
and a live tray icon with a pop-up panel.

**[Download FanPilot-Setup.exe](https://github.com/kabalzo/FanPilot/releases/latest)** (Windows 10/11 x64)

![Overview page](docs/screenshots/overview.png)

| Fans & curves | History | Tray panel |
|---|---|---|
| ![Fans page](docs/screenshots/fans.png) | ![History page](docs/screenshots/history.png) | ![Tray panel](docs/screenshots/tray-panel.png) |

* **Service**: `FanPilot.Service.exe` runs as a Windows service (registered with NSSM). It
  starts at boot before anyone signs in, reads every sensor once a second, drives the fans
  and writes history to a local SQLite database. It serves the dashboard on
  `http://localhost:47815`, which only accepts connections from this PC.
* **Tray app**: `FanPilot.exe` starts when you sign in. It shows a live temperature in the
  notification area; click it for a panel with temperatures, fans, load and power. It also
  opens the dashboard in its own window (full screen, half screen, quarter, compact
  always-on-top widget and more).

All fans stay on **BIOS control** until you choose otherwise, so installing FanPilot
changes nothing about how your fans behave. (One exception: an NZXT GRID+ V3 has no such mode and
[goes to 40 %](#safety).)

---

## Install, upgrade or uninstall

Download **`FanPilot-Setup.exe`** from [Releases](https://github.com/kabalzo/FanPilot/releases/latest), run it and accept
the administrator prompt. One program does everything:

* **Not installed:** installs FanPilot.
* **Version 2.0.0 or later installed:** upgrades it. Your fan profiles, settings and history are kept.
* **A version before 2.0.0 installed:** asks you to uninstall it first. FanPilot then starts with new settings, because the folders of those
  versions could be changed by other programs. (One set up with the old `install.bat` is removed with the `uninstall.bat` in its folder.)
* **The same version installed:** offers **Repair** or **Uninstall**.
* **A newer version installed:** refuses to downgrade unless you add `/ALLOWDOWNGRADE`.

The dashboard window needs the Microsoft Edge WebView2 Runtime, which Windows 11 and up-to-date Windows 10 include.
Without it, the dashboard opens in your browser.

Setup does the following:
* downloads and installs the .NET 10 runtimes (ASP.NET Core and Windows Desktop) if they are missing,
* offers to install the **PawnIO** driver if it is missing (it is needed for the CPU temperature, motherboard sensors and fan headers),
* installs to `C:\Program Files\FanPilot` and registers the **FanPilot** service with NSSM. The service:
  * starts at boot and runs as LocalSystem at above-normal priority,
  * restarts if it stops, and stops gracefully, handing the fans back to the BIOS,
  * keeps a rotating log,
* waits until the service answers,
* adds a Start menu entry and, if you leave the option ticked, starts the tray icon when you sign in.

Start setup with a normal double-click. With **Run as administrator**, the tray icon it opens at the end has administrator rights until you sign in again.

FanPilot also appears in **Settings → Apps → Installed apps**, where you can uninstall it.
Uninstalling asks whether to delete settings and history, and keeps them by default. After an update, other users who are signed in
get their tray icon back when they start FanPilot or sign in again; after uninstalling, their own tray settings and start entry stay behind. The same goes for
yours if you uninstall with the password of another administrator account.
The PawnIO driver and the .NET runtimes stay too, because other programs may use them.

Only administrators may change `C:\Program Files\FanPilot` and `C:\ProgramData\FanPilot`. Don't loosen their permissions, not even to edit the
settings file: FanPilot doesn't trust such a folder any more. **Alerts** tells you about it when the service starts.
* The settings folder (`C:\ProgramData\FanPilot`) is renamed to `….old-<time>` by the next update, and FanPilot starts with new settings. If the
  folder doesn't even belong to the administrators any more, that happens the next time the service starts.
* For the program folder, download the newest `FanPilot-Setup.exe` and run it: it renames the folder and installs FanPilot again. An update from
  inside the app can't do that.

Renamed folders are never deleted, not by uninstalling either: delete them yourself when you don't need them any more.

### Updates
You only need to download FanPilot once: later versions install from inside the app. Each time FanPilot starts it
asks GitHub once whether there is a newer release. If there is, a banner in the top bar offers it:
* **Update** downloads the new setup program to `C:\Program Files\FanPilot\updates`, checks it against the SHA-256
  that GitHub lists for it, and starts it. Windows asks for permission, and setup does the rest.
* Dismiss the banner and it stays away until the release after that.

Nothing is downloaded or installed until you click, and the request contains nothing about you or your PC. Setup has a
link to the releases on GitHub if you want to read or download them yourself. Turn the check off in
**Settings → About & diagnostics → Check for updates**; **Check now** there still works. The installed version is shown next to the FanPilot name.

### From the command line
The downloaded file has the version in its name, for example `FanPilot-2.0.0-Setup.exe`; use that name instead of `FanPilot-Setup.exe` below.
```
FanPilot-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES             install or upgrade, no UI
FanPilot-Setup.exe /UNINSTALL                                 uninstall (with prompts)
FanPilot-Setup.exe /UNINSTALL /VERYSILENT /SUPPRESSMSGBOXES   uninstall silently, keep settings and history
FanPilot-Setup.exe /UNINSTALL /VERYSILENT /SUPPRESSMSGBOXES /PURGE   uninstall silently and delete settings and history
```
| Switch | Effect |
|---|---|
| `/SILENT` | Progress window only. Add `/SUPPRESSMSGBOXES` for no questions at all |
| `/VERYSILENT` | No window at all |
| `/SUPPRESSMSGBOXES` | Answer message boxes with their defaults |
| `/LOG="C:\path\setup.log"` | Write a detailed log |
| `/NOTRAY` | Don't start the tray icon after a silent install. Use it together with `/MERGETASKS="!startup"` when setup runs from an administrator prompt or a deployment tool: the tray icon would start with those rights, or for the wrong user. Each user can start FanPilot from the Start menu |
| `/MERGETASKS="!startup"` | Don't start the tray icon at sign-in (first install only; later it is in the tray menu) |
| `/MERGETASKS="desktopicon"` | Add a desktop shortcut |
| `/MERGETASKS="!pawnio"` | Don't install the PawnIO driver |
| `/DIR="D:\FanPilot"` | Install somewhere else (first install only; setup refuses a different folder while FanPilot is installed). It must be empty or new. The service runs with full rights, so setup also refuses a folder when users without administrator rights can rename or change a folder above it, as they usually can with a folder made by hand on a second drive. Folders above it that don't exist yet are made so that only administrators can change them |
| `/ALLOWDOWNGRADE` | Allow installing over a newer version |
| `/PURGE` | With `/UNINSTALL`: also delete settings, profiles and history |

Exit codes:
* `0`: done, including uninstall when nothing was installed.
* `1`: nothing was installed, for example because a newer version is there or the .NET runtime could not be downloaded.
* `2`: cancelled before the installation began.
* `3`: a serious error, for example no memory left.
* `4` or `5`: failed or cancelled while installing.
* `7` or `8`: nothing was installed, because something stood in the way, for example a folder that can't be used or a file in use. With `8`, restart the PC first. `/LOG` has the reason.
* `10`: installed, but the service was not ready in time (see the service log).

The uninstaller can also be run directly:
`"C:\Program Files\FanPilot\unins000.exe" /VERYSILENT [/PURGE]` (in PowerShell with `& ` in front).

---

## Using it

### Tray
| Action | What happens |
|---|---|
| Hover the icon | Tooltip: profile, CPU/GPU temperature, the first two fans of the panel, any alert. The icon stays free to click and drag. |
| Click | Opens the live panel: temperatures, fan speeds with duty %, load, power and active alerts, with **Open dashboard / Fans / History** buttons. Click anywhere else or press Esc to close it. |
| Double-click | Open the dashboard |
| Right-click | Window layouts, switch profile, Boost (full speed for 5/15/60 min), Keep Cool, pause fan control, restart service, start with Windows |

The icon shows the CPU temperature by default. You can choose any sensor for the icon, and
which sensors the panel lists, in **Settings → Tray**, or with **Show in tray flyout** on any sensor in
**Sensors**.

### Temperature colours
Temperatures are coloured the same way on the dashboard, the tray icon and the tray panel:
**blue** when cool, **amber** when moderate and **red** when hot. Hot readings also get a
**Hot** label, so the warning doesn't depend on colour alone. The default ranges follow common
guidance for each kind of part:

| Component | Cool | Moderate | Hot |
|---|---|---|---|
| CPU | below 60 °C | 60–80 °C | 80 °C and up |
| GPU core | below 60 °C | 60–80 °C | 80 °C and up |
| GPU hot spot / junction | below 70 °C | 70–90 °C | 90 °C and up |
| GPU memory | below 70 °C | 70–95 °C | 95 °C and up |
| VRM / MOSFETs | below 60 °C | 60–90 °C | 90 °C and up |
| Chipset | below 60 °C | 60–80 °C | 80 °C and up |
| SSDs and drives | below 50 °C | 50–70 °C | 70 °C and up |
| Memory (RAM) | below 50 °C | 50–70 °C | 70 °C and up |
| Liquid coolant | below 35 °C | 35–45 °C | 45 °C and up |
| Battery | below 35 °C | 35–45 °C | 45 °C and up |
| Motherboard and other | below 45 °C | 45–60 °C | 60 °C and up |

Change any of them in **Settings → Temperature colours** (in °C or °F). **Reset** puts one
back, **Reset all** puts all of them back. A few other rules apply:
* An "above" alert rule on a sensor makes hot start at its threshold when that is lower.
* A colour steps back down only 2 °C below a threshold, so a reading at a boundary doesn't flicker.
* Values that aren't readings, such as a drive's *Critical Temperature* limit or Intel's
  *Distance to TjMax*, aren't coloured.

### Window layouts
Use the buttons in the top bar or the tray menu: **left half, right half, full screen
(F11), compact widget, maximize, top/bottom half, quarters, centered**. You can also
**pin the window always on top**. Esc leaves full screen. Alt+1…6 switch pages.

From a shortcut or a script:
```
FanPilot.exe --open --page=history --layout=left
FanPilot.exe --fullscreen | --left | --right | --compact
FanPilot.exe --exit
```
If the tray icon is already running, it carries out the request.

### Pages
* **Overview**:
  * Tiles for the CPU, GPU, power, system temperatures and memory.
    * **Power** shows the total in watts with a bar and a row for each device (CPU package, each
      dedicated GPU). Integrated graphics are left out because the CPU package already includes them.
      Motherboard, drives, fans and power-supply losses aren't measured, so the PC draws more at the wall.
      If your power supply reports its total output (a few USB-connected models do), that becomes
      the total, and whatever the CPU and GPU don't account for is shown as *Rest of PC*.
  * A 10-minute live chart (temperatures, load, fans, power), every fan and pump with RPM and duty, pinned sensors, top processes and recent events.
  * The tiles fill as many columns as the window allows, with rows kept even (five tiles go 3 + 2, not 4 + 1). Cards keep their size as readings change, so nothing jumps on small screens.
* **Fans**:
  * **Profiles** (e.g. Quiet, Gaming) that you switch with one click.
  * Each fan uses one of three modes: **BIOS**, **Manual %** or **Curve**.
  * **Keep Cool** (top bar, Fans page or tray menu) sets every fan FanPilot can control, as quietly as it can, while keeping each part in the top third of its cool range, just below moderate. With the default CPU range that is 48–60 °C.
    * It starts from an estimate of how much each fan cools each part. While the load is steady it changes one fan for a few minutes to measure that, and remembers the result.
    * Under heavy load "cool" may be out of reach at any speed. It then stops speeding fans up where more noise would hardly cool anything, until a part gets close to hot.
    * Only fans whose speed can be read are used, so run **Identify all** first. Keep Cool never stops a fan, but while a graphics card is cool it lets the card run its own fans, which many cards stop. It takes over when the card warms up or runs them faster than needed. If a fan keeps stopping and restarting at a low speed, Keep Cool raises that fan's minimum until it runs steadily and remembers it. Pumps stay at 60 % or more, and each fan's minimum and maximum apply. Leave a fan out with **⋯ → Use in Keep Cool**.
    * Turning it off gives every fan its own mode back.
  * Curve types:
    * **Graph**: drag the points.
    * **Linear**
    * **Target range**: holds a temperature between two values by adjusting speed gradually.
    * **Trigger**: idle/load speeds with a hysteresis gap.
    * **Fixed**: always the same speed.
    * **Mix**: the max, min, average or sum of other curves.
  * A curve can follow one or more sensors (using their max, average or min) and has hysteresis and response-time smoothing.
  * Per-fan settings: min/max %, offset, **zero-RPM below X%**, **start boost**, and ramp-up/down limits.
  * **Calibrate** measures each fan's RPM at every duty and finds its stop and start points. **Identify** spins one fan up so you can find it in the case. It also pairs the output with the RPM sensor that follows it; **⋯ → Choose RPM sensor** does that by hand. Pumps are never tested below 60 %. A fan counts as a pump when its name, or that of another fan on the same output, says so; **⋯ → This is a pump** changes that.
  * **Linked fans**: a fan with no control of its own (such as CPU_OPT, which follows CPU_FAN) is shown greyed out next to the fan it follows, joined by a wire. **Identify** finds these links. You can also set them with **⋯ → Choose linked fans**.
  * **No RPM signal** means an output is driven but no fan speed has ever been read from it: the header is empty, or its fans run from a hub or don't report a speed. **Can't be controlled** means a fan spins but didn't react when Identify tested its output.
  * **Identify all** and **Calibrate all** run the test on every fan, one after another. The banner shows which fan is being tested (for example "fan 3 of 9") and has **Cancel all**. Calibrate all identifies any fan without a confirmed RPM sensor first, and skips empty headers after a few seconds. Both stop by themselves if the CPU or GPU gets hot.
  * Every slider has **−** and **+** buttons: one step per click, repeating while held (keyboard: Tab to a button, then Enter or Space).
* **Sensors**: every sensor from every device (CPU, GPU, motherboard Super I/O, embedded controllers, RAM, NVMe/SATA, NIC, PSU, battery). Each sensor shows its value, min, max and a sparkline. You can rename, hide, pin, alert on, or use it as the tray icon.
* **History**:
  * Charts by range: 1 h, 6 h, 24 h, 7 d, 30 d, 1 y or custom.
  * One small chart per unit, all sharing a crosshair, with alert lines and event markers.
  * **Click or drag on a chart to see what was running then**: the top programs by CPU, GPU and memory for that moment.
  * Table view and CSV export.
* **Alerts**:
  * Rules such as "CPU above 90 °C for 10 s" or "Pump below 500 RPM", with Windows notifications from the tray. When it starts, it also tells you what is wrong at that moment.
    An alert that keeps coming back stays on until its reading has been fine for 1 to 10 minutes, so that it doesn't fill the event log.
  * A full event log: alerts, profile switches, Keep Cool and Boost, safety overrides, stalls, curves that lost their sensor, fan tests, service start and stop.
* **Settings**:
  * Look: theme (dark, light or system), accent colour, °C/°F.
  * Temperature colour ranges for each kind of component.
  * Tray icon and panel sensors.
  * Safety limits, and the warning about other fan software.
  * LAN access (read-only) and port.
  * Sampling and retention, database size and clean-up.
  * Hardware groups to monitor.
  * Update check on or off.
  * Diagnostics (copy a report).

### Safety
* If the CPU or GPU reaches its critical limit (95 °C and 90 °C by default), every fan FanPilot controls goes
  to 100 % until the temperature falls 8 °C below that limit. The hottest reading of the CPU package and cores, and of
  the GPU core, counts, also with several processors or graphics cards; hot spot and memory temperatures don't, because they normally run hotter.
* The limits can be set up to 105 °C (CPU) and 100 °C (GPU). Turning the safety override off leaves these two in force.
* If a temperature sensor that a curve or Keep Cool needs disappears, the fans that depend on it run at 100 % after a few
  seconds. For curves you can turn that off. A processor, graphics card or fan chip that keeps reporting exactly the same readings counts as
  gone after about two minutes, and so does a graphics card whose temperature stands still although its power has clearly changed. In Keep Cool, a graphics card that gives no
  temperature at all, for example because it is switched off, only affects its own fans.
* A temperature on the mainboard or a cooler counts as missing when no new reading arrives for a few seconds, for example because its probe came loose.
* While FanPilot controls a fan, it reads the CPU and GPU even when you turned them off under **Settings → Hardware**.
* A fan that has been seen spinning is reported as stalled when it stands still for 15 seconds at 40 % or more.
* Fan settings are applied again after sleep, hibernation and Fast Startup, and within a few seconds if
  the BIOS or another program changes a fan that FanPilot controls.
* When the service stops or is uninstalled, every fan is handed back to the BIOS.
* If the service crashes or the hardware stops answering, Windows starts it again, and it takes over the fans it was
  using. Until then (a few seconds after a crash, up to a minute when the hardware hangs) they keep their last speed.
* On mainboards with a Nuvoton NCT6683, NCT6686 or NCT6687 chip (many MSI boards) or a Winbond chip (older boards), FanPilot shows the
  mainboard's fans but doesn't control them, because it can't reliably hand them back to the BIOS.
* Some USB devices have no automatic mode to go back to, so on **BIOS** they get a fixed speed instead. An NZXT GRID+ V3 runs its fans at 40 % as soon as
  FanPilot opens it, and an ARCTIC fan controller at 30 % once FanPilot stops. After FanPilot has controlled or tested them, an NZXT Kraken
  (X3, Z3 and later) stays at 60 % for the pump and 40 % for the fans, and a Razer fan controller at 50 %. If you don't want that, turn off **Settings → Hardware → Fan controllers & AIO coolers**.
* Calibration only runs while FanPilot can read the temperature of what the fan cools: the CPU, or the GPU for a graphics card's own fans.
* If fan control keeps failing, the fans go to 100 % and the event log says so. If that doesn't end within a minute or two, FanPilot opens the
  hardware again and leaves the fans to the BIOS until it works.
* If the hardware hangs again and again, the fans go back to the BIOS each time FanPilot starts, and the event log names the device.
* A USB fan controller or cooler that stops answering is opened again, up to six times within about half an hour. (An ARCTIC controller doesn't
  report a lost connection. FanPilot notices it when the fans don't react to a new speed for about a minute.) Unplugging an NZXT GRID+ V3 while FanPilot runs can
  restart the service.
* Some Gigabyte boards have a second fan chip whose fans the board regulates all together. While FanPilot controls one of them, those left on
  **BIOS** may keep their last speed, so set them in FanPilot too. The event log says when this is the case.
* On Supermicro boards all fans share one mode, so putting one group on BIOS doesn't last while FanPilot controls the other.
  On **BIOS**, and when FanPilot stops, they get the mode "Optimal", even if you had chosen a different one such as "Full" or "Heavy IO".
* If another program keeps the mainboard's fan chip busy, FanPilot can miss the fans at the start or fail to set them. It goes on trying, and the event log says so.
* The drivers of some graphics cards, mostly newer AMD ones, may not let FanPilot set the fans. The event log then says that the fan doesn't take its speed; leave it on **BIOS**.
* A graphics card whose driver is installed or updated while FanPilot runs may only be found after a restart of the service.

### Who can control the fans
The dashboard has no password. Any program and any user on this PC can change fan settings through it, as with most
fan tools. The dashboard has no way to switch off the 105/100 °C protection for fans FanPilot controls, but they can be handed back to the BIOS. Web sites can't change anything. Other devices can only look, and only when you
allow it in **Settings → Access**; everybody on your network can then see sensor values and the names of running programs.
Windows Firewall blocks them until you allow the port, in a PowerShell window opened as administrator:
```
New-NetFirewallRule -DisplayName "FanPilot dashboard" -Direction Inbound -Protocol TCP -LocalPort 47815 -Profile Private -Action Allow
```

### Other fan software
Two programs driving the same fan fight over it. FanPilot detects FanControl, Armoury
Crate / Fan Xpert, iCUE, NZXT CAM, MSI Center, Gigabyte SIV, EasyTune, Argus Monitor and SpeedFan, and shows a
banner while it controls a fan itself. It looks at running programs, so a service left behind by an uninstall (such as
`AsusFanControlService` from Armoury Crate) still counts. Monitoring alongside them is fine.
Before you turn on Keep Cool or switch a fan to Manual or Curve in FanPilot, turn off control of that fan in the other program, or close the program.
To hide the banner for good, turn off **Settings → Safety → Warn about other fan software**.

---

## Where things are
| What | Where |
|---|---|
| Program | `C:\Program Files\FanPilot` (uninstall from Settings → Apps, or `unins000.exe`) |
| Settings | `C:\ProgramData\FanPilot\config.json` (edit in the dashboard, which saves instantly). `config.json.bak` is the version before the last change and is used if the file is damaged or missing. To start over, stop the service and delete both |
| History database | `C:\ProgramData\FanPilot\history.db` (SQLite) |
| Service log | `C:\Program Files\FanPilot\logs\service.log` (rotated at 5 MB, the last five are kept) |
| Tray/window state | `%LOCALAPPDATA%\FanPilot` |
| Dashboard | `http://localhost:47815` (any browser). If another program has that port, FanPilot takes the next free one, writes it to `C:\ProgramData\FanPilot\port.txt` and says so in the event log |

Retention defaults:
* Every 2 s for 3 days.
* 1-minute averages for 30 days.
* Hourly averages for 5 years.
* Process samples for 90 days.
* Events for a year.

Rows are compressed. With about 600 sensors (a typical desktop), the database levels off at
around 300 MB once those windows are full and then grows about 35 MB a year if the PC is always on. You can change
retention, see the size and clean up in **Settings → Sampling & history**.

### Service management
In a Command Prompt run as administrator. In PowerShell, put `& ` in front of a line that starts with a quoted path.
```
sc.exe query FanPilot                status
net stop FanPilot / net start FanPilot
"C:\Program Files\FanPilot\nssm.exe" edit FanPilot     NSSM settings dialog
```

### Local API
The dashboard is built on a small JSON API. These GET endpoints are available:
* `/api/status`, `/api/summary`, `/api/meta`, `/api/snapshot`, `/api/live` (server-sent events)
* `/api/history?ids=…&from=…&to=…`, `/api/history/processes?from=…&to=…`
* `/api/events`, `/api/export.csv?ids=…&from=…&to=…`

Times are Unix seconds, and `ids` are the sensor ids from `/api/meta`, separated by commas.

Requests that change anything need the header `X-FanPilot: 1` and must come from this PC.

---

## Build from source
Requirements: Windows 10/11 x64 and the .NET 10 SDK.

```
powershell -ExecutionPolicy Bypass -File tools\build.ps1      release build -> FanPilot-Setup.exe
dotnet build FanPilot.slnx                                   debug build
src\FanPilot.Service\bin\Debug\net10.0-windows\win-x64\FanPilot.Service.exe --port 47816 --data C:\temp\fp
```
To test, run the service in a console as administrator: Ctrl+C stops it and returns the
fans to BIOS control. Then point a second tray app at that instance (it runs next to the normal one):
`FanPilot.exe --url=http://127.0.0.1:47816`.

The built-in update looks for a release file named `FanPilot-<version>-Setup.exe`, so rename the setup program before you publish a release.

The installer needs Inno Setup 6.6 or later (`winget install JRSoftware.InnoSetup`) and the 64-bit
`nssm.exe` in `tools\` (the build script copies it from `C:\Program Files\nssm` when it is there).
To test the installer itself without touching a real installation, compile a side-by-side copy from a
`dotnet publish` of both projects: `ISCC /DVariant=Test /DSourceDir=<folder> installer\FanPilot.iss`. It uses the service FanPilotTest, port 47818 and its own folders.

| Project | |
|---|---|
| `src/FanPilot.Service` | ASP.NET Core minimal API + hardware engine (LibreHardwareMonitorLib), SQLite history, process sampler, alert engine, web UI in `wwwroot` (vanilla JS, no build step) |
| `src/FanPilot.Tray` | WinForms + WebView2 tray app: custom-drawn icon, pop-up panel and menus, and the dashboard window with layouts |

---

## Credits

FanPilot was built from scratch, inspired by two projects:

* **[FanControl](https://github.com/Rem0o/FanControl.Releases)** by Rémi Mercier (Rem0o). Its
  fan curve types (graph, linear, trigger, flat, mix) and per-fan tuning (start and stop
  points, step limits) shaped FanPilot's Fans page.
  FanPilot contains none of FanControl's code.
* **[Open Hardware Monitor](https://github.com/openhardwaremonitor/openhardwaremonitor)** by
  Michael Möller and contributors. Its sensor tree, min/max tracking and tray readouts
  shaped FanPilot's Sensors page and tray icon. FanPilot reads hardware through
  **[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)**,
  the community-maintained fork of Open Hardware Monitor, used unmodified as a library (MPL-2.0).

FanPilot also relies on:
* **[PawnIO](https://github.com/namazso/PawnIO)** by namazso: the signed driver that gives
  LibreHardwareMonitor access to motherboard sensors and fan headers.
* **[NSSM](https://nssm.cc)** by Iain Patterson: runs FanPilot as a Windows service.
* **[Inno Setup](https://jrsoftware.org/isinfo.php)** by Jordan Russell and Martijn Laan: builds the installer.
* **[SQLite](https://sqlite.org)**, **[HidSharp](https://software.seekye.com/hidsharp)**,
  **[SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw)**, the
  **[Blacktempel](https://github.com/Blacktempel)** hardware toolkits, **.NET** and **WebView2**.

The full list, with versions, licenses and license texts, is in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## License

FanPilot's own code is released into the public domain under the [Unlicense](LICENSE).
You can copy, modify, sell and distribute it for any purpose, without asking.

The third-party components FanPilot ships with keep their own licenses (MPL-2.0,
Apache-2.0, LGPL-2.1, MIT, a BSD-style license and public domain). See
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
