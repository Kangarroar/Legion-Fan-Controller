# Lenovo Legion 5/6 Fan Controller

![Stable Release](https://img.shields.io/github/v/release/Kangarroar/Legion-Fan-Controller?style=flat-square\&label=Stable)
![Pre-release](https://img.shields.io/github/v/release/Kangarroar/Legion-Fan-Controller?include_prereleases\&style=flat-square\&label=Pre-release)
![License](https://img.shields.io/github/license/Kangarroar/Legion-Fan-Controller?style=flat-square)
![Issues](https://img.shields.io/github/issues/Kangarroar/Legion-Fan-Controller?style=flat-square)
![Downloads](https://img.shields.io/github/downloads/Kangarroar/Legion-Fan-Controller/total?style=flat-square)

A Windows utility for custom fan control on **Lenovo Legion (Gen 5/6)** laptops.
Based on and forked from [LegionGen5-6FanControl_WinRing_Smokeless_I-OPortsMethod](https://github.com/Z4ndyz/LegionGen5-6FanControl_WinRing_Smokeless_I-OPortsMethod).

> [!IMPORTANT]
> **Unofficial app, use at your own risk.** Not affiliated with or endorsed by Lenovo. It writes directly to your laptop's embedded controller, and wrong fan settings can cause overheating or damage.

<img width="986" height="793" alt="image" src="https://github.com/user-attachments/assets/ea1b5436-1a6c-46d9-ad5c-b43c1c08d1b3" />

---

## Requirements

* Windows 10/11 (64-bit)
* Lenovo Legion 5/6 series laptop
* Administrator privileges
* PawnIO (the app can install it for you)

---

## Installation

1. Download the latest release from the [Releases page](https://github.com/Kangarroar/Legion-Fan-Controller/releases)
2. Extract the ZIP file
3. Right-click `Lenovo Fan Controller.exe` → **Run as administrator**
4. Follow the setup steps shown for PawnIO

You may check the [Wiki](https://github.com/Kangarroar/Legion-Fan-Controller/wiki) for more info.
> Use at your own risk.

---

## Features

* Custom fan curve per power mode (Quiet / Balanced / Performance), follows Fn+Q
* CPU and GPU temperature points, with hysteresis (ramp down offset)
* Separate GPU fan speed (optional, see Settings)
* Live CPU/GPU temperature and fan RPM
* **Curve watchdog:** if sleep, hibernate, Fn+Q, Vantage or the firmware resets the fan table, your curve gets applied again
* **Turbo:** runs both fans at full speed until you turn it off, your curve comes back after
* Gives fan control back to Lenovo when you exit, so other tools (LegionFanControl, Vantage) keep working
* Minimize to tray, start with Windows
* Log file for bug reports

---

## Settings

Settings opens as a panel on the right, hover the ⓘ for a short hint.

* **Start minimized to tray:** starts hidden in the tray
* **Lock curve points:** no dragging, adding or removing points
* **Separate GPU fan speed:** the GPU curve gets its own RPM per point. Both fans still move through the same points, whichever temperature (CPU, GPU or heatsink) gets there first
* **Ramp-down offset:** how many degrees below each point the fans slow down again, 3 by default
* **Keep my curve applied:** the curve watchdog, on by default
* **Give fans back to Lenovo on exit:** switches power mode and back when you exit so the stock fan table is loaded again, on by default

**Advanced** (collapsed by default)

* **Safeguards:** keeps at least 2000 RPM above 80° and on the last point
* **Max RPM → Measure:** runs the fans at full speed with Lenovo's own switch for up to 30 seconds and reads how fast each fan really goes, that becomes your limit instead of 4500. Nothing gets written to the fan table while measuring. If your model doesn't have the switch it tells you and keeps 4500
* **Allow fan writes on an unrecognized EC:** only shows up on laptops the app doesn't recognize, only enable it if you know your model uses the Gen 5/6 layout

---

## Troubleshooting

* **Fans went back to Lenovo's default curve:** press the ↻ button (**Restart Service**) or switch modes once, the watchdog should catch it by itself after a few seconds
* **Fan curve editor is cut off:** maximize the window or enable **Allow Window Resizing**
* **"Unrecognized EC - monitoring only":** your laptop isn't a known Gen 5/6, fan curves won't be written so nothing gets broken. See below to help add support
* **LegionFanControl says "Fan Curve Table not found":** press Fn+Q once, it reloads Lenovo's table
* **Don't run other fan tools at the same time** (LegionFanControl, Legion Toolkit fan curves, FanControl), they'll fight over the same table

When opening an issue please attach the log, it's at `Documents\LegionFanController\Logs\log.txt` (Settings → **Open log folder**).

---

## Help support your model

If your Legion isn't supported, or temps/RPM read wrong, you can send the data needed to map it with **LegionProbe**. It only reads the EC, it doesn't change anything.

1. Close Legion Fan Controller, LegionFanControl, Legion Toolkit and FanControl
2. Plug in your charger
3. Run `LegionProbe.exe` and follow the steps (about 10 minutes, `--quick` for about 4)
4. Open a **New model support** issue and attach the `.zip` it creates, plus your exact model

Full guide: [docs/PROBE.md](docs/PROBE.md)

---

Original README.md
LegionGen5-6FanControl_WinRing_Smokeless_I-OPortsMethod
```
Method of controlling Fans on Lenovo Legions Gen 5/6

Make sure to run the app (.exe) as ADMIN otherwise IT WON'T WORK.
Make sure WinRing0x64.sys is not blocked from being used on your system otherwise the app
won't work.

Use the fan_config.txt files values near the .exe after building the sollution

This project was done in my free time wanting to move away from RwDrv.sys and using a driver
that is less prone to throw IRQL errors and BSODS.
Previously i used LFC (Legion Fan Control by Rodpad) before using a script to control
fans that was still using RwDrv.sys albeit in a more secure manner.
Huge thanks to SmokelessCPU for allowing me to share the files with you and of course by
exposing a way to make use of WinRing0x64.sys and I/O ports to write and read from the EC.
https://github.com/SmokelessCPUv2
Huge thanks to @akillisandalye on Discord for helping me with EC mapping.

Disclaimer : Since i don't own a Legion Gen 5 i might not be able to bugfix it nor i'm
interested right now, someone could pick up this code and do said fixes.
Tested on my Legion Gen 6 Legion 5 Pro and it works flawlessly.

Fan Curves are checked and adjust themselves if needed every 15 seconds, if you build the source
yourself you can change the timer in main to a lower value.

You can set fan curves for Fn+Q modes as follow
Quiet Mode (1), Balanced Mode (2), and Performance and Custom mode (3/255) will share the same fan curve.
I could have separated them but i kept them the same curve since Legion Laptops do the same anyway.

Modify the value of legion_gen in the fan_config.txt files to corespond to your legion generation
5 or 6.

Fan RPM values can be a minimum of 0. i suggest to not use more than 5000, 4400 is lenovo max default
in curves, but turbo is usually 5000 range, even if set higher fans will go
only as fast as they can spin.

The other values in the config files i provided corespond to my fancurves

        # Number of points : 9
        # Acceleration/Deceleration Values will be 2
        # CPU Temps Ramp Up        11 45 55 60 65 70 75 80 90
        # Cpu Temps Ramp Down      10 43 53 58 63 68 73 78 87
        # Gpu Temps Ramp Up        11 50 55 60 63 66 69 72 75
        # Gpu Temps Ramp Down      10 48 53 58 61 63 67 70 73
        # Heatsink Temps Ramp Up   11 50 55 65 70 75 80 85 90
        # Heatsink Temps Ramp Down 10 48 53 63 68 73 78 83 85
        # RPM Quiet                0 0 0    1800 2500 3200 3500 3800 4400       
        # RPM Balanced             0 0 2200 3200 3500 3800 4100 4400 4700
        # RPM Performance/Custom   0 0 2200 3600 3900 4200 4500 4800 5000

Disclaimer regarding fan config files

Do not use more than 9 points otherwise they'll be ignored and issues might be arised, I didn't
test that extensively. Using less points than 9 should be fine since i did some padding and checks
and it seemed ok but i didn't have the time nor energy to fully go throughly.

Second Disclaimer regarding fan config files
If the RPM values ar not in ascending order, or the ramp up and ramp down temps not abiding
to an ascending order too fan curves won't work properly. Please make sure to use the rpm
values in an ascending order and ramp up and ramp down values too. Also please make sure
to have each ramp up value paired with a ramp down value that is smaller than the one it's paired
with. Hopefully the config files i provided represent a clear example.

There are some binaries built already but it would be better if everyone compiled them themselves
because Windows might flag them.
You can find them at FanControl/FanControl/bin/Debug/net8.0

App was built with net8.0.
Files that should be present to have the App Running are

runtimes
fan_config_balanced.txt
fan_config_perfcust.txt
fan_config_quiet.txt
FanControl.deps.json
FanControl.dll
FanControl.exe
FanControl.pdb
FanControl.runtimeconfig.json
System.CodeDom.dll
System.Management.dll
WinRing0x64.dll
WinRing0x64.dll
WinRing0x64.dll
WinRing0x64.sys

#Added an archive with a debug version .exe, this one will still apply FanCurves but
it will also display them.
If you use less fan curve points but see 10(int) and 0xA fan points always don't worry
Because i use padding up to this value, your curve will still be the same, and remember
don't use more than 9 points.
# 

Feel free to fork this and modify it as long as you provide the LICENSE.md

### I don't plan on doing an GUI nor do i have the experience for it, at least not right now, maybe ever so don't wait for it. ###
