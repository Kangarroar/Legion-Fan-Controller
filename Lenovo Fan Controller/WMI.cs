using LegionFanController.Hardware;
using System;
using System.Diagnostics;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

public static class PowerModeHelper
{
    public enum LegionPowerMode
    {
        Quiet = 1,
        Balanced = 2,
        Performance = 3,
        Custom = 255
    }

    /// <summary>Last WMI failure message from SetPowerModeAndWaitAsync, for the error dialog and log.</summary>
    public static string LastError { get; private set; } = "";

    public static bool SetPowerMode(LegionPowerMode mode)
    {
        ManagementScope scope = null;
        ManagementObjectSearcher searcher = null;

        try
        {
            scope = new ManagementScope("\\\\.\\ROOT\\WMI");
            searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM LENOVO_GAMEZONE_DATA"));

            foreach (ManagementObject instance in searcher.Get())
            {
                var inParams = instance.GetMethodParameters("SetSmartFanMode");
                inParams["Data"] = (int)mode;
                instance.InvokeMethod("SetSmartFanMode", inParams, null);
                return true;
            }
            return false;
        }
        catch (ManagementException ex)
        {
            Debug.WriteLine($"WMI Error (Set): {ex.Message}");
            return false;
        }
        finally
        {
            searcher?.Dispose();
            // ManagementScope doesn't need disposal in most versions
        }
    }

    public static async Task<bool> SetPowerModeAndWaitAsync(LegionPowerMode mode, int legionGen, int timeoutMs = 2000)
    {
        LastError = "";
        try
        {
            // Select registers based on generation
            ushort acclAddr, declAddr, tempAddr;

            if (legionGen == 5)
            {
                acclAddr = 0xC3DC;
                declAddr = 0xC3DD;
                tempAddr = 0xC580;  // CPU first temp point
            }
            else
            {
                acclAddr = 0xC560;
                declAddr = 0xC570;
                tempAddr = 0xC580;
            }

            // Read values before mode change
            byte beforeAccl = ECUtils.ReadECByte(acclAddr);
            byte beforeDecl = ECUtils.ReadECByte(declAddr);
            byte beforeTemp = ECUtils.ReadECByte(tempAddr);

            // Call WMI
            var scope = new ManagementScope("\\\\.\\ROOT\\WMI");
            var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM LENOVO_GAMEZONE_DATA"));

            bool invoked = false;
            foreach (ManagementObject instance in searcher.Get())
            {
                var inParams = instance.GetMethodParameters("SetSmartFanMode");
                inParams["Data"] = (int)mode;
                instance.InvokeMethod("SetSmartFanMode", inParams, null);
                invoked = true;
                break;
            }

            if (!invoked)
            {
                LastError = "No LENOVO_GAMEZONE_DATA WMI instance found (root\\WMI).";
                return false;
            }

            // Poll for change
            int elapsed = 0;
            int interval = 50;

            while (elapsed < timeoutMs)
            {
                await Task.Delay(interval);
                elapsed += interval;

                byte afterAccl = ECUtils.ReadECByte(acclAddr);
                byte afterDecl = ECUtils.ReadECByte(declAddr);
                byte afterTemp = ECUtils.ReadECByte(tempAddr);

                if (afterAccl != beforeAccl || afterDecl != beforeDecl || afterTemp != beforeTemp)
                {
                    Debug.WriteLine($"EC mode changed: Gen{legionGen} Accl {beforeAccl}->{afterAccl}, Decl {beforeDecl}->{afterDecl}, Temp {beforeTemp}->{afterTemp}");
                    await Task.Delay(100);
                    return true;
                }
            }

            Debug.WriteLine($"EC mode change timeout (Gen{legionGen})");
            return true;
        }
        catch (Exception ex)
        {
            // Not only ManagementException: COMException/UnauthorizedAccessException
            // from WMI used to escape and crash the click handler.
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            Debug.WriteLine($"WMI Error: {LastError}");
            return false;
        }
    }

    public static LegionPowerMode GetCurrentPowerMode()
    {
        ManagementScope scope = null;
        ManagementObjectSearcher searcher = null;

        try
        {
            scope = new ManagementScope("\\\\.\\ROOT\\WMI");
            searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM LENOVO_GAMEZONE_DATA"));

            foreach (ManagementObject instance in searcher.Get())
            {
                var outParams = instance.InvokeMethod("GetSmartFanMode", null, null);
                if (outParams != null && outParams["Data"] != null)
                {
                    return (LegionPowerMode)Convert.ToInt32(outParams["Data"]);
                }
            }
            return LegionPowerMode.Balanced;
        }
        catch (ManagementException ex)
        {
            Debug.WriteLine($"WMI Error (Get): {ex.Message}");
            return LegionPowerMode.Balanced;
        }
        finally
        {
            searcher?.Dispose();
        }
    }

    public static string PowerModeToProfile(LegionPowerMode mode)
    {
        return mode switch
        {
            LegionPowerMode.Quiet => "quiet",
            LegionPowerMode.Balanced => "balanced",
            LegionPowerMode.Performance => "performance",
            LegionPowerMode.Custom => "performance",
            _ => "default"
        };
    }
}
/// <summary>
/// Firmware "fans at full speed" switch (the dust-cleaning / max-fan mode Lenovo
/// Legion Toolkit uses): root\WMI LENOVO_FAN_METHOD Fan_Set_FullSpeed / Fan_Get_FullSpeed.
/// The EC runs the fans at maximum while it is on and returns to its current fan
/// table when it is turned off, so nothing has to be saved or restored.
/// </summary>
public static class FanFullSpeed
{
    public static string LastError { get; private set; } = "";

    /// <summary>Returns null if the method is missing or fails on this model.</summary>
    public static bool? Get()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope("\\\\.\\ROOT\\WMI"),
                new ObjectQuery("SELECT * FROM LENOVO_FAN_METHOD"));
            foreach (ManagementObject instance in searcher.Get())
            {
                var outParams = instance.InvokeMethod("Fan_Get_FullSpeed", null, null);
                if (outParams?["Status"] != null)
                    return Convert.ToBoolean(outParams["Status"]);
            }
            LastError = "LENOVO_FAN_METHOD not available";
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// Sets full speed and reads it back. True only if the firmware confirms the new state,
    /// which can take a moment, so the read-back is retried for about a second.
    /// </summary>
    public static bool Set(bool on)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope("\\\\.\\ROOT\\WMI"),
                new ObjectQuery("SELECT * FROM LENOVO_FAN_METHOD"));
            foreach (ManagementObject instance in searcher.Get())
            {
                var inParams = instance.GetMethodParameters("Fan_Set_FullSpeed");
                inParams["Status"] = on ? 1 : 0;
                instance.InvokeMethod("Fan_Set_FullSpeed", inParams, null);
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(250);
                    bool? now = Get();
                    if (now == on) return true;
                    if (now == null) return false; // Get() set LastError
                }
                LastError = $"the firmware still reports full speed {(on ? "off" : "on")} after the call";
                return false;
            }
            LastError = "LENOVO_FAN_METHOD not available";
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
        }
        return false;
    }
}
