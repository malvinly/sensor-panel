# sensor-panel

A Windows system monitor for the small USB screen on my desk, a Turing Smart Screen 3.5", written in C#. One self-contained exe sits in the notification area, reads hardware sensors, draws a dashboard described by a JSON file, and sends it to the panel over USB. Its right-click menu switches between layouts while it runs.

<table>
  <tr>
    <td align="center"><img src="docs/images/default.png" width="480" alt="The default dashboard"><br><sub>The default dashboard (<code>default.json</code>)</sub></td>
    <td align="center"><img src="docs/images/gaming.png" width="480" alt="The gaming layout"><br><sub>Gaming, with the game's frames per second (<code>gaming.json</code>)</sub></td>
  </tr>
</table>

## Built for one PC

This is written and tuned on one machine:

| Part | Model |
|---|---|
| Display | Turing Smart Screen 3.5" (hardware revision A) |
| CPU | AMD Ryzen 7 9850X3D |
| Motherboard | Gigabyte X870 AORUS ELITE WIFI7 |
| GPU | NVIDIA GeForce RTX 5070 Ti |
| OS | Windows 11 |

It is shared as is. It will probably run on other Windows PCs with the same panel, but some things are fitted to the hardware above and will need editing on yours (sensor names, network and disk in the C# code, then a rebuild; layout ranges in the JSON configs):

- **The panel.** Only the 3.5" rev A is supported. Other Turing models and revisions use other protocols and resolutions. Yours is a rev A if its device instance path in Device Manager (Details tab) is `USB\VID_1A86&PID_5722\USB35INCHIPSV2`.
- **Sensor names.** The `Maps` table in [Sensors/SensorHub.cs](src/SensorPanel/Sensors/SensorHub.cs) looks sensors up by the names LibreHardwareMonitor gives them on this machine. The CPU lines have AMD and Intel fallbacks; the motherboard fan headers (`fan.cpu`, `fan.sys1`, `fan.sys2`) are a Gigabyte X870's names. None of the layouts in the repository show `fan.*`, so a different board only matters once you add them.
- **The GPU.** An NVIDIA card is read through NVML, the monitoring library in NVIDIA's driver, which uses the first NVIDIA card. Other GPUs are read through LibreHardwareMonitor, which is untested here; with an AMD or Intel card plus an integrated GPU, pin the right one with `Device:` (see [Adding a key](docs/guide.md#adding-a-key)).
- **Network.** `net.*` reads the adapter named `Ethernet`: the `Device: "Ethernet"` text in `Maps`. Wi-Fi adapters are usually named `Wi-Fi`; `SensorPanel sensors` lists yours under Network.
- **Disk.** `disk.*` is drive `C:`: its free space is set by `new DriveInfo("C")` in `AddDerived()` in the same file, and its read and write rates by `\\.\C:` in [Sensors/DiskActivity.cs](src/SensorPanel/Sensors/DiskActivity.cs).
- **Power.** The power on the default and gaming layouts is an estimate of the whole PC at the wall, worked out from the CPU and GPU for this hardware; with a power meter, two readings give your own (see [settings.json](docs/guide.md#wallpower)).
- **Weather.** The default layout's weather is for wherever `settings.json` says (see [settings.json](docs/guide.md#weather)); until you give a latitude and longitude it shows `--`.
- **The layouts.** Ranges are set for this hardware: the network graphs top out at 30 MB/s, the disk graphs at 200 MB/s and the power graph at 500 W ([default.json](src/SensorPanel/Configs/default/default.json)), the VRAM bar at 16 GB ([gaming.json](src/SensorPanel/Configs/gaming/gaming.json)), and the GPU temperature graph covers 20-90 °C ([portrait.json](src/SensorPanel/Configs/portrait/portrait.json)).

A key whose sensor is not found shows `--` in text and leaves bars, gauges and graphs empty, with no warning. Run `SensorPanel sensors` (elevated, see [Command line](docs/guide.md#command-line)) and check which keys are missing from "Keys available to widgets"; [Adding a key](docs/guide.md#adding-a-key) shows how to point a key at a different sensor.

## What it does

- **Sensors:** read with LibreHardwareMonitor, the open-source hardware-monitoring library. An NVIDIA GPU is read through NVML instead (see [settings.json](docs/guide.md#settingsjson)).
- **Weather:** the current conditions and today's high, low and chance of rain, from [Open-Meteo](https://open-meteo.com), for a location you set.
- **Layout:** six widget types drawn with SkiaSharp, bound to sensors by key name.
- **Tray:** a WinForms notification icon and menu.
- **Display:** only the pixels that changed are sent.

Why these choices, and the others that keep it light: [docs/optimizations.md](docs/optimizations.md).

Windows only. Six layouts are in the repository: the default dashboard for the desktop, with the time, weather, CPU, RAM, network, disk activity and power ([default.json](src/SensorPanel/Configs/default/default.json)), a deliberately different portrait one ([portrait.json](src/SensorPanel/Configs/portrait/portrait.json)), a framed photo slideshow ([slideshow.json](src/SensorPanel/Configs/slideshow/slideshow.json)), two at-a-glance CPU, GPU and RAM monitors with big numbers and load graphs, as rows ([simple-rows.json](src/SensorPanel/Configs/simple-rows/simple-rows.json)) or columns ([simple-columns.json](src/SensorPanel/Configs/simple-columns/simple-columns.json)), and one for gaming led by a big frames-per-second readout ([gaming.json](src/SensorPanel/Configs/gaming/gaming.json)). The default and gaming ones ship inside the exe; the others are there to copy (see [Quick start](#quick-start)).

## Quick start

Requirements:

- **The panel**, plugged in. No driver is needed: Device Manager shows it under Ports as `USB Serial Device (COMx)`.
- **The PawnIO driver**, for CPU temperature, clock, power and fan sensors: `winget install namazso.PawnIO`
- **The .NET 10 SDK**, to build: `winget install Microsoft.DotNet.SDK.10`

There is no prebuilt download. Build the single exe, from the repository root:

```powershell
dotnet publish src/SensorPanel -r win-x64 --self-contained -p:PublishSingleFile=true
```

The result is `src\SensorPanel\bin\Release\net10.0-windows\win-x64\publish\SensorPanel.exe` (about 130 MB; it carries the .NET runtime and WinForms). Copy that one file anywhere and run it. Windows asks for administrator rights every time it starts (why, and how to avoid the prompt: [Getting every sensor](docs/guide.md#getting-every-sensor)). There is no window: look for the icon in the notification area, and right-click it to switch layouts. On first start the exe writes the default layout (a `default` folder with `default.json` and its background picture) and the gaming layout (a `gaming` folder) into a `configs` folder beside itself; edit them or add your own, one folder per layout. It also writes a `settings.json`, where you set your location for the weather, and can list your games so the panel switches to the `gaming` layout while one runs. Neither is ever overwritten, so after updating from an earlier version: delete the `default` folder in `configs` to have the current default layout written, and add the `"weather"` section to your `settings.json` (or delete the file to have a fresh one written).

The other layouts are not in the exe. To use one, copy its folder (such as `slideshow`) from [src/SensorPanel/Configs](src/SensorPanel/Configs) into that `configs` folder, and it appears in the tray menu. Each folder holds everything its layout needs, such as the photos the slideshow shows.

Everything else is in [docs/guide.md](docs/guide.md): the tray menu, sensors that need administrator rights, the command line, `settings.json`, the config format, the sensor keys, and adding sensors and widget types.

## Not supported

Expressions in the config, plugins, hot reload, the theme formats of other Turing screen projects, panels other than the 3.5" rev A, and operating systems other than Windows.

## TODO

- **A watchdog, if LibreHardwareMonitor crashes the app again.** LHM 0.9.6 rereads the network adapters on a thread of its own, and when an adapter vanished around sleep it threw there, where no try/catch of ours can reach, and the process died. Network speeds are now read by [NetworkActivity.cs](src/SensorPanel/Sensors/NetworkActivity.cs) instead. If other LHM errors turn up that we cannot catch, run the panel in a child process (the same exe with a `--child` flag, which inherits administrator rights, so no new UAC prompt) and have the parent start it again when it dies. Things to settle:
  - Back off after several crashes in a short time, so a crash on start (or right around sleep and wake) does not loop.
  - Tell a crash from a deliberate Exit, for example by the exit code.
  - Who owns the tray icon: the child (it disappears on each restart and may leave a dead icon behind) or the parent (its menu then has to send commands to the child).
  - The `Global\SensorPanel` single-instance mutex belongs to the parent, so a restarted child is not refused while the dead one's is being released.
  - Anything kept only in memory is lost on a restart, and the panel is blank while the child starts LHM and reconnects.

## Credits

The wire protocol was learned by reading [turing-smart-screen-python](https://github.com/mathoudebine/turing-smart-screen-python) and [turing-smart-screen-custom-themes](https://github.com/thairc-dev/turing-smart-screen-custom-themes) (both GPL-3.0). No code or assets from either are included here.

## License

[MIT](LICENSE). The published exe also contains third-party components under their own licenses: see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
