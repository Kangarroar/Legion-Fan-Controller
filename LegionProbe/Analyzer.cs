using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace LegionProbe;

/// <summary>
/// Turns a probe zip/folder into a candidate register map:
///  - temperature bytes (rise under load, fall in cooldown, correlate with nvidia-smi)
///  - fan RPM words (16-bit little-endian pairs that climb under load)
///  - fan tables (runs of bytes that are constant within a power mode but differ
///    between modes; ascending runs are flagged as threshold / RPM tables)
///  - values at the known Gen5/Gen6 addresses, to see whether the layout matches
/// The output is a starting point for a human, not an authoritative map.
/// </summary>
internal static class Analyzer
{
    private sealed record Sample(double T, string Phase, string Mode, double? NvTemp, double? AcpiTemp, int Errors, byte[] Data, double? NvPower = null);

    private static readonly (string Name, int Addr, int Len)[] KnownGen56 =
    {
        ("CPU_TEMP", 0xC538, 1), ("GPU_TEMP", 0xC539, 1), ("VRM_TEMP", 0xC53A, 1),
        ("FAN1_RPM (LE word)", 0xC5E0, 2), ("FAN2_RPM (LE word)", 0xC5E2, 2),
        ("FAN_CUR_POINT", 0xC534, 1), ("FAN_POINTS_NO", 0xC535, 1),
        ("FAN1_RPM table (x100)", 0xC551, 9), ("FAN2_RPM table (x100)", 0xC541, 9),
        ("CPU_RAMP_UP", 0xC580, 10), ("CPU_RAMP_DOWN", 0xC591, 10),
        ("GPU_RAMP_UP", 0xC5A0, 10), ("GPU_RAMP_DOWN", 0xC5B1, 10),
        ("HST_RAMP_UP", 0xC5C0, 10), ("HST_RAMP_DOWN", 0xC5D1, 10),
        ("ACC/DEC gen5", 0xC3DC, 4), ("ACC gen6", 0xC560, 10), ("DEC gen6", 0xC570, 10),
        ("FAN_TABLE_CHG_COUNTER", 0xC5FE, 2),
    };

