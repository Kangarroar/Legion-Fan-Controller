# Help add support for your Legion: LegionProbe

Legion Fan Controller only works on models whose EC (embedded controller) layout is known.
Currently that's Gen 5 and Gen 6. If your model isn't supported, or temperatures and fans read wrong,
**LegionProbe** collects the data needed to map yours. It takes about 10 minutes.

## Is it safe?
- LegionProbe only **reads** the EC. It never writes fan tables or other EC values.
- It runs a CPU stress test for 2 minutes, so the fans will get loud. That's expected.
- If you allow it, it switches Quiet / Balanced / Performance through Lenovo's WMI interface,
  the same thing Fn+Q does. It puts your original mode back at the end.

## Before you start
1. Install **PawnIO**. If Legion Fan Controller already runs on this laptop, it's installed.
   Otherwise install it from https://pawnio.eu and put `LpcIO.bin` from
   [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules/releases) in `C:\Program Files\PawnIO\`.
2. **Close** Legion Fan Controller, LegionFanControl, Lenovo Legion Toolkit and FanControl.
   They rewrite the fan tables and would hide what the firmware does. Lenovo Vantage can stay open.
3. Plug in the charger and put the laptop on a desk.

## Run it
1. Download `LegionProbe.exe` from the [Releases](../../releases) page.
2. Double-click it and accept the administrator prompt.
3. Follow the steps on screen and don't use the laptop during the timed steps:
   - **Idle**: 45 s of doing nothing
   - **CPU load**: 2 min at 100%, then 1 min of cooldown
   - **GPU load (optional, but very useful)**: start a game, FurMark or 3DMark when asked. You stop it when told to.
   - **Power modes**: a few seconds each in Quiet, Balanced and Performance
4. When it's done, Explorer opens on a file like
   `Documents\LegionProbe\LegionProbe_<model>_<date>.zip`.

Run `LegionProbe.exe --quick` for a shorter run of about 4 minutes. Ctrl+C stops early and still saves what was collected.

Gen 7 and newer: also run `LegionProbe.exe wmi`. It takes a few seconds and checks whether your laptop takes fan curves
through Lenovo's WMI interface instead of the EC. Run it as Administrator if it shows access errors.

## Send it
Open a **New model support** issue and attach:
- the `.zip`
- your exact model, e.g. `Legion 5 Pro 16ACH6H`. It's on the sticker under the laptop, or in Vantage.
- if you can, a HWiNFO screenshot taken under load showing CPU and GPU temperature and both fan speeds.
  This makes confirming the registers much faster.

The zip contains your laptop model, BIOS version, CPU and GPU names, and raw EC bytes.
It has no personal files and no serial numbers.

---

## For maintainers: analyzing a probe

```
LegionProbe.exe analyze LegionProbe_<model>_<date>.zip
```

This writes `<zip>.report.txt` next to the zip, no administrator rights or Legion needed. It lists candidates for
CPU/GPU temperature, fan RPM and fan level, the fan tables (bytes that change with the power mode), whether WMI fan
curves are supported, and whether the model matches the Gen 5/6 layout. They're candidates: confirm them against
the user's HWiNFO screenshot before adding a map.

Build the exe with `dotnet publish LegionProbe -c Release`.
