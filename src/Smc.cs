using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BootCampFan
{
    public class SmcException : Exception
    {
        public SmcException(string message) : base(message) { }
    }

    public struct SmcKeyInfo
    {
        public int Size;
        public string Type;
        public byte Attributes;
    }

    /// <summary>
    /// Talks to the Apple SMC through the signed "AppleSMC" kernel service (\\.\APPLESMC),
    /// which handles both the MMIO protocol (T2 Macs) and the legacy port protocol.
    /// The device accepts a single open handle at a time.
    /// </summary>
    public sealed class SmcDevice : IDisposable
    {
        const string ServiceName = "AppleSMC";
        const uint IoctlRead = 0x220000;     // in: key[4] size[1]          out: 32 bytes
        const uint IoctlWrite = 0x220004;    // in: key[4] size[1] data[n]  out: 1 byte
        const uint IoctlKeyAt = 0x220008;    // in: u32 index               out: key[4]
        const uint IoctlInfo = 0x22000C;     // in: key[4]                  out: size[1] type[4] attr[1]

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inLen, byte[] output, int outLen, out int returned, IntPtr overlapped);

        readonly SafeFileHandle handle;
        readonly object gate = new object();
        readonly Dictionary<string, SmcKeyInfo?> infoCache = new Dictionary<string, SmcKeyInfo?>();

        SmcDevice(SafeFileHandle h) { handle = h; }

        public static SmcDevice Open()
        {
            EnsureServiceRunning();
            int error = 0;
            // Another instance (or our watchdog) may hold the exclusive handle for a moment.
            for (int attempt = 0; attempt < 15; attempt++)
            {
                SafeFileHandle h = CreateFile(@"\\.\APPLESMC", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (!h.IsInvalid) return new SmcDevice(h);
                error = Marshal.GetLastWin32Error();
                h.Dispose();
                Thread.Sleep(200);
            }
            throw new SmcException("SMCを開けませんでした（" + new Win32Exception(error).Message +
                "）。Macs Fan Controlなど、他のファン制御アプリを終了してください。");
        }

        static void EnsureServiceRunning()
        {
            using (var sc = new ServiceController(ServiceName))
            {
                ServiceControllerStatus status;
                try { status = sc.Status; }
                catch (InvalidOperationException)
                {
                    throw new SmcException("SMCドライバ（AppleSMC）が見つかりません。Macs Fan Controlをインストールするとドライバも入ります。");
                }
                if (status == ServiceControllerStatus.Running) return;
                try
                {
                    if (status != ServiceControllerStatus.StartPending) sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                }
                catch (Exception e)
                {
                    string detail = e.InnerException != null ? e.InnerException.Message : e.Message;
                    throw new SmcException("SMCドライバを起動できませんでした: " + detail);
                }
            }
        }

        static byte[] KeyBytes(string key)
        {
            if (key.Length != 4) throw new ArgumentException("SMC key must be 4 characters: " + key);
            return Encoding.ASCII.GetBytes(key);
        }

        int Call(uint code, byte[] input, byte[] output)
        {
            int returned;
            lock (gate)
            {
                if (handle.IsClosed) return -1;
                return DeviceIoControl(handle, code, input, input.Length, output, output.Length, out returned, IntPtr.Zero) ? returned : -1;
            }
        }

        public SmcKeyInfo? GetInfo(string key)
        {
            lock (gate)
            {
                SmcKeyInfo? cached;
                if (infoCache.TryGetValue(key, out cached)) return cached;
                var o = new byte[6];
                SmcKeyInfo? result = null;
                if (Call(IoctlInfo, KeyBytes(key), o) >= 6 && o[0] >= 1 && o[0] <= 32)
                {
                    result = new SmcKeyInfo { Size = o[0], Type = Encoding.ASCII.GetString(o, 1, 4), Attributes = o[5] };
                    infoCache[key] = result; // failures are not cached: they may be transient
                }
                return result;
            }
        }

        public byte[] ReadRaw(string key)
        {
            SmcKeyInfo? info = GetInfo(key);
            if (info == null) return null;
            var i = new byte[5];
            KeyBytes(key).CopyTo(i, 0);
            i[4] = (byte)info.Value.Size;
            var o = new byte[32];
            if (Call(IoctlRead, i, o) < info.Value.Size) return null;
            var data = new byte[info.Value.Size];
            Array.Copy(o, data, data.Length);
            return data;
        }

        /// <summary>Returns NaN when the key is missing, unreadable, or not numeric.</summary>
        public double Read(string key)
        {
            byte[] d = ReadRaw(key);
            return d == null ? double.NaN : Decode(GetInfo(key).Value.Type, d);
        }

        public bool Write(string key, double value)
        {
            // Fan control is the only thing this app may ever change.
            bool allowed = key == "FS! " || (key[0] == 'F' && char.IsDigit(key[1]) && (key.EndsWith("Md") || key.EndsWith("Tg")));
            if (!allowed) throw new ArgumentException("Refusing to write SMC key " + key);
            SmcKeyInfo? info = GetInfo(key);
            if (info == null) return false;
            byte[] data = Encode(info.Value.Type, info.Value.Size, value);
            if (data == null) return false;
            var i = new byte[5 + data.Length];
            KeyBytes(key).CopyTo(i, 0);
            i[4] = (byte)data.Length;
            data.CopyTo(i, 5);
            return Call(IoctlWrite, i, new byte[1]) >= 0;
        }

        public string KeyAt(uint index)
        {
            var o = new byte[4];
            return Call(IoctlKeyAt, BitConverter.GetBytes(index), o) >= 4 ? Encoding.ASCII.GetString(o) : null;
        }

        static int HexDigit(char c)
        {
            return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
        }

        public static double Decode(string type, byte[] d)
        {
            if (type == "flt " && d.Length == 4) return BitConverter.ToSingle(d, 0); // native little-endian
            if ((type.StartsWith("ui") || type == "flag") && d.Length <= 4)
            {
                uint v = 0;
                foreach (byte b in d) v = v << 8 | b;
                return v;
            }
            if (d.Length == 2 && (type.StartsWith("fp") || type.StartsWith("sp")) && HexDigit(type[3]) >= 0)
            {
                int raw = d[0] << 8 | d[1];
                if (type[0] == 's') raw = (short)raw;
                return raw / (double)(1 << HexDigit(type[3]));
            }
            return double.NaN;
        }

        public static byte[] Encode(string type, int size, double value)
        {
            if (type == "flt " && size == 4) return BitConverter.GetBytes((float)value);
            uint raw;
            if (type.StartsWith("ui") && size <= 4) raw = (uint)Math.Round(value);
            else if (type.StartsWith("fp") && size == 2 && HexDigit(type[3]) >= 0) raw = (uint)Math.Round(value * (1 << HexDigit(type[3])));
            else return null;
            var d = new byte[size];
            for (int i = size - 1; i >= 0; i--) { d[i] = (byte)raw; raw >>= 8; }
            return d;
        }

        public void Dispose()
        {
            lock (gate) handle.Dispose();
        }
    }
}
