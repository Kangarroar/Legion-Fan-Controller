using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LegionFanController.Hardware
{
    internal static class PawnIODriver
    {
        private const uint DEVICE_TYPE = 41394u << 16;  // 0xA1B20000
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821 << 2);  // 0xA1B22084
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841 << 2);   // 0xA1B22104
        private const int FN_NAME_LENGTH = 32;

        private static SafeFileHandle _deviceHandle;
        private static bool _initialized = false;
        public static bool IsInitialized => _initialized;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        public static bool Initialize()
        {
            if (_initialized) return true;

            try
            {
                // Open device
                _deviceHandle = CreateFile(
                    @"\\?\GLOBALROOT\Device\PawnIO",
                    0xC0000000,
                    0x00000003,
                    IntPtr.Zero,
                    3,
                    0x00000080,
                    IntPtr.Zero);

                if (_deviceHandle.IsInvalid)
                {
                    Debug.WriteLine($"Failed to open device: {Marshal.GetLastWin32Error()}");
                    return false;
                }

                // Load module
                string modulePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "PawnIO", "LpcIO.bin");

                if (!File.Exists(modulePath))
                {
                    Debug.WriteLine($"Module not found: {modulePath}");
                    return false;
                }

                byte[] module = File.ReadAllBytes(modulePath);

                bool success = DeviceIoControl(
                    _deviceHandle.DangerousGetHandle(),
                    IOCTL_PIO_LOAD_BINARY,
                    module,
                    (uint)module.Length,
                    null,
                    0,
                    out _,
                    IntPtr.Zero);

                if (!success)
                {
                    Debug.WriteLine($"Load module failed: {Marshal.GetLastWin32Error()}");
                    return false;
                }

                // Select slot 1 (0x4E/0x4F)
                byte[] slotParam = new byte[8];
                BitConverter.GetBytes(1L).CopyTo(slotParam, 0);
                if (!ExecuteIoctl("ioctl_select_slot", slotParam, null))
                {
                    Debug.WriteLine("Select slot failed");
                    return false;
                }

                // Find bars
                if (!ExecuteIoctl("ioctl_find_bars", new byte[0], null))
                {
                    Debug.WriteLine("Find bars failed");
                    return false;
                }

                _initialized = true;
                Debug.WriteLine("PawnIO initialized");
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Init error: {ex.Message}");
                return false;
            }
        }

        private static bool ExecuteIoctl(string name, byte[] inputParams, byte[] outputBuffer)
        {
            byte[] input = new byte[FN_NAME_LENGTH + inputParams.Length];
            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
            Array.Copy(nameBytes, input, Math.Min(FN_NAME_LENGTH - 1, nameBytes.Length));
            if (inputParams.Length > 0)
                Array.Copy(inputParams, 0, input, FN_NAME_LENGTH, inputParams.Length);

            return DeviceIoControl(
                _deviceHandle.DangerousGetHandle(),
                IOCTL_PIO_EXECUTE_FN,
                input,
                (uint)input.Length,
                outputBuffer,
                outputBuffer != null ? (uint)outputBuffer.Length : 0,
                out _,
                IntPtr.Zero);
        }

        public static byte ReadIoPortByte(ushort port)
        {
            if (!_initialized) return 0;

            byte[] input = new byte[8];
            BitConverter.GetBytes((long)port).CopyTo(input, 0);
            byte[] output = new byte[8];

            if (!ExecuteIoctl("ioctl_pio_inb", input, output))
                return 0;

            return output[0];
        }

        public static bool TryReadIoPortByte(ushort port, out byte value)
        {
            value = 0;
            if (!_initialized) return false;

            byte[] input = new byte[8];
            BitConverter.GetBytes((long)port).CopyTo(input, 0);
            byte[] output = new byte[8];

            if (!ExecuteIoctl("ioctl_pio_inb", input, output))
                return false;

            value = output[0];
            return true;
        }

        public static bool WriteIoPortByte(ushort port, byte value)
        {
            if (!_initialized) return false;

            byte[] input = new byte[16];
            BitConverter.GetBytes((long)port).CopyTo(input, 0);
            input[8] = value;

            return ExecuteIoctl("ioctl_pio_outb", input, null);
        }

        public static void Shutdown()
        {
            _deviceHandle?.Close();
            _initialized = false;
        }

        /// <summary>
        /// Tears down the current device handle and opens a fresh one, re-loading
        /// the module. Used after the system resumes from sleep/hibernate, where the
        /// previously opened PawnIO handle may have been invalidated.
        /// </summary>
        public static bool Reinitialize()
        {
            Shutdown();
            return Initialize();
        }
    }

    /// <summary>
    /// Serializes every indexed EC transaction (address-high, address-low, data
    /// through ports 0x4E/0x4F). The sequence is multi-step, so two transactions
    /// that interleave select the wrong EC address and read or write the wrong
    /// register. Reads and writes share one in-process lock, and the system-wide
    /// ISA bus mutex used by HWiNFO, LibreHardwareMonitor, FanControl and others
    /// is taken as well so their polling of the same ports cannot interleave.
    /// </summary>
    internal static class EcBus
    {
        private const string IsaBusMutexName = @"Global\Access_ISABUS.HTP.Method";
        private static readonly TimeSpan MutexTimeout = TimeSpan.FromMilliseconds(1000);
        private static readonly object Gate = new object();
        private static Mutex? _isaMutex;
        private static bool _mutexResolved;
        private static long _ioErrorCount;
        private static long _mutexTimeouts;

        /// <summary>Monotonic count of failed EC transactions. Compare before/after an operation.</summary>
        public static long IoErrorCount => Interlocked.Read(ref _ioErrorCount);

        public static void RecordIoError() => Interlocked.Increment(ref _ioErrorCount);

        public static T Run<T>(Func<T> transaction)
        {
            lock (Gate)
            {
                bool owned = AcquireIsaMutex();
                try
                {
                    return transaction();
                }
                finally
                {
                    if (owned)
                    {
                        try { _isaMutex!.ReleaseMutex(); } catch { }
                    }
                }
            }
        }

        public static void Run(Action transaction) => Run(() => { transaction(); return true; });

        private static bool AcquireIsaMutex()
        {
            if (!_mutexResolved)
            {
                _mutexResolved = true;
                try
                {
                    _isaMutex = new Mutex(false, IsaBusMutexName);
                }
                catch (UnauthorizedAccessException)
                {
                    try { _isaMutex = Mutex.OpenExisting(IsaBusMutexName); }
                    catch (Exception ex) { Debug.WriteLine($"ISA bus mutex unavailable: {ex.Message}"); }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"ISA bus mutex unavailable: {ex.Message}");
                }
            }

            if (_isaMutex == null) return false;

            try
            {
                if (_isaMutex.WaitOne(MutexTimeout)) return true;

                // Holders keep it for microseconds; a timeout means a hung holder.
                // Go ahead rather than leave a fan-table write half done.
                if (Interlocked.Increment(ref _mutexTimeouts) <= 5)
                    Lenovo_Fan_Controller.Logger.Warn("ISA bus mutex wait timed out; continuing without it");
                return false;
            }
            catch (AbandonedMutexException)
            {
                return true; // the previous holder died; we own it now
            }
            catch
            {
                return false;
            }
        }
    }

    internal static class ECUtils
    {
        private const ushort EC_ADDR_PORT = 0x4E;
        private const ushort EC_DATA_PORT = 0x4F;
        private static bool _initialized = false;
        public static bool DEBUG_MODE = false;

        public static bool Init()
        {
            if (_initialized) return true;
            _initialized = PawnIODriver.Initialize();
            return _initialized;
        }

        /// <summary>
        /// Forces the underlying driver connection to be rebuilt, regardless of the
        /// current initialized state. Call this on resume from sleep/hibernate before
        /// re-applying the fan curve, since the EC and PawnIO handle may have reset.
        /// </summary>
        public static bool Reinit()
        {
            _initialized = EcBus.Run(() => PawnIODriver.Reinitialize());
            return _initialized;
        }

        public static void Cleanup() => EcBus.Run(() => PawnIODriver.Shutdown());

        public static byte ReadECByte(ushort addr)
        {
            TryReadECByte(addr, out byte value);
            return value;
        }

        /// <summary>
        /// Reads one EC byte. Returns false if any port I/O in the transaction failed
        /// (e.g. a stale PawnIO handle after resume), so callers can tell a real 0 from an error.
        /// </summary>
        public static bool TryReadECByte(ushort addr, out byte value)
        {
            value = 0;
            if (!PawnIODriver.IsInitialized) return false;

            byte read = 0;
            bool ok = EcBus.Run(() =>
            {
                bool okInner = true;
                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2E);
                okInner &= PawnIODriver.WriteIoPortByte(EC_DATA_PORT, 0x11);
                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2F);
                okInner &= PawnIODriver.WriteIoPortByte(EC_DATA_PORT, (byte)((addr >> 8) & 0xFF));

                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2E);
                okInner &= PawnIODriver.WriteIoPortByte(EC_DATA_PORT, 0x10);
                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2F);
                okInner &= PawnIODriver.WriteIoPortByte(EC_DATA_PORT, (byte)(addr & 0xFF));

                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2E);
                okInner &= PawnIODriver.WriteIoPortByte(EC_DATA_PORT, 0x12);
                okInner &= PawnIODriver.WriteIoPortByte(EC_ADDR_PORT, 0x2F);

                return okInner && PawnIODriver.TryReadIoPortByte(EC_DATA_PORT, out read);
            });

            value = read;
            if (!ok) EcBus.RecordIoError();
            return ok;
        }

        private static ushort ReadECWord(ushort lsbAddr, ushort msbAddr)
        {
            byte lsb = ReadECByte(lsbAddr);
            byte msb = ReadECByte(msbAddr);
            return (ushort)((msb << 8) | lsb);
        }

        public static int ReadFan1Rpm()
        {
            ushort raw = ReadECWord((ushort)ECRegister.FAN1_RPM_LSB, (ushort)ECRegister.FAN1_RPM_MSB);
            if (DEBUG_MODE) Debug.WriteLine($"Fan1 Raw: {raw}");
            return SanitizeRpm(raw);
        }

        public static int ReadFan2Rpm()
        {
            ushort raw = ReadECWord((ushort)ECRegister.FAN2_RPM_LSB, (ushort)ECRegister.FAN2_RPM_MSB);
            if (DEBUG_MODE) Debug.WriteLine($"Fan2 Raw: {raw}");
            return SanitizeRpm(raw);
        }

        private static int SanitizeRpm(ushort rpm)
        {
            if (rpm == 0x0000 || rpm == 0xFFFF || rpm > 20000)
                return 0;
            return rpm;
        }

        public static int ReadCpuTemp()
        {
            int val = ReadECByte((ushort)ECRegister.CPU_TEMP);
            if (DEBUG_MODE) Debug.WriteLine($"CPU Temp Raw: {val}");
            return val;
        }

        public static int ReadGpuTemp()
        {
            int val = ReadECByte((ushort)ECRegister.GPU_TEMP);
            if (DEBUG_MODE) Debug.WriteLine($"GPU Temp Raw: {val}");
            return val;
        }

        public static int ReadVrmTemp()
        {
            return ReadECByte((ushort)ECRegister.VRM_TEMP);
        }

        /// <summary>EC chip id from 0x2000/0x2001 (e.g. 0x8227), or null if the read failed.</summary>
        public static ushort? ReadChipId()
        {
            if (!TryReadECByte(0x2000, out byte hi) || !TryReadECByte(0x2001, out byte lo)) return null;
            return (ushort)((hi << 8) | lo);
        }

        /// <summary>
        /// Chips whose fan tables are known to sit at the Gen5/Gen6 addresses this app writes.
        /// Newer Legions (e.g. 0x5507 / 0x5508 / 0x5263, Gen 8-10) mostly keep fan curves
        /// behind WMI and hold other data (power limits, ...) at these addresses.
        /// </summary>
        public static bool IsKnownCompatibleChip(ushort chipId) =>
            chipId is 0x5570 or 0x5571 or 0x8226 or 0x8227;

        public static int DetectLegionGen()
        {
            // Method 1: Read EC chip ID (read-only, no risk)
            byte idLow = ECUtils.ReadECByte(0x2000);
            byte idHigh = ECUtils.ReadECByte(0x2001);
            ushort chipId = (ushort)((idLow << 8) | idHigh);

            Debug.WriteLine($"EC chip ID: 0x{chipId:X4}");

            switch (chipId)
            {
                case 0x5570:
                case 0x5571:
                    Debug.WriteLine("Detected Gen5 by chip ID");
                    return 5;
                case 0x8226:
                case 0x8227:
                    Debug.WriteLine("Detected Gen6 by chip ID");
                    return 6;
                default:
                    Debug.WriteLine($"Unknown chip ID: 0x{chipId:X4}, falling back to register test");
                    break;
            }

            // Method 2: Test registers (fallback for unknown chips)
            return DetectLegionGenByRegisters();
        }

        private static int DetectLegionGenByRegisters()
        {
            // Read Gen5 registers
            byte fan1AccGen5 = ECUtils.ReadECByte(0xC3DC);
            byte fan1DecGen5 = ECUtils.ReadECByte(0xC3DD);
            byte fan2AccGen5 = ECUtils.ReadECByte(0xC3DE);
            byte fan2DecGen5 = ECUtils.ReadECByte(0xC3DF);

            // Read Gen6 registers (first byte of each table)
            byte fanAccGen6 = ECUtils.ReadECByte(0xC560);
            byte fanDecGen6 = ECUtils.ReadECByte(0xC570);

            // Check if registers are valid (not 0xFF)
            bool hasGen5 = (fan1AccGen5 != 0xFF && fan1AccGen5 != 0x00) ||
                           (fan1DecGen5 != 0xFF && fan1DecGen5 != 0x00) ||
                           (fan2AccGen5 != 0xFF && fan2AccGen5 != 0x00) ||
                           (fan2DecGen5 != 0xFF && fan2DecGen5 != 0x00);

            bool hasGen6 = (fanAccGen6 != 0xFF && fanAccGen6 != 0x00) &&
                           (fanDecGen6 != 0xFF && fanDecGen6 != 0x00);

            Debug.WriteLine($"Gen5 register test: {(hasGen5 ? "valid" : "invalid")}");
            Debug.WriteLine($"Gen6 register test: {(hasGen6 ? "valid" : "invalid")}");

            if (hasGen6 && !hasGen5)
            {
                Debug.WriteLine("Detected Gen6 by register test");
                return 6;
            }

            if (hasGen5 && !hasGen6)
            {
                Debug.WriteLine("Detected Gen5 by register test");
                return 5;
            }

            // Both exist or both invalid - default to Gen5
            Debug.WriteLine("Register test ambiguous, defaulting to Gen5");
            return 5;
        }
    }

    internal enum ECRegister : ushort
    {
        CPU_TEMP = 0xC538,
        GPU_TEMP = 0xC539,
        VRM_TEMP = 0xC53A,
        FAN1_RPM_LSB = 0xC5E0,
        FAN1_RPM_MSB = 0xC5E1,
        FAN2_RPM_LSB = 0xC5E2,
        FAN2_RPM_MSB = 0xC5E3
    }
}