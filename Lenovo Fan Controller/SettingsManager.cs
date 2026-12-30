using LegionFanController.Hardware;
using Microsoft.Win32;
using System;

namespace Lenovo_Fan_Controller
{
    public static class SettingsManager
    {
        private const string RegistryKeyPath = @"Software\LegionFanController";
        private const string ShowGpuTempKey = "ShowGpuTemp";
        private const string StartMinimizedKey = "StartMinimized";
        private const string UnlockMaxRpmKey = "UnlockMaxRpm";
        private const string LockPointsKey = "LockPoints";
        private const string EnableSafeguardsKey = "EnableSafeguards";
        private const string AllowResizingKey = "AllowResizing";
        private const string LegionGenKey = "LegionGeneration";
        private const string CurveWatchdogKey = "CurveWatchdog";
        private const string HandBackOnExitKey = "HandBackOnExit";
        private const string AllowUnknownEcKey = "AllowUnknownEc";
        private const string SeparateFanCurvesKey = "SeparateFanCurves";
        private const string MeasuredCpuMaxRpmKey = "MeasuredCpuMaxRpm";
        private const string MeasuredGpuMaxRpmKey = "MeasuredGpuMaxRpm";

        // Default values
        public const bool DefaultShowGpuTemp = true;
        public const bool DefaultStartMinimized = true;
        public const bool DefaultUnlockMaxRpm = false;
        public const bool DefaultLockPoints = true;
        public const bool DefaultEnableSafeguards = true;
        public const bool DefaultAllowResizing = false;
        public const bool DefaultCurveWatchdog = true;
        public const bool DefaultHandBackOnExit = true;
        public const bool DefaultAllowUnknownEc = false;

        public const int NormalMaxRpm = 4500;
        public const int UnlockedMaxRpm = 5000;

        /// <summary>
        ///////////////////////////////////
        /// </summary>

        public static int LegionGeneration
        {
            get
            {
                try
                {
                    using var regKey = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
                    if (regKey?.GetValue(LegionGenKey) is int value && (value == 5 || value == 6))
                    {
                        return value;
                    }
                }
                catch { }

                int detected = ECUtils.DetectLegionGen();
                SetLegionGeneration(detected);
                return detected;
            }
            set
            {
                SetLegionGeneration(value);
            }
        }

        private static void SetLegionGeneration(int value)
        {
            try
            {
                using var regKey = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                regKey?.SetValue(LegionGenKey, value, RegistryValueKind.DWord);
            }
            catch { }
        }

        public static bool GetShowGpuTemp()
        {
            return GetBoolSetting(ShowGpuTempKey, DefaultShowGpuTemp);
        }

        /// <summary>
        /// Sets whether GPU temperature controls should be shown
        /// </summary>
        public static void SetShowGpuTemp(bool value)
        {
            SetBoolSetting(ShowGpuTempKey, value);
        }

        /// <summary>
        /// Gets whether the app should start minimized to tray
        /// </summary>
        public static bool GetStartMinimized()
        {
            return GetBoolSetting(StartMinimizedKey, DefaultStartMinimized);
        }

        /// <summary>
        /// Sets tray minimized
        /// </summary>
        public static void SetStartMinimized(bool value)
        {
            SetBoolSetting(StartMinimizedKey, value);
        }

        /// <summary>
        /// max rpm
        /// </summary>
        public static bool GetUnlockMaxRpm()
        {
            return GetBoolSetting(UnlockMaxRpmKey, DefaultUnlockMaxRpm);
        }

        /// <summary>
        /// Sets whether max RPM values should be unlocked
        /// </summary>
        public static void SetUnlockMaxRpm(bool value)
        {
            SetBoolSetting(UnlockMaxRpmKey, value);
        }

        public static bool GetLockPoints()
        {
            return GetBoolSetting(LockPointsKey, DefaultLockPoints);
        }

        public static void SetLockPoints(bool value)
        {
            SetBoolSetting(LockPointsKey, value);
        }

        public static bool GetEnableSafeguards()
        {
            return GetBoolSetting(EnableSafeguardsKey, DefaultEnableSafeguards);
        }

