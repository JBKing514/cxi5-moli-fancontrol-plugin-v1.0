// FanControl.MoliEc — FanControl plugin for the Google "Moli" Chromebook EC
// (Acer Chromebox CXI5 running MrChromebox Full UEFI BIOS).
//
// Talks to the ChromeOS EC through the PawnIO driver (LpcCrOSEC module),
// bypassing LibreHardwareMonitor's board whitelist (which lacks "Moli").
//
// Sensors: EC temp sensors (SSD / CPU VR / DIMM) from EC memmap 0x00-0x02,
//          fan RPM from EC memmap 0x10-0x11.
// Control: fan duty 0-100% via EC_CMD_PWM_SET_FAN_DUTY (0x24 v0).
//          Reset() restores EC automatic thermal control:
//          SET_FAN_TARGET_RPM(1) re-enables the fan (duty 0 disables it),
//          then THERMAL_AUTO_FAN_CTRL (0x52 v0) enables auto mode.
//
// Build:
//   csc /nologo /target:library /optimize+ /out:FanControl.MoliEc.dll ^
//       /reference:FanControl.Plugins.dll MoliEcFanControl.cs

using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using FanControl.Plugins;

namespace MoliEcFanControl
{
    public class Plugin : IPlugin2
    {
        #region PawnIO interop

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string fileName, uint desiredAccess,
            uint shareMode, IntPtr securityAttributes, uint creationDisposition,
            uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(IntPtr hDevice, uint ioControlCode,
            byte[] inBuffer, uint inBufferSize, byte[] outBuffer, uint outBufferSize,
            out uint bytesReturned, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private const uint DEVICE_TYPE = 41394u << 16;
        private const uint IOCTL_PIO_LOAD_BINARY = DEVICE_TYPE | (0x821u << 2);
        private const uint IOCTL_PIO_EXECUTE_FN = DEVICE_TYPE | (0x841u << 2);
        private const uint GENERIC_READWRITE = 0xC0000000;
        private const uint FILE_SHARE_READWRITE = 0x00000003;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const int FN_NAME_LENGTH = 32;
        private const int MAX_EC_SEND_BYTES = 34 * 8; // inArr has 38 longs, 4 header + 34 payload

        #endregion

        #region EC host command codes

        private const int CMD_GET_FAN_TARGET_RPM = 0x0020;
        private const int CMD_SET_FAN_TARGET_RPM = 0x0021;
        private const int CMD_SET_FAN_DUTY = 0x0024;
        private const int CMD_THERMAL_AUTO_FAN_CTRL = 0x0052;

        #endregion

        private readonly object _ioLock = new object();
        private readonly IPluginLogger _logger;

        private IntPtr _handle = IntPtr.Zero;
        private bool _moduleLoaded;

        private EcTempSensor _ssdTemp;
        private EcTempSensor _cpuVrTemp;
        private EcTempSensor _dimmTemp;
        private EcFanSensor _fanRpm;
        private EcFanControl _fanControl;

        public Plugin()
            : this(null)
        {
        }

        public Plugin(IPluginLogger logger)
        {
            _logger = logger;
        }

        public string Name
        {
            get { return "Moli EC (Chromebook)"; }
        }

        public void Initialize()
        {
            lock (_ioLock)
            {
                CloseHandleLocked();

                _handle = CreateFileW(@"\\?\GLOBALROOT\Device\PawnIO",
                    GENERIC_READWRITE, FILE_SHARE_READWRITE, IntPtr.Zero,
                    OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);

                bool handleOk = _handle != IntPtr.Zero && _handle.ToInt64() != -1;
                if (!handleOk)
                {
                    int err = Marshal.GetLastWin32Error();
                    _handle = IntPtr.Zero;
                    Log("Failed to open PawnIO device (Win32 error " + err + "). Make sure PawnIO is installed and FanControl runs elevated.");
                }
                else
                {
                    byte[] bin = GetLpcCrOsEcModule();
                    if (bin == null)
                    {
                        Log("Failed to locate LpcCrOSEC.bin (neither embedded in LibreHardwareMonitorLib nor next to plugin DLL).");
                        CloseHandleLocked();
                    }
                    else
                    {
                        uint returned;
                        _moduleLoaded = DeviceIoControl(_handle, IOCTL_PIO_LOAD_BINARY,
                            bin, (uint)bin.Length, null, 0, out returned, IntPtr.Zero);
                        if (!_moduleLoaded)
                        {
                            int err = Marshal.GetLastWin32Error();
                            Log("Failed to load LpcCrOSEC PawnIO module (Win32 error " + err + ").");
                            CloseHandleLocked();
                        }
                        else
                        {
                            Log("PawnIO LpcCrOSEC module loaded (" + bin.Length + " bytes).");
                        }
                    }
                }
            }

            _ssdTemp = new EcTempSensor("EC SSD", "moli-ec/ssd-temp");
            _cpuVrTemp = new EcTempSensor("EC CPU VR", "moli-ec/cpu-vr-temp");
            _dimmTemp = new EcTempSensor("EC DIMM", "moli-ec/dimm-temp");
            _fanRpm = new EcFanSensor("EC Fan", "moli-ec/fan-rpm");
            _fanControl = new EcFanControl(this, "EC Fan (duty)", "moli-ec/fan-duty",
                Name + "/" + _fanRpm.Id);
        }

        public void Load(IPluginSensorsContainer container)
        {
            container.TempSensors.Add(_ssdTemp);
            container.TempSensors.Add(_cpuVrTemp);
            container.TempSensors.Add(_dimmTemp);
            container.FanSensors.Add(_fanRpm);
            container.ControlSensors.Add(_fanControl);
        }

        public void Update()
        {
            if (!IsReady)
            {
                _ssdTemp.SetValue(null);
                _cpuVrTemp.SetValue(null);
                _dimmTemp.SetValue(null);
                _fanRpm.SetValue(null);
                return;
            }

            // One memmap read covering temps (0x00-0x02) and fan RPM (0x10-0x11).
            byte[] data = ReadMemmap(0, 0x20);
            if (data == null)
            {
                return; // keep last values on transient failure
            }

            _ssdTemp.SetFromMemmap(data, 0x00);
            _cpuVrTemp.SetFromMemmap(data, 0x01);
            _dimmTemp.SetFromMemmap(data, 0x02);
            _fanRpm.SetFromMemmap(data, 0x10);
        }

        public void Close()
        {
            lock (_ioLock)
            {
                CloseHandleLocked();
            }
        }

        private void CloseHandleLocked()
        {
            if (_handle != IntPtr.Zero && _handle.ToInt64() != -1)
            {
                CloseHandle(_handle);
            }
            _handle = IntPtr.Zero;
            _moduleLoaded = false;
        }

        private void Log(string message)
        {
            if (_logger != null)
            {
                _logger.Log("[MoliEc] " + message);
            }
        }

        #region EC IO

        internal bool IsReady
        {
            get
            {
                lock (_ioLock)
                {
                    return _moduleLoaded && _handle != IntPtr.Zero && _handle.ToInt64() != -1;
                }
            }
        }

        /// <summary>
        /// Executes an EC host command. Returns the received payload, or null on
        /// transport failure / EC error code.
        /// </summary>
        internal byte[] EcCommand(int version, int command, byte[] sendData, int recvSize)
        {
            int sendSize = sendData == null ? 0 : sendData.Length;
            if (sendSize > MAX_EC_SEND_BYTES || recvSize < 0 || recvSize > MAX_EC_SEND_BYTES)
            {
                return null;
            }

            long[] inArr = new long[38];
            inArr[0] = version;
            inArr[1] = command;
            inArr[2] = sendSize;
            inArr[3] = recvSize;
            if (sendSize > 0)
            {
                Buffer.BlockCopy(sendData, 0, inArr, 32, sendSize);
            }

            byte[] totalInput = new byte[FN_NAME_LENGTH + inArr.Length * 8];
            byte[] nameBytes = Encoding.ASCII.GetBytes("ioctl_ec_command");
            Buffer.BlockCopy(nameBytes, 0, totalInput, 0,
                Math.Min(FN_NAME_LENGTH - 1, nameBytes.Length));
            Buffer.BlockCopy(inArr, 0, totalInput, FN_NAME_LENGTH, inArr.Length * 8);

            int outLenLongs = 1 + (recvSize + 7) / 8;
            byte[] outBuf = new byte[outLenLongs * 8];
            uint returned;

            lock (_ioLock)
            {
                if (!_moduleLoaded || _handle == IntPtr.Zero || _handle.ToInt64() == -1)
                {
                    return null;
                }

                if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, totalInput,
                    (uint)totalInput.Length, outBuf, (uint)outBuf.Length, out returned, IntPtr.Zero))
                {
                    return null;
                }
            }

