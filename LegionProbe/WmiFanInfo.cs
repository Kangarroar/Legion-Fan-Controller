using System.Management;

namespace LegionProbe;

/// <summary>
/// Read-only look at Lenovo's WMI fan interface, the way newer Legions (Gen 7+) take
/// custom fan curves (LENOVO_FAN_METHOD Fan_Set_Table, levels 0-10 at 10 firmware
/// temperatures listed in LENOVO_FAN_TABLE_DATA). Only getters are called, nothing is
/// set. Runs once with the system info, before EC sampling starts, and every call has
/// its own time limit, so on Gen 5/6 or non-Legion models it just reports what's missing.
/// </summary>
internal static class WmiFanInfo
{
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(5);

    public static Dictionary<string, object?> Collect(List<string> lenovoClasses)
    {
        var d = new Dictionary<string, object?>();
        bool fanMethod = lenovoClasses.Contains("LENOVO_FAN_METHOD");
        bool fanTableData = lenovoClasses.Contains("LENOVO_FAN_TABLE_DATA");
        bool gameZone = lenovoClasses.Contains("LENOVO_GAMEZONE_DATA");
        bool otherMethod = lenovoClasses.Contains("LENOVO_OTHER_METHOD");

        d["fan_method_class"] = fanMethod;
        d["fan_table_data_class"] = fanTableData;

        if (gameZone)
            d["smart_fan_version"] = Call("LENOVO_GAMEZONE_DATA", "IsSupportSmartFan", "Data");

        if (otherMethod)
        {
            var thermal = Call("LENOVO_OTHER_METHOD", "GetSupportThermalMode", "mode");
            d["thermal_modes_raw"] = thermal;
            // WMI hands this back unsigned, which Plain() turns into a long.
            if (thermal is int or long)
                d["custom_mode_supported"] = (Convert.ToInt64(thermal) & (1 << 16)) != 0;
            d["legion_zone_version"] = Call("LENOVO_OTHER_METHOD", "Get_Support_LegionZone_Version", "Version");
        }

        if (fanMethod)
        {
            d["full_speed_on"] = Call("LENOVO_FAN_METHOD", "Fan_Get_FullSpeed", "Status");
            for (int fan = 0; fan <= 1; fan++)
                d[$"fan{fan}_rpm"] = Call("LENOVO_FAN_METHOD", "Fan_GetCurrentFanSpeed", "CurrentFanSpeed", ("FanID", fan));
            foreach (int sensor in new[] { 0, 3, 4 })
                d[$"sensor{sensor}_temp"] = Call("LENOVO_FAN_METHOD", "Fan_GetCurrentSensorTemperature", "CurrentSensorTemperature", ("SensorID", sensor));
        }

        if (fanTableData)
            d["fan_tables"] = ReadAllInstances("LENOVO_FAN_TABLE_DATA");

        return d;
    }

    /// <summary>Calls a WMI getter and returns its output value, or an "error: ..." string.</summary>
    private static object? Call(string cls, string method, string outProp, (string Name, object Value)? input = null)
    {
        return WithLimit(() =>
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", $"SELECT * FROM {cls}");
            foreach (ManagementObject instance in searcher.Get())
            {
                ManagementBaseObject? inParams = null;
                if (input is { } p)
                {
                    inParams = instance.GetMethodParameters(method);
                    inParams[p.Name] = p.Value;
                }
                var result = instance.InvokeMethod(method, inParams, null);
                return Plain(result?[outProp]);
            }
            return "no instance";
        });
    }

    /// <summary>Every property of every instance, so unknown fields on new models are kept too.</summary>
    private static object? ReadAllInstances(string cls)
    {
        return WithLimit(() =>
        {
            var list = new List<Dictionary<string, object?>>();
            using var searcher = new ManagementObjectSearcher(@"root\WMI", $"SELECT * FROM {cls}");
            foreach (ManagementBaseObject o in searcher.Get())
            {
                var row = new Dictionary<string, object?>();
                foreach (PropertyData prop in o.Properties)
                    row[prop.Name] = Plain(prop.Value);
                list.Add(row);
            }
            return list;
        });
    }

    private static object? WithLimit(Func<object?> work)
    {
        try
        {
            var task = Task.Run(work);
            return task.Wait(CallLimit) ? task.Result : "error: timed out";
        }
        catch (AggregateException ex) when (ex.InnerException != null)
        {
            return Error(ex.InnerException);
        }
        catch (Exception ex)
        {
            return Error(ex);
        }
    }

    // WMI's status code (AccessDenied, NotSupported...) reads the same in every Windows language.
    private static string Error(Exception ex) => ex is ManagementException me
        ? $"error: {me.ErrorCode}: {me.Message}".Trim()
        : $"error: {ex.GetType().Name}: {ex.Message}".Trim();

    // JSON-friendly values: numbers stay numbers, arrays become lists.
    private static object? Plain(object? v) => v switch
    {
        null => null,
        string s => s,
        bool b => b,
        byte or sbyte or short or ushort or int => Convert.ToInt32(v),
        uint or long or ulong => Convert.ToInt64(v),
        Array a => a.Cast<object?>().Select(Plain).ToList(),
        _ => v.ToString()
    };
}
