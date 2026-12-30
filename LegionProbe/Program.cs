using System.Globalization;

namespace LegionProbe;

internal sealed class ProbeOptions
{
    // EC RAM window holding every register known for Gen5/Gen6 (0xC3DC..0xC64D).
    // Kept to EC RAM on purpose: the rest of the EC address space maps hardware
    // registers, some of which may have side effects when read.
    public ushort Start { get; set; } = 0xC000;
    public int Length { get; set; } = 0x800;
    public int IntervalSec { get; set; } = 2;
    public bool Quick { get; set; }
    public bool NoGpu { get; set; }
    public bool NoModes { get; set; }
    public bool Yes { get; set; }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("analyze", StringComparison.OrdinalIgnoreCase))
            return Analyzer.Run(args.Skip(1).ToArray());

        if (args.Length > 0 && args[0].Equals("wmi", StringComparison.OrdinalIgnoreCase))
        {
            // Quick read-only check of the WMI fan interface; no EC access.
            var classes = SystemInfo.WmiAll(@"root\WMI", "meta_class", "__CLASS", "__CLASS LIKE 'LENOVO%'");
            var info = new Dictionary<string, object?> { ["lenovo_wmi_classes"] = classes, ["wmi_fan"] = WmiFanInfo.Collect(classes) };
            string json = System.Text.Json.JsonSerializer.Serialize(info, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(json);
            var summary = new System.Text.StringBuilder();
            Analyzer.AppendWmiFanSummary(summary, json);
            Console.WriteLine(summary.ToString());
            return 0;
        }

        if (args.Any(a => a is "-h" or "--help" or "/?"))
        {
            Console.WriteLine("""
                LegionProbe                     guided, read-only EC data collection (run as Administrator)
                LegionProbe --quick             shorter phases (~4 min)
                LegionProbe --no-gpu            skip the GPU load step
                LegionProbe --no-modes          don't capture power modes
                LegionProbe --yes               no prompts (skips GPU step, switches modes automatically)
                LegionProbe --start C000 --length 800 --interval 2
                LegionProbe analyze <zip|folder>   build a candidate register report from a probe zip
                LegionProbe wmi                 check Lenovo's WMI fan-curve interface only (read-only, no EC)
                """);
            return 0;
        }

        var o = new ProbeOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--quick": o.Quick = true; break;
                case "--no-gpu": o.NoGpu = true; break;
                case "--no-modes": o.NoModes = true; break;
                case "--yes": o.Yes = true; break;
                case "--start" when i + 1 < args.Length: o.Start = ushort.Parse(Hex(args[++i]), NumberStyles.HexNumber); break;
                case "--length" when i + 1 < args.Length: o.Length = int.Parse(Hex(args[++i]), NumberStyles.HexNumber); break;
                case "--interval" when i + 1 < args.Length: o.IntervalSec = Math.Max(1, int.Parse(args[++i])); break;
            }
        }

        if (o.Start + o.Length > 0x10000)
        {
            Console.WriteLine("--start + --length must stay within 0x0000-0xFFFF");
            return 1;
        }

        if (!IsElevated())
        {
            // PawnIO port access needs administrator rights.
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, string.Join(" ", args))
                {
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return 0;
            }
            catch
            {
                Console.WriteLine("LegionProbe needs to run as Administrator (right-click > Run as administrator).");
                return 1;
            }
        }

        return Collector.Run(o);

        static bool IsElevated()
        {
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }

        static string Hex(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
    }
}