            if (returned < 8 || returned > (uint)outBuf.Length)
            {
                return null;
            }

            long result = BitConverter.ToInt64(outBuf, 0);
            if (result < 0)
            {
                return null; // EC returned an error code
            }

            if (recvSize == 0)
            {
                return new byte[0];
            }

            if (returned < (uint)(8 + recvSize))
            {
                return null;
            }

            byte[] payload = new byte[recvSize];
            Buffer.BlockCopy(outBuf, 8, payload, 0, recvSize);
            return payload;
        }

        /// <summary>
        /// Reads bytes from the EC memory map. Data starts at byte 0 (no result prefix).
        /// </summary>
        internal byte[] ReadMemmap(byte offset, byte bytes)
        {
            if (bytes == 0)
            {
                return new byte[0];
            }

            long[] inArr = new long[] { offset, bytes };
            byte[] totalInput = new byte[FN_NAME_LENGTH + 16];
            byte[] nameBytes = Encoding.ASCII.GetBytes("ioctl_ec_readmem");
            Buffer.BlockCopy(nameBytes, 0, totalInput, 0,
                Math.Min(FN_NAME_LENGTH - 1, nameBytes.Length));
            Buffer.BlockCopy(inArr, 0, totalInput, FN_NAME_LENGTH, 16);

            int outLenLongs = (bytes + 7) / 8;
            if (outLenLongs < 1)
            {
                outLenLongs = 1;
            }
            byte[] outBuf = new byte[outLenLongs * 8];
            uint returned;

            lock (_ioLock)
            {
                if (!_moduleLoaded || _handle == IntPtr.Zero || _handle.ToInt64() == -1)
                {
                    return null;
                }

                if (!DeviceIoControl(_handle, IOCTL_PIO_EXECUTE_FN, totalInput,
                    (uint)totalInput.Length, outBuf, (uint)outBuf.Length, out returned, IntPtr.Zero))
                {
                    return null;
                }
            }

            if (returned < bytes || returned > (uint)outBuf.Length)
            {
                return null;
            }

            byte[] data = new byte[bytes];
            Buffer.BlockCopy(outBuf, 0, data, 0, bytes);
            return data;
        }

