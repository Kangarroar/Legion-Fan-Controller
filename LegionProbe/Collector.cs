using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Management;
using System.Text;
using System.Text.Json;
using LegionFanController.Hardware;

namespace LegionProbe;

/// <summary>
/// Guided, read-only data collection. Takes full dumps of the EC RAM window while
/// the machine goes through known states (idle, CPU load, cooldown, GPU load, each
/// power mode), plus reference readings (nvidia-smi, ACPI thermal zone) so the
/// analyzer can locate temperature, fan RPM and fan-table registers on new models.
/// Never writes to the EC. The only thing it changes is the Lenovo power mode,
/// via the same WMI call as Fn+Q, and only if the user agrees; it is restored afterwards.
/// </summary>
internal sealed class Collector
{
    private readonly ProbeOptions _o;
    private readonly string _dir;
    private readonly StreamWriter _csv;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _cancelled;
    private CancellationTokenSource? _load;
    private PowerModeHelper.LegionPowerMode? _modeToRestore;
    private int _sampleCount;

    private Collector(ProbeOptions o, string dir)
    {
        _o = o;
        _dir = dir;
        _csv = new StreamWriter(Path.Combine(dir, "samples.csv"), false, new UTF8Encoding(false)) { AutoFlush = true };
        _csv.WriteLine("t_sec,phase,power_mode,nv_gpu_temp,nv_gpu_fan_pct,acpi_temp,io_errors,start,hex,nv_gpu_power_w,nv_gpu_pstate");
    }

    public static int Run(ProbeOptions o)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Banner(o);

        if (!o.Yes && !Ask("Start? [Y/n] ", true)) return 1;

        WarnAboutOtherTools();

