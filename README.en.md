<img src="docs/logo.png" alt="logo" width="96">

# USB Checker

[简体中文](README.md) | **English** | [日本語](README.ja.md)

![USB Checker](docs/main-en.png)

<img src="docs/sidebar-en.png" alt="Sidebar" width="260">

See what is plugged into each USB port, live. Move the mouse or press a key and the icon of that device lights up. Runs on Windows and macOS. The interface is available in English, Chinese and Japanese.

## Download

Get the latest version from [Releases](../../releases):

| System | File | How to open |
| --- | --- | --- |
| Windows 10 / 11 (64-bit) | `UsbChecker-Windows-version.zip` | Unzip and double-click `UsbChecker-version.exe`. No installation or administrator rights needed. |
| macOS 13 or later | `UsbChecker-Mac-version.zip` | Unzip and double-click USB Checker. |

The app has no code-signing certificate, so your system will warn you the first time:

- **Windows**: when "Windows protected your PC" appears, click "More info", then "Run anyway".
- **macOS**: double-click once. After it is blocked, go to System Settings → Privacy & Security and click "Open Anyway" near the bottom. macOS then asks for Input Monitoring permission, which the lighting icons depend on. Allow it and reopen the app.

## Features

| | Windows | macOS |
| --- | :---: | :---: |
| USB device tree, vendor, link speed, port number | ✓ | ✓ |
| Refreshes when devices are plugged in or removed | ✓ | ✓ |
| Icon lights up on input, inputs per second | ✓ | ✓ |
| Live traffic, and how a hub's traffic is split between its devices | ✓ | Without audio devices |
| Read/write speed and free space of USB drives and SD cards | ✓ | ✓ |
| Resizable sidebar docked to the screen edge, with a lock against accidental clicks | ✓ | ✓ |
| Choose which devices and details to show | ✓ | ✓ |
| Drag devices to change their order | ✓ | ✓ |
| English, Chinese and Japanese interface | ✓ | ✓ |
| Bluetooth keyboards, mice, headsets and controllers have their own icons | ✓ | ✓ |
| Adjustable interface size | ✓ | Not yet |
| Give devices your own names and icons | ✓ | ✓ |
| Drive transfers: which drives are writing to which drive, and how fast | ✓ | ✓ |
| Battery level of Logitech wireless devices | ✓ | ✓ |
| Battery level of some mice, keyboards and headsets from Razer, ASUS ROG, SteelSeries, HyperX, Corsair, Glorious, MCHOSE, ATK, VXE and VGN | ✓ | ✓ |
| Battery level of 100+ more mice, keyboards, headsets and controllers (Akko, AULA, AJAZZ, ZOWIE, Rapoo, Keychron, NuPhy, INZONE, JBL, Jabra and more, from Battery Hub) | ✓ | ✓ |
| Battery level of PS4 and PS5 controllers plugged in by cable | ✓ | ✓ |
| Highlight devices with a low battery and notify once | ✓ | ✓ |
| Battery level of Bluetooth devices | ✓ | ✓ |
| Live polling rate (Hz) while a mouse or controller is moving | ✓ | Not yet |
| Polling rate test: average, peak, steadiness | ✓ | Not yet |
| Start with the system | ✓ | ✓ |
| Updates inside the app | ✓ | Not yet |
| Free ports, transfer endpoints, polling interval | ✓ | Not yet |

The macOS version is new and has not been tested much. Please open an issue if something goes wrong.

**Sidebar**: click "Sidebar" or minimize the window. After you click the lock icon, mouse clicks pass straight through the sidebar. Hold the lock icon for about 0.6 seconds to unlock. Drag the inner edge, bottom edge or lower corner to resize it, and double-click there to restore the default size. The dash button hides the sidebar to the background. To bring it back, click the tray icon on Windows, or choose "Show sidebar" from the menu bar icon on macOS.

**Choosing which devices to show**: on Windows, click the gear in the sidebar, or right-click a device to hide it. On macOS, choose them under "Customize" in the main window.

**Low battery alert**: set the level under "Customize". The default is 20%. A device at or below it turns red and you get one notification. You are notified again only after the device has been charged. This works only for devices whose battery level can be read.

**Changing the order**: drag a device up or down in the main window or the sidebar. Both share the same order. The main window shows where each device is plugged in, so a device can only move within its own hub. Unlock the sidebar before dragging there. On Windows, "Customize" has a button to reset the order.