        private static byte[] ExtractLpcCrOsEcResource(Assembly asm)
        {
            if (asm == null)
            {
                return null;
            }
            using (Stream stream = asm.GetManifestResourceStream("LibreHardwareMonitor.Resources.PawnIo.LpcCrOSEC.bin"))
            {
                if (stream == null)
                {
                    return null;
                }
                using (MemoryStream ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    return ms.Length > 0 ? ms.ToArray() : null;
                }
            }
        }

        private static byte[] GetLpcCrOsEcModule()
        {
            // 1. Prefer the already-loaded LibreHardwareMonitorLib in FanControl's process.
            try
            {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    AssemblyName asmName = loaded[i].GetName();
                    if (asmName != null && string.Equals(asmName.Name, "LibreHardwareMonitorLib", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] data = ExtractLpcCrOsEcResource(loaded[i]);
                        if (data != null)
                        {
                            return data;
                        }
                    }
                }
            }
            catch
            {
            }

            // 2. Fallback: load LibreHardwareMonitorLib.dll from BaseDirectory.
            try
            {
                string lhmPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LibreHardwareMonitorLib.dll");
                if (File.Exists(lhmPath))
                {
                    byte[] data = ExtractLpcCrOsEcResource(Assembly.LoadFrom(lhmPath));
                    if (data != null)
                    {
                        return data;
                    }
                }
            }
            catch
            {
            }