        if (!ECUtils.Init())
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("\nCould not open the EC through PawnIO.");
            Console.ResetColor();
            Console.WriteLine("Install PawnIO (https://pawnio.eu) and put LpcIO.bin from PawnIO.Modules in");
            Console.WriteLine(@"C:\Program Files\PawnIO\  (Legion Fan Controller can install both for you), then run this again as Administrator.");
            // The elevated copy runs in its own window: without this it closes before the message can be read.
            if (!o.Yes)
            {
                Console.WriteLine("\nPress Enter to close.");
                Console.ReadLine();
            }
            return 2;
        }

        string info = SystemInfo.Model();
        string folderName = $"LegionProbe_{Sanitize(info)}_{DateTime.Now:yyyyMMdd_HHmmss}";
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LegionProbe");
        string dir = Path.Combine(root, folderName);
        Directory.CreateDirectory(dir);

        var c = new Collector(o, dir);
        Console.CancelKeyPress += (s, e) => { e.Cancel = true; c._cancelled = true; c._load?.Cancel(); };

        try
        {
            c.Collect();
        }
        finally
        {
            c.Cleanup();
        }

        string zip = dir + ".zip";
        if (File.Exists(zip)) File.Delete(zip);
        ZipFile.CreateFromDirectory(dir, zip);

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(c._cancelled ? "Stopped early. Partial data was saved:" : "Done. Please attach this file to your GitHub issue:");
        Console.ResetColor();
        Console.WriteLine("  " + zip);
        try { Process.Start("explorer.exe", $"/select,\"{zip}\""); } catch { }

        if (!o.Yes)
        {
            Console.WriteLine("\nPress Enter to close.");
            Console.ReadLine();
        }
        return 0;
    }

    private void Collect()
    {
        Step("System information");
        var infoDoc = SystemInfo.Collect();
        File.WriteAllText(Path.Combine(_dir, "info.json"),
            JsonSerializer.Serialize(infoDoc, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"  {infoDoc["model"]} | BIOS {infoDoc["bios_version"]} | EC chip id {infoDoc["ec_chip_id"]}");
        if (infoDoc["wmi_fan"] is Dictionary<string, object?> wf)
            Console.WriteLine($"  WMI fan table: {(wf.TryGetValue("fan_tables", out var ft) && ft is System.Collections.ICollection c ? $"{c.Count} entries" : "not available")}");
        File.WriteAllText(Path.Combine(_dir, "options.txt"),
            $"start=0x{_o.Start:X4} length=0x{_o.Length:X} interval={_o.IntervalSec}s quick={_o.Quick} gpu={!_o.NoGpu} modes={!_o.NoModes}\n");

        bool switchModes = false;
        if (!_o.NoModes && infoDoc.TryGetValue("gamezone_wmi", out var gz) && gz is true)
        {
            Console.WriteLine();
            Console.WriteLine("  The probe can switch Quiet / Balanced / Performance itself (same as pressing Fn+Q)");
            Console.WriteLine("  to see which EC bytes belong to each mode's fan table. Your mode is restored at the end.");
            switchModes = _o.Yes || Ask("  Allow switching power modes? [Y/n] ", true);
        }

        int idle = _o.Quick ? 20 : 45, cpu = _o.Quick ? 45 : 120, cool = _o.Quick ? 25 : 60;
        int gpu = _o.Quick ? 30 : 60, gpuCool = _o.Quick ? 20 : 45;

        if (switchModes)
        {
            // Run the load phases in Balanced so they are comparable across machines.
            _modeToRestore = PowerModeHelper.GetCurrentPowerMode();
            SetMode(PowerModeHelper.LegionPowerMode.Balanced);
        }

        Step($"Idle baseline ({idle}s) - please don't use the laptop");
        SamplePhase("idle", idle);
        if (_cancelled) return;

        Step($"CPU load ({cpu}s) - all cores at 100%, fans will spin up");
        _load = new CancellationTokenSource();
        var workers = CpuLoad.Start(_load.Token);
        SamplePhase("cpu_load", cpu);
        _load.Cancel();
        Task.WaitAll(workers);
        if (_cancelled) return;

        Step($"CPU cooldown ({cool}s)");
        SamplePhase("cpu_cooldown", cool);
        if (_cancelled) return;

        if (!_o.NoGpu)
        {
            Step("GPU load (optional)");
            Console.WriteLine("  Start something that loads the dedicated GPU: a game, FurMark, 3DMark, a Blender render...");
            bool doGpu = !_o.Yes && Ask("  Press Enter when it's running (or type s then Enter to skip): ", true, skipWord: "s");
            if (doGpu)
            {
                SamplePhase("gpu_load", gpu);
                if (_cancelled) return;
                Console.Write("  Now close the GPU load and press Enter: ");
                Console.ReadLine();
                Step($"GPU cooldown ({gpuCool}s)");
                SamplePhase("gpu_cooldown", gpuCool);
                if (_cancelled) return;
            }
        }

        if (switchModes)
        {
            foreach (var mode in new[] { PowerModeHelper.LegionPowerMode.Quiet, PowerModeHelper.LegionPowerMode.Balanced, PowerModeHelper.LegionPowerMode.Performance })
            {
                Step($"Power mode: {mode}");
                SetMode(mode);
                Thread.Sleep(5000); // let the EC load that mode's tables
                SamplePhase($"mode_{mode.ToString().ToLowerInvariant()}", 3 * _o.IntervalSec, quiet: true);
                if (_cancelled) return;
            }
        }
        else if (!_o.NoModes && !_o.Yes)
        {
            Step("Power modes (manual)");
            Console.WriteLine("  Use Fn+Q to cycle modes. The power button LED shows the mode:");
            Console.WriteLine("  blue = Quiet, white = Balanced, red = Performance.");
            foreach (var name in new[] { "quiet", "balanced", "performance" })
            {
                bool go = Ask($"  Switch to {name.ToUpperInvariant()}, wait 5 seconds, then press Enter (s to skip): ", true, skipWord: "s");
                if (!go) continue;
                SamplePhase($"mode_{name}", 3 * _o.IntervalSec, quiet: true);
                if (_cancelled) return;
            }
        }

        Console.WriteLine($"\n  {_sampleCount} samples collected.");
    }

    private void SamplePhase(string phase, int seconds, bool quiet = false)
    {
        var end = _clock.Elapsed + TimeSpan.FromSeconds(seconds);
        while (_clock.Elapsed < end && !_cancelled)
        {
            var started = _clock.Elapsed;
            TakeSample(phase, quiet);
            var wait = TimeSpan.FromSeconds(_o.IntervalSec) - (_clock.Elapsed - started);
            if (wait > TimeSpan.Zero) Thread.Sleep(wait);
        }
    }

    private void TakeSample(string phase, bool quiet)
    {
        double t = _clock.Elapsed.TotalSeconds;
        var (nvTemp, nvFan, nvPower, nvPState) = Reference.NvidiaSmi();
        double? acpi = Reference.AcpiTemp();
        string mode = PowerModeHelper.GetCurrentPowerMode().ToString();

        var hex = new StringBuilder(_o.Length * 2);
        int errors = 0;
        for (int i = 0; i < _o.Length; i++)
        {
            if (!ECUtils.TryReadECByte((ushort)(_o.Start + i), out byte b)) errors++;
            hex.Append(b.ToString("X2"));
        }

        _csv.WriteLine(string.Join(",",
            t.ToString("F1", CultureInfo.InvariantCulture), phase, mode,
            Fmt(nvTemp), Fmt(nvFan), Fmt(acpi), errors,
            $"0x{_o.Start:X4}", hex, Fmt(nvPower), nvPState ?? ""));
        _sampleCount++;

        if (!quiet)
        {
            // Live readout from the Gen5/6 addresses, just so the user sees progress.
            int cpuT = ECUtils.ReadCpuTemp(), gpuT = ECUtils.ReadGpuTemp();
            int f1 = ECUtils.ReadFan1Rpm(), f2 = ECUtils.ReadFan2Rpm();
            Console.Write($"\r  [{phase,-13}] t={t,6:F0}s  EC(gen5/6 map) CPU {cpuT,3}°C GPU {gpuT,3}°C fans {f1,5}/{f2,5} rpm" +
                          (nvTemp.HasValue ? $"  nvidia {nvTemp}°C" : "") + (errors > 0 ? $"  io errors {errors}" : "") + "    ");
        }
    }

    private void SetMode(PowerModeHelper.LegionPowerMode mode)
    {
        if (!PowerModeHelper.SetPowerMode(mode))
            Console.WriteLine($"  (could not switch to {mode} via WMI)");
    }

    private void Cleanup()
    {
        _load?.Cancel();
        if (_modeToRestore is { } restore && restore != PowerModeHelper.LegionPowerMode.Custom)
        {
            Console.WriteLine($"\n  Restoring power mode {restore}");
            PowerModeHelper.SetPowerMode(restore);
        }
        _csv.Dispose();
        ECUtils.Cleanup();
    }

    private static void Banner(ProbeOptions o)
    {
        Console.WriteLine("LegionProbe - EC data collector for Legion Fan Controller");
        Console.WriteLine("=========================================================");
        Console.WriteLine("This tool only READS the embedded controller. It does not change fan tables.");
        Console.WriteLine($"It takes about {(o.Quick ? "3" : "7")}-{(o.Quick ? "5" : "10")} minutes:");
        Console.WriteLine("  1. idle baseline   2. CPU stress + cooldown   3. optional GPU load you start yourself");
        Console.WriteLine("  4. a few seconds in each power mode (Quiet / Balanced / Performance)");
        Console.WriteLine("Keep the laptop plugged in, on a desk, and don't use it during the timed steps.");
        Console.WriteLine("Ctrl+C stops early and still saves what was collected.\n");
    }

    private static void WarnAboutOtherTools()
    {
        string[] writers = { "Lenovo Fan Controller", "LegionFanControl", "LenovoLegionToolkit", "FanControl" };
        var running = writers.Where(n => Process.GetProcessesByName(n).Length > 0).ToList();
        if (running.Count == 0) return;

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"\nThese fan tools are running: {string.Join(", ", running)}");
        Console.WriteLine("They rewrite the fan tables and would hide what the firmware does. Please close them first");
        Console.WriteLine("(Lenovo Vantage can stay open).");
        Console.ResetColor();
        Console.Write("Press Enter to continue anyway. ");
        Console.ReadLine();
    }

    private static bool Ask(string prompt, bool defaultYes, string skipWord = "n")
    {
        Console.Write(prompt);
        string? answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(answer)) return defaultYes;
        return !(answer == skipWord || answer == "n" || answer == "no");
    }

    private static void Step(string title)
    {
        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"> {title}");
        Console.ResetColor();
    }

    private static string Fmt(double? v) => v.HasValue ? v.Value.ToString("F1", CultureInfo.InvariantCulture) : "";

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        string r = sb.ToString().Trim('_');
        return r.Length == 0 ? "unknown" : (r.Length > 40 ? r[..40] : r);
    }
}