    public static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("usage: LegionProbe analyze <LegionProbe_*.zip | folder>");
            return 1;
        }

        string input = args[0];
        string dir = input;
        string? temp = null;
        if (File.Exists(input) && input.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            temp = Path.Combine(Path.GetTempPath(), "LegionProbe_" + Guid.NewGuid().ToString("N"));
            ZipFile.ExtractToDirectory(input, temp);
            dir = temp;
        }

        try
        {
            string csv = Path.Combine(dir, "samples.csv");
            if (!File.Exists(csv))
            {
                Console.WriteLine($"samples.csv not found in {input}");
                return 1;
            }

            var (start, samples) = Load(csv);
            string report = BuildReport(dir, start, samples);

            string outPath = File.Exists(input)
                ? Path.ChangeExtension(input, ".report.txt")
                : Path.Combine(dir, "report.txt");
            File.WriteAllText(outPath, report);
            Console.WriteLine(report);
            Console.WriteLine($"\nReport written to {outPath}");
            return 0;
        }
        finally
        {
            if (temp != null) try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static (int Start, List<Sample> Samples) Load(string path)
    {
        var list = new List<Sample>();
        int start = 0xC000;
        foreach (string line in File.ReadLines(path).Skip(1))
        {
            var p = line.Split(',');
            if (p.Length < 9) continue;
            start = Convert.ToInt32(p[7], 16);
            list.Add(new Sample(
                D(p[0]) ?? 0, p[1], p[2], D(p[3]), D(p[5]),
                int.TryParse(p[6], out var e) ? e : 0,
                Convert.FromHexString(p[8]),
                p.Length > 9 ? D(p[9]) : null));
        }
        return (start, list);

        static double? D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>
    /// Gen 7+ Legions take fan curves through WMI (Fan_Set_Table) instead of EC tables.
    /// Legion Toolkit offers that when the firmware supports Custom mode and reports
    /// smart fan version 4-7 or Legion Zone version 1-4, with 10-point fan tables.
    /// </summary>
    internal static void AppendWmiFanSummary(StringBuilder sb, string infoJson)
    {
        sb.AppendLine("\n--- WMI fan control (Gen 7+ path) ---");
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(infoJson);
            if (!doc.RootElement.TryGetProperty("wmi_fan", out var wf))
            {
                sb.AppendLine("(not collected; probe version too old)");
                return;
            }
            int Int(string name) => wf.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : -1;
            bool Bool(string name) => wf.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;

            int smartFan = Int("smart_fan_version"), zone = Int("legion_zone_version");
            // Probes up to 3.2.0-beta.2 dropped custom_mode_supported; the raw bits are there.
            bool custom = Bool("custom_mode_supported") ||
                          wf.TryGetProperty("thermal_modes_raw", out var tm) && tm.ValueKind == System.Text.Json.JsonValueKind.Number &&
                          (tm.GetInt64() & (1 << 16)) != 0;
            int tables = 0, tenPoint = 0;
            if (wf.TryGetProperty("fan_tables", out var ft) && ft.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var row in ft.EnumerateArray())
                {
                    tables++;
                    if (row.TryGetProperty("FanTable_Data", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Array && f.GetArrayLength() == 10 &&
                        row.TryGetProperty("SensorTable_Data", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Array && s.GetArrayLength() == 10)
                        tenPoint++;
                }
            }

            sb.AppendLine($"LENOVO_FAN_METHOD: {Bool("fan_method_class")}   LENOVO_FAN_TABLE_DATA: {Bool("fan_table_data_class")} ({tables} entries, {tenPoint} with 10 points)");
            sb.AppendLine($"Smart fan version: {(smartFan < 0 ? "n/a" : smartFan)}   Legion Zone version: {(zone < 0 ? "n/a" : zone)}   Custom mode: {custom}");
            bool versionOk = smartFan is >= 4 and <= 7 || zone is >= 1 and <= 4;
            bool denied = wf.EnumerateObject().Any(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String &&
                                                        p.Value.GetString()!.StartsWith("error: AccessDenied"));
            if (denied && !(custom && versionOk))
            {
                sb.AppendLine("=> Windows denied some of the WMI calls, so this can't tell yet. Run it again from an Administrator terminal.");
                return;
            }
            sb.AppendLine(custom && versionOk && tenPoint >= 2
                ? "=> Custom fan curves through WMI look available on this model (levels 0-10 at the firmware's 10 temperatures)."
                : custom && versionOk
                ? "=> Custom mode is supported, but the firmware lists no 10-point fan tables, so a WMI fan curve can't be confirmed. EC fan tables (Gen 5/6 style) are the known route."
                : "=> No WMI fan-curve support detected; EC fan tables (Gen 5/6 style) are the only route.");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"(could not read: {ex.Message})");
        }
    }

    private static string BuildReport(string dir, int start, List<Sample> all)
    {
        var sb = new StringBuilder();
        string infoPath = Path.Combine(dir, "info.json");
        sb.AppendLine("LegionProbe report");
        sb.AppendLine("==================");
        if (File.Exists(infoPath))
        {
            string infoText = File.ReadAllText(infoPath);
            sb.AppendLine(infoText);
            AppendWmiFanSummary(sb, infoText);
        }

        var good = all.Where(s => s.Errors == 0).ToList();
        int len = good.Count > 0 ? good[0].Data.Length : 0;
        sb.AppendLine($"\nSamples: {all.Count} ({all.Count - good.Count} with read errors, ignored)  window 0x{start:X4}-0x{start + len - 1:X4}");
        sb.AppendLine("Phases: " + string.Join(", ", good.GroupBy(s => s.Phase).Select(g => $"{g.Key}={g.Count()}")));
        if (good.Count < 5 || len == 0)
        {
            sb.AppendLine("Not enough clean samples to analyze.");
            return sb.ToString();
        }

        var idle = good.Where(s => s.Phase == "idle").ToList();
        var load = LateHalf(good.Where(s => s.Phase == "cpu_load").ToList());
        var cool = LateHalf(good.Where(s => s.Phase == "cpu_cooldown").ToList());
        var gpuLoad = LateHalf(good.Where(s => s.Phase == "gpu_load").ToList());
        var timed = good.Where(s => !s.Phase.StartsWith("mode_")).ToList();

        // ---- Temperatures --------------------------------------------------------
        sb.AppendLine("\n--- Temperature candidates (CPU load) ---");
        sb.AppendLine("addr    idle   load   cool   rise  r(nvidia)  r(acpi)");
        var temps = new List<(int Addr, double Rise)>();
        for (int i = 0; i < len; i++)
        {
            if (!InRange(timed, i, 15, 115)) continue;
            double rise = Mean(load, i) - Mean(idle, i);
            double fall = Mean(load, i) - Mean(cool, i);
            if (load.Count > 0 && rise >= 5 && fall >= 2) temps.Add((i, rise));
        }
        foreach (var (i, rise) in temps.OrderByDescending(x => x.Rise).Take(15))
        {
            sb.AppendLine($"0x{start + i:X4}  {Mean(idle, i),5:F1}  {Mean(load, i),5:F1}  {Mean(cool, i),5:F1}  {rise,5:F1}  " +
                          $"{Corr(timed, i, s => s.NvTemp),8}  {Corr(timed, i, s => s.AcpiTemp),7}");
        }
        if (temps.Count == 0) sb.AppendLine("(none: no byte rose >=5 under load and fell afterwards)");

        if (timed.Any(s => s.NvTemp.HasValue))
        {
            sb.AppendLine("\n--- GPU temperature candidates (best correlation with nvidia-smi) ---");
            var gpu = Enumerable.Range(0, len)
                .Where(i => InRange(timed, i, 15, 115) && Spread(timed, i) >= 3)
                .Select(i => (i, r: CorrValue(timed, i, s => s.NvTemp)))
                .Where(x => x.r.HasValue).OrderByDescending(x => x.r).Take(8);
            foreach (var (i, r) in gpu)
                sb.AppendLine($"0x{start + i:X4}  r={r:F2}  idle {Mean(idle, i):F1}  gpu_load {Mean(gpuLoad, i):F1}");
        }

        // ---- Fan RPM words -------------------------------------------------------
        sb.AppendLine("\n--- Fan RPM candidates (16-bit little-endian word at addr, addr+1) ---");
        sb.AppendLine("addr    idle    load    max");
        var fans = new List<(int Addr, double Rise)>();
        for (int i = 0; i + 1 < len; i++)
        {
            var w = timed.Select(s => s.Data[i] | (s.Data[i + 1] << 8)).ToList();
            if (w.Any(v => v > 8000)) continue;
            // A real tach reading moves in the low byte too. If only the high byte changes,
            // this is a single status/temperature byte next to another one, not an RPM word
            // (seen on an IdeaPad: a 21-26 °C byte read as "5376-6656 RPM").
            if (load.Select(s => s.Data[i]).Distinct().Count() < 4) continue;
            // A fan goes up and down; a word that only ever climbs is a timer
            // (an IdeaPad has a millisecond uptime counter at 0xC0F0..0xC0F2).
            int drops = 0;
            for (int k = 1; k < w.Count; k++) if (w[k] < w[k - 1]) drops++;
            if (drops <= 1 && w.Distinct().Count() > 10) continue;
            double wi = idle.Count > 0 ? idle.Average(s => s.Data[i] | (s.Data[i + 1] << 8)) : 0;
            double wl = load.Count > 0 ? load.Average(s => s.Data[i] | (s.Data[i + 1] << 8)) : 0;
            if (wl - wi >= 300 && wl >= 1000) fans.Add((i, wl - wi));
        }
        foreach (var (i, _) in fans.OrderByDescending(x => x.Rise).Take(10))
        {
            double wi = idle.Count > 0 ? idle.Average(s => s.Data[i] | (s.Data[i + 1] << 8)) : 0;
            double wl = load.Average(s => s.Data[i] | (s.Data[i + 1] << 8));
            int max = timed.Max(s => s.Data[i] | (s.Data[i + 1] << 8));
            sb.AppendLine($"0x{start + i:X4}  {wi,6:F0}  {wl,6:F0}  {max,5}");
        }
        if (fans.Count == 0)
        {
            int next = start + len;
            sb.AppendLine("(none found in this window; fans may be reported as a level, see below, or live elsewhere" +
                          (next + 0x800 <= 0x10000 ? $": try --start {next:X4} --length 800)" : ")"));
        }

        // ---- Fan level bytes -----------------------------------------------------
        // Simpler ECs (an IdeaPad Slim 3) report a fan step 0-3 instead of an RPM: it jumps
        // up when load starts and stays up through cooldown while the fan spins down.
        sb.AppendLine("\n--- Fan level candidates (small steps that go up under load and stay up in cooldown) ---");
        sb.AppendLine("addr    idle   load   cool   max");
        int levels = 0;
        for (int i = 0; i < len && idle.Count > 0 && load.Count > 0 && cool.Count > 0; i++)
        {
            var v = timed.Select(s => (int)s.Data[i]).ToList();
            int distinct = v.Distinct().Count();
            if (distinct < 2 || distinct > 8 || v.Max() > 10) continue;
            int drops = 0;
            for (int k = 1; k < v.Count; k++) if (v[k] < v[k - 1]) drops++;
            if (drops == 0) continue; // only climbs: an event counter
            double mi = Mean(idle, i), ml = Mean(load, i), mc = Mean(cool, i);
            if (ml - mi < 0.5 || mc - mi < 0.3) continue;
            sb.AppendLine($"0x{start + i:X4}  {mi,5:F1}  {ml,5:F1}  {mc,5:F1}  {v.Max(),4}");
            levels++;
        }
        if (levels == 0) sb.AppendLine("(none)");

        // ---- Mode-dependent tables ----------------------------------------------
        // power_mode is what WMI reported at each sample. When it changes during the mode
        // step it's real and beats the step label: cycling Fn+Q by hand can land on the
        // wrong mode. Without GameZone WMI it never changes, so the labels are kept.
        var modeSamples = good.Where(s => s.Phase.StartsWith("mode_")).ToList();
        static bool RealMode(string m) => m is "Quiet" or "Balanced" or "Performance";
        bool byReportedMode = modeSamples.Select(s => s.Mode).Where(RealMode).Distinct().Count() >= 2;
        string ModeKey(Sample s) => byReportedMode && RealMode(s.Mode) ? "mode_" + s.Mode.ToLowerInvariant() : s.Phase;
        var modes = modeSamples.GroupBy(ModeKey).ToDictionary(g => g.Key, g => g.ToList());
        sb.AppendLine("\n--- Mode-dependent runs (constant within a mode, different between modes) ---");
        int mislabeled = modeSamples.Count(s => ModeKey(s) != s.Phase);
        if (mislabeled > 0)
            sb.AppendLine($"(grouped by the power mode Windows reported: {mislabeled} samples were taken in a different mode than their step said)");
        if (modes.Count < 2)
        {
            sb.AppendLine("(fewer than two power modes captured)");
        }
        else
        {
            var names = modes.Keys.OrderBy(k => k).ToList();
            // Samples outside the mode step were all taken in one mode, so a real mode
            // setting can't change there; ring buffers and counters do (and got listed).
            var otherSamples = good.Where(s => !s.Phase.StartsWith("mode_")).ToList();
            bool[] modeDep = new bool[len];
            for (int i = 0; i < len; i++)
            {
                bool stable = modes.Values.All(g => g.All(s => s.Data[i] == g[0].Data[i]));
                bool differs = modes.Values.Select(g => g[0].Data[i]).Distinct().Count() > 1;
                bool steadyOutside = otherSamples.Count == 0 || otherSamples.All(s => s.Data[i] == otherSamples[0].Data[i]);
                modeDep[i] = stable && differs && steadyOutside;
            }

            foreach (var (runStart, runLen) in Runs(modeDep, maxGap: 1))
            {
                sb.AppendLine($"0x{start + runStart:X4}..0x{start + runStart + runLen - 1:X4} ({runLen} bytes){KnownLabel(start + runStart, runLen)}");
                foreach (var n in names)
                {
                    var bytes = Enumerable.Range(runStart, runLen).Select(i => modes[n][0].Data[i]).ToArray();
                    string tag = runLen >= 4 && Ascending(bytes) ? "  <- ascending" : "";
                    sb.AppendLine($"    {n,-17} {string.Join(" ", bytes.Select(b => b.ToString("D3")))}{tag}");
                }
            }
        }

        // ---- Static ascending runs (tables that look the same in every mode) ------
        sb.AppendLine("\n--- Static ascending runs (possible temperature-threshold or RPM tables) ---");
        var first = good[0].Data;
        bool[] isStatic = Enumerable.Range(0, len).Select(i => good.All(s => s.Data[i] == first[i])).ToArray();
        int shown = 0;
        for (int i = 0; i < len && shown < 25; i++)
        {
            int j = i;
            while (j + 1 < len && isStatic[j + 1] && isStatic[j] && first[j + 1] > first[j]) j++;
            int runLen = j - i + 1;
            if (runLen >= 5 && runLen <= 12 && first[i] <= 110 && first[j] <= 120)
            {
                sb.AppendLine($"0x{start + i:X4} ({runLen}): {string.Join(" ", first[i..(j + 1)].Select(b => b.ToString("D3")))}{KnownLabel(start + i, runLen)}");
                shown++;
                i = j;
            }
        }

        // ---- Known Gen5/6 map ----------------------------------------------------
        sb.AppendLine("\n--- Values at the known Gen5/Gen6 addresses ---");
        if (!KnownGen56.Any(k => k.Addr >= start && k.Addr + k.Len <= start + len))
            sb.AppendLine("(outside this window)");
        foreach (var (name, addr, n) in KnownGen56)
        {
            int off = addr - start;
            if (off < 0 || off + n > len) continue;
            string Vals(List<Sample> g) => g.Count == 0 ? "-" :
                string.Join(" ", Enumerable.Range(off, n).Select(i => ((int)Math.Round(g.Average(s => s.Data[i]))).ToString("D3")));
            sb.AppendLine($"{name,-24} 0x{addr:X4}  idle [{Vals(idle)}]  load [{Vals(load)}]");
        }

        AppendFanTargetCheck(sb, start, len, good);

        sb.AppendLine("\nNotes: candidates are heuristics. Confirm temperatures against HWiNFO, and fan words against the");
        sb.AppendLine("sound of the fans / Vantage readout. A new model is supported once CPU/GPU temp, both fan RPMs,");
        sb.AppendLine("and the RPM / ramp-up / ramp-down tables are located.");
        return sb.ToString();
    }

    /// <summary>
    /// On the Gen5/6 map, C534 is the current curve point (1-based), C551 the fan RPM
    /// table (x100), C5E4 the fan target the EC is driving (x100) and C5E0 the tach.
    /// A target well above the curve's RPM means something besides the curve (on the
    /// 16ACH6H probe from #21: the dGPU under load) is raising the fans.
    /// </summary>
    private static void AppendFanTargetCheck(StringBuilder sb, int start, int len, List<Sample> good)
    {
        int pt = 0xC534 - start, table = 0xC551 - start, target = 0xC5E4 - start, tach = 0xC5E0 - start;
        if (pt < 0 || table + 8 >= len || target >= len || tach + 1 >= len) return;

        sb.AppendLine("\n--- Fan target vs curve (Gen5/Gen6 map) ---");
        sb.AppendLine("phase              point  curve  target   tach  gpu W   (RPM, medians)");
        var flagged = new List<string>();
        foreach (var g in good.GroupBy(s => s.Phase))
        {
            var rows = g.Where(s => s.Data[pt] is >= 1 and <= 9).ToList();
            if (rows.Count == 0) continue;
            double point = Median(rows.Select(s => (double)s.Data[pt]));
            double curve = Median(rows.Select(s => s.Data[table + s.Data[pt] - 1] * 100.0));
            double tgt = Median(rows.Select(s => s.Data[target] * 100.0));
            double rpm = Median(rows.Select(s => (double)(s.Data[tach] | s.Data[tach + 1] << 8)));
            var watts = rows.Where(s => s.NvPower.HasValue).Select(s => s.NvPower!.Value).ToList();
            string w = watts.Count > 0 ? $"{Median(watts),5:F0}" : "    -";
            bool above = tgt - curve >= 300;
            if (above) flagged.Add(g.Key);
            sb.AppendLine($"{g.Key,-18} {point,5:F0}  {curve,5:F0}  {tgt,6:F0}  {rpm,5:F0}  {w}{(above ? "   <- target above the curve" : "")}");
        }
        if (flagged.Count > 0)
            sb.AppendLine($"Something besides the fan curve raised the fan target in: {string.Join(", ", flagged)}. " +
                          "Writing the fan table can't lower that.");
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        if (v.Count == 0) return double.NaN;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    private static string KnownLabel(int addr, int len)
    {
        var hit = KnownGen56.Where(k => addr < k.Addr + k.Len && k.Addr < addr + len).Select(k => k.Name).ToList();
        return hit.Count > 0 ? $"   [overlaps gen5/6: {string.Join(", ", hit)}]" : "";
    }

    private static List<Sample> LateHalf(List<Sample> s) => s.Skip(s.Count / 2).ToList();

    private static double Mean(List<Sample> s, int i) => s.Count == 0 ? double.NaN : s.Average(x => x.Data[i]);

    private static bool InRange(List<Sample> s, int i, int lo, int hi) => s.All(x => x.Data[i] >= lo && x.Data[i] <= hi);

    private static int Spread(List<Sample> s, int i) => s.Max(x => x.Data[i]) - s.Min(x => x.Data[i]);

    private static bool Ascending(byte[] b)
    {
        for (int i = 1; i < b.Length; i++) if (b[i] < b[i - 1]) return false;
        return b[^1] > b[0];
    }

    private static IEnumerable<(int Start, int Len)> Runs(bool[] mask, int maxGap)
    {
        int i = 0;
        while (i < mask.Length)
        {
            if (!mask[i]) { i++; continue; }
            int s = i, last = i;
            int j = i + 1;
            while (j < mask.Length && j - last <= maxGap + 1)
            {
                if (mask[j]) last = j;
                j++;
            }
            yield return (s, last - s + 1);
            i = last + 1;
        }
    }

    private static string Corr(List<Sample> s, int i, Func<Sample, double?> reference)
    {
        var r = CorrValue(s, i, reference);
        return r.HasValue ? r.Value.ToString("F2", CultureInfo.InvariantCulture) : "-";
    }

    private static double? CorrValue(List<Sample> s, int i, Func<Sample, double?> reference)
    {
        var pairs = s.Where(x => reference(x).HasValue).Select(x => (X: (double)x.Data[i], Y: reference(x)!.Value)).ToList();
        if (pairs.Count < 5) return null;
        double mx = pairs.Average(p => p.X), my = pairs.Average(p => p.Y);
        double sxy = pairs.Sum(p => (p.X - mx) * (p.Y - my));
        double sxx = pairs.Sum(p => (p.X - mx) * (p.X - mx));
        double syy = pairs.Sum(p => (p.Y - my) * (p.Y - my));
        if (sxx == 0 || syy == 0) return null;
        return sxy / Math.Sqrt(sxx * syy);
    }
}