        public static void SetEnableSafeguards(bool value)
        {
            SetBoolSetting(EnableSafeguardsKey, value);
        }

        public static bool GetAllowResizing()
        {
            return GetBoolSetting(AllowResizingKey, DefaultAllowResizing);
        }

        public static void SetAllowResizing(bool value)
        {
            SetBoolSetting(AllowResizingKey, value);
        }

        /// <summary>
        /// Whether the curve watchdog re-applies the fan curve when the firmware resets the EC table.
        /// </summary>
        public static bool GetCurveWatchdog()
        {
            return GetBoolSetting(CurveWatchdogKey, DefaultCurveWatchdog);
        }

        public static void SetCurveWatchdog(bool value)
        {
            SetBoolSetting(CurveWatchdogKey, value);
        }

        /// <summary>On exit, round-trip the power mode so the firmware reloads its own fan table (#11).</summary>
        public static bool GetHandBackOnExit() => GetBoolSetting(HandBackOnExitKey, DefaultHandBackOnExit);
        public static void SetHandBackOnExit(bool value) => SetBoolSetting(HandBackOnExitKey, value);

        /// <summary>Allow fan-table writes on EC chips not known to use the Gen5/Gen6 layout.</summary>
        public static bool GetAllowUnknownEc() => GetBoolSetting(AllowUnknownEcKey, DefaultAllowUnknownEc);
        public static void SetAllowUnknownEc(bool value) => SetBoolSetting(AllowUnknownEcKey, value);

        /// <summary>Give the GPU-side fan its own RPM per curve point instead of mirroring the CPU fan.</summary>
        public static bool GetSeparateFanCurves() => GetBoolSetting(SeparateFanCurvesKey, false);
        public static void SetSeparateFanCurves(bool value) => SetBoolSetting(SeparateFanCurvesKey, value);

        /// <summary>
        /// Top of the RPM scale: the higher measured fan speed if "Measure max RPM" was run,
        /// otherwise the fixed 4500 (or 5000 with the old unlock setting).
        /// </summary>
        public static int GetMaxRpm()
        {
            if (GetMeasuredMaxRpm() is { } m) return Math.Max(m.Cpu, m.Gpu);
            return GetUnlockMaxRpm() ? UnlockedMaxRpm : NormalMaxRpm;
        }

        /// <summary>Each fan's top speed measured at firmware full speed, or null if never measured.</summary>
        public static (int Cpu, int Gpu)? GetMeasuredMaxRpm()
        {
            int cpu = GetIntSetting(MeasuredCpuMaxRpmKey), gpu = GetIntSetting(MeasuredGpuMaxRpmKey);
            return cpu > 0 && gpu > 0 ? (cpu, gpu) : null;
        }

        public static void SetMeasuredMaxRpm((int Cpu, int Gpu)? value)
        {
            try
            {
                using var regKey = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                if (value is { } v)
                {
                    regKey?.SetValue(MeasuredCpuMaxRpmKey, v.Cpu, RegistryValueKind.DWord);
                    regKey?.SetValue(MeasuredGpuMaxRpmKey, v.Gpu, RegistryValueKind.DWord);
                }
                else
                {
                    regKey?.DeleteValue(MeasuredCpuMaxRpmKey, false);
                    regKey?.DeleteValue(MeasuredGpuMaxRpmKey, false);
                }
            }
            catch { }
        }

        private static int GetIntSetting(string key)
        {
            try
            {
                using var regKey = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
                return regKey?.GetValue(key) is int value ? value : 0;
            }
            catch { return 0; }
        }

        private static bool GetBoolSetting(string key, bool defaultValue)
        {
            try
            {
                using var regKey = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
                if (regKey?.GetValue(key) is int value)
                {
                    return value != 0;
                }
                return defaultValue;
            }
            catch (Exception ex)
            {
                return defaultValue;
            }
        }

        private static void SetBoolSetting(string key, bool value)
        {
            try
            {
                using var regKey = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                regKey?.SetValue(key, value ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
            }
        }
    }
}