/// <summary>Busy-loop math on every core until cancelled.</summary>
internal static class CpuLoad
{
    public static Task[] Start(CancellationToken token)
    {
        return Enumerable.Range(0, Environment.ProcessorCount).Select(i => Task.Factory.StartNew(() =>
        {
            double x = i + 1.0;
            while (!token.IsCancellationRequested)
            {
                for (int k = 0; k < 100_000; k++)
                    x = Math.Sqrt(x * 1.000001 + Math.Sin(x)) + 1.0;
            }
            GC.KeepAlive(x);
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
    }
}

/// <summary>Independent temperature readings to correlate EC bytes against.</summary>
internal static class Reference
{
    private static bool _nvidiaMissing;   // nvidia-smi isn't installed, or never gives a temperature
    private static int _nvidiaFailStreak;
    private static bool _nvidiaBasicOnly;  // this driver rejects the power.draw / pstate query
    private static int _extendedMisses;
    private static bool _acpiMissing;

    private const string FullFields = "temperature.gpu,fan.speed,power.draw,pstate";
    private const string BasicFields = "temperature.gpu,fan.speed";

    /// <summary>
    /// GPU temperature, fan %, power draw (W) and P-state. Values the GPU doesn't report
    /// ([N/A]) come back null. If a driver rejects the whole query, this drops to the
    /// temperature-only query, so the GPU temperature is never lost over the extra fields.
    /// </summary>
    public static (double? Temp, double? FanPct, double? PowerW, string? PState) NvidiaSmi()
    {
        if (_nvidiaMissing) return (null, null, null, null);

        if (!_nvidiaBasicOnly)
        {
            var full = QueryNvidia(FullFields);
            if (_nvidiaMissing) return (null, null, null, null);
            if (Num(full, 0) is { } temp)
            {
                _nvidiaFailStreak = 0;
                _extendedMisses = 0;
                string? pstate = full!.Length > 3 && full[3].StartsWith("P") ? full[3] : null;
                return (temp, Num(full, 1), Num(full, 2), pstate);
            }
        }

        var basic = QueryNvidia(BasicFields);
        if (Num(basic, 0) is { } basicTemp)
        {
            _nvidiaFailStreak = 0;
            // Only give up on the extra fields once they fail twice in a row while
            // the plain query works, not over one slow call.
            if (!_nvidiaBasicOnly && ++_extendedMisses >= 2) _nvidiaBasicOnly = true;
            return (basicTemp, Num(basic, 1), null, null);
        }

        if (++_nvidiaFailStreak >= 3) _nvidiaMissing = true; // no NVIDIA GPU answering
        return (null, null, null, null);
    }

    private static string[]? QueryNvidia(string fields)
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", $"--query-gpu={fields} --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi)!;
            var read = p.StandardOutput.ReadLineAsync();
            if (!read.Wait(3000))
            {
                try { p.Kill(); } catch { }
                return null;
            }
            p.WaitForExit(1000);
            return (read.Result ?? "").Split(',').Select(x => x.Trim()).ToArray();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            _nvidiaMissing = true; // not installed
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static double? Num(string[]? parts, int i) =>
        parts != null && parts.Length > i && double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    public static double? AcpiTemp()
    {
        if (_acpiMissing) return null;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            foreach (ManagementObject o in searcher.Get())
            {
                // Tenths of Kelvin.
                double c = Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15;
                return Math.Round(c, 1);
            }
        }
        catch { }
        _acpiMissing = true;
        return null;
    }
}

internal static class SystemInfo
{
    public static string Model()
    {
        string family = Wmi(@"root\CIMV2", "Win32_ComputerSystemProduct", "Version");
        string mt = Wmi(@"root\CIMV2", "Win32_ComputerSystemProduct", "Name");
        string s = $"{family} {mt}".Trim();
        return s.Length > 0 ? s : "unknown";
    }