            // 3. Fallback: LpcCrOSEC.bin alongside the plugin DLL or in Plugins\.
            try
            {
                string pluginDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                string[] candidates = new string[]
                {
                    Path.Combine(pluginDir, "LpcCrOSEC.bin"),
                    Path.Combine(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins"), "LpcCrOSEC.bin")
                };
                for (int i = 0; i < candidates.Length; i++)
                {
                    if (File.Exists(candidates[i]))
                    {
                        byte[] data = File.ReadAllBytes(candidates[i]);
                        if (data.Length > 0)
                        {
                            return data;
                        }
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        #endregion

        #region Sensors

        private sealed class EcTempSensor : IPluginSensor
        {
            private float? _value;

            public EcTempSensor(string name, string id)
            {
                Name = name;
                Id = id;
            }

            public string Id { get; private set; }
            public string Name { get; private set; }
            public float? Value { get { return _value; } }

            public void Update()
            {
                // Values are refreshed by Plugin.Update() (IPlugin2 aggregate hook).
            }

            public void SetValue(float? value)
            {
                _value = value;
            }

            public void SetFromMemmap(byte[] data, byte offset)
            {
                byte raw = data[offset];
                // 0xFC-0xFF report sensor status / not-present (see ChromeOS EC memmap spec).
                if (raw >= 0xFC)
                {
                    _value = null;
                    return;
                }
                // Memmap stores Kelvin with a 200 K offset: C = raw + 200 - 273.
                _value = raw - 73f;
            }
        }

        private sealed class EcFanSensor : IPluginSensor
        {
            private float? _value;

            public EcFanSensor(string name, string id)
            {
                Name = name;
                Id = id;
            }

            public string Id { get; private set; }
            public string Name { get; private set; }
            public float? Value { get { return _value; } }

            public void Update()
            {
            }

            public void SetValue(float? value)
            {
                _value = value;
            }

            public void SetFromMemmap(byte[] data, byte offset)
            {
                ushort raw = (ushort)(data[offset] | (data[offset + 1] << 8));
                if (raw == 0xFFFF)
                {
                    _value = null;      // no such fan slot
                }
                else if (raw == 0xFFFE)
                {
                    _value = 0f;        // stalled (deprecated code)
                }
                else
                {
                    _value = raw;
                }
            }
        }

        private sealed class EcFanControl : IPluginControlSensor2
        {
            private readonly Plugin _plugin;
            private float? _value;

            public EcFanControl(Plugin plugin, string name, string id, string pairedFanSensorId)
            {
                _plugin = plugin;
                Name = name;
                Id = id;
                PairedFanSensorId = pairedFanSensorId;
            }

            public string Id { get; private set; }
            public string Name { get; private set; }
            public string PairedFanSensorId { get; private set; }
            public float? Value { get { return _value; } }

            public void Update()
            {
            }

            public void Set(float val)
            {
                if (float.IsNaN(val) || !_plugin.IsReady)
                {
                    return;
                }

                int pct = val <= 0f ? 0 : (val >= 100f ? 100 : (int)Math.Round(val));
                // v0: uint32 percent, applies to all fans (this board has one).
                byte[] data = new byte[4];
                data[0] = (byte)(pct & 0xFF);
                data[1] = (byte)((pct >> 8) & 0xFF);
                data[2] = (byte)((pct >> 16) & 0xFF);
                data[3] = (byte)((pct >> 24) & 0xFF);
                if (_plugin.EcCommand(0, CMD_SET_FAN_DUTY, data, 0) != null)
                {
                    _value = pct;
                }
            }

            public void Reset()
            {
                _value = null;
                if (!_plugin.IsReady)
                {
                    return;
                }
                // Re-enable the fan (duty 0 may have disabled it), then hand
                // control back to the EC's automatic thermal loop.
                byte[] one = new byte[4];
                one[0] = 1;
                _plugin.EcCommand(0, CMD_SET_FAN_TARGET_RPM, one, 0);
                _plugin.EcCommand(0, CMD_THERMAL_AUTO_FAN_CTRL, null, 0);
            }
        }

        #endregion
    }
}