**Starting with Windows**: click "Customize" in the main window and turn on "Start with Windows, sidebar only" ("Open at login" on a Mac). It is off by default, and it keeps working after you update.

**Updates** (Windows): once a day the app asks GitHub whether there is a new version. If there is, an update button appears at the top right of the main window, and nothing is downloaded until you click it. The file is verified before it replaces the old one, and your settings are kept. Under "Customize" you can check right away or turn the automatic check off.

**Changing the language**: click the globe button at the top right of the main window. By default the app follows your system language.

**Renaming a device**: select it in the main window and type in the "Custom name" box on the right. The change applies immediately, and clearing the box restores the original name. Two devices of exactly the same model share one name.

**Changing an icon**: click "Change icon" below the custom name. Pick one of 24 icons or use your own picture. This also helps when the app gets a device type wrong.

**Drive transfers**: when one drive is reading while another is writing, the main window and the sidebar show which drives are writing to which drive, the speed of each, how much has been written and roughly when the drive will be full. Internal drives are included. Click the drive button at the top right of the main window to keep the panel open. You can turn the automatic panel off under "Customize".

## Privacy

The Windows version goes online only for updates. Once a day it asks GitHub for the latest version number. It sends no user or device information, and you can turn this off under "Customize". The macOS version does not go online. See the [privacy policy](PRIVACY.md) for details. Turning on "Start with Windows" adds one entry to your Windows startup apps, and turning it off removes it. It only counts how many inputs each device sends. It does not read or record which keys you press. Battery levels of 2.4 GHz devices come from read-only queries that do not change device settings.

## Known limits

- Live traffic is an estimate based on the data of keyboards, mice, USB drives, audio devices and USB network adapters, without USB protocol overhead. Cameras and Bluetooth cannot be measured.
- While the app is in the background, Windows 11 limits high polling rate mice, so the polling rate reads "≥125 Hz" and inputs per second stay at about 125. Keep the main window in front to see the exact rate or run the test.
- The polling interval is the theoretical minimum latency, not a measured one.
- Every brand uses its own battery protocol for 2.4 GHz receivers. Supported so far: Logitech, most Razer wireless mice and keyboards, SteelSeries Aerox and Prime wireless mice and Arctis wireless headsets, HyperX Cloud II, Cloud Alpha, Cloud Alpha 2 and Cloud III S wireless headsets and the Cloud Flight, ASUS ROG / TUF wireless mice (including the Omni receiver) and the ROG Delta II, Pelta and Cetra Speed Nova headsets, ASUS ROG Azoth / Falchion / Claymore II / Strix Scope wireless keyboards, Flydigi Vader 4/5 and Apex 4/5/6 controllers, Logitech G533 / G535 / G633 / G635 / G733 / G933 / G935 / G PRO series / G522 headsets and Logitech's newest receiver type, Corsair Void wireless headsets, Glorious wireless mice, the MCHOSE A7, A7 V3, A5/AX5, A5 V3, M7, L7, K5, K7, R7 and V7 series, the Compx keyboard receiver used by MCHOSE and others (3554:FA09), and ATK, VXE and VGN mice with a Compx chip. Only the Logitech G502 X, MCHOSE A7X Ultra and the Compx keyboard receiver have been confirmed on real hardware, on Windows. The rest follow public documentation, and none have been confirmed on a Mac yet. Please open an issue if yours does not show up. A sleeping device cannot be read, so its last level is shown.
- Drive transfers are an estimate that matches reads and writes happening at the same time. The system does not say where each file comes from, so when several drives are writing at once the app cannot tell which one writes to which. Copying within a single drive does not open the panel automatically.
- SD cards are shown only in a USB card reader. Some built-in laptop readers do not use USB and will not appear.

## Build it yourself

Windows (needs the .NET 8 SDK):

```powershell
dotnet publish UsbChecker/UsbChecker.csproj -c Release -o dist
```

macOS (needs the Xcode Command Line Tools):

```bash
bash mac/build.command
```

To troubleshoot on Windows, `UsbChecker.exe --dump <folder>` writes the device tree, window screenshots and self-test results to that folder and exits.

Translations live in [lang/strings.json](lang/strings.json) and are shared by both versions. Improvements are welcome.

## License

[MIT](LICENSE) © 2026 petter Q

Many battery drivers come from [Battery Hub](https://github.com/battery-hub/battery-hub) (MIT, © 2026 Battery Hub contributors), kept unchanged in [vendor/battery-hub](vendor/battery-hub) and updated with `tools/bundle-battery-hub.py`.