    public static Dictionary<string, object?> Collect()
    {
        var d = new Dictionary<string, object?>
        {
            ["probe_version"] = 2,
            ["collected_at"] = DateTime.Now.ToString("o"),
            ["model"] = Model(),
            ["machine_type"] = Wmi(@"root\CIMV2", "Win32_ComputerSystemProduct", "Name"),
            ["system_family"] = Wmi(@"root\CIMV2", "Win32_ComputerSystem", "SystemFamily"),
            ["system_sku"] = Wmi(@"root\CIMV2", "Win32_ComputerSystem", "SystemSKUNumber"),
            ["bios_version"] = Wmi(@"root\CIMV2", "Win32_BIOS", "SMBIOSBIOSVersion"),
            ["bios_date"] = Wmi(@"root\CIMV2", "Win32_BIOS", "ReleaseDate"),
            ["cpu"] = Wmi(@"root\CIMV2", "Win32_Processor", "Name"),
            ["gpus"] = WmiAll(@"root\CIMV2", "Win32_VideoController", "Name"),
            ["os"] = Environment.OSVersion.VersionString,
        };

        bool ok1 = ECUtils.TryReadECByte(0x2000, out byte id1);
        bool ok2 = ECUtils.TryReadECByte(0x2001, out byte id2);
        d["ec_chip_id"] = ok1 && ok2 ? $"0x{id1:X2}{id2:X2}" : "read failed";
        d["app_gen_guess"] = ECUtils.DetectLegionGen();

        var lenovoClasses = LenovoWmiClasses();
        d["lenovo_wmi_classes"] = lenovoClasses;
        bool gameZone = lenovoClasses.Contains("LENOVO_GAMEZONE_DATA");
        d["gamezone_wmi"] = gameZone;
        // Without GameZone WMI the helper just returns its Balanced default, which read as a real value.
        d["power_mode_at_start"] = gameZone ? PowerModeHelper.GetCurrentPowerMode().ToString() : "unknown (no GameZone WMI)";
        d["wmi_fan"] = WmiFanInfo.Collect(lenovoClasses);
        return d;
    }

    private static string Wmi(string scope, string cls, string prop)
    {
        var all = WmiAll(scope, cls, prop);
        return all.Count > 0 ? all[0] : "";
    }

    /// <summary>
    /// Lenovo's WMI classes in root\WMI. WMI schema queries don't support LIKE (it
    /// silently returns nothing), so list every class and filter by name.
    /// </summary>
    internal static List<string> LenovoWmiClasses()
    {
        var list = new List<string>();
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM meta_class");
            foreach (ManagementBaseObject o in searcher.Get())
            {
                string? name = o.SystemProperties["__CLASS"]?.Value?.ToString();
                if (name != null && name.StartsWith("LENOVO", StringComparison.OrdinalIgnoreCase)) list.Add(name);
            }
        }
        catch { }
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    internal static List<string> WmiAll(string scope, string cls, string prop, string? where = null)
    {
        var list = new List<string>();
        try
        {
            string q = $"SELECT {prop} FROM {cls}" + (where != null ? $" WHERE {where}" : "");
            using var searcher = new ManagementObjectSearcher(scope, q);
            foreach (ManagementBaseObject o in searcher.Get())
            {
                string? v = o[prop]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(v)) list.Add(v);
            }
        }
        catch { }
        return list;
    }
}
