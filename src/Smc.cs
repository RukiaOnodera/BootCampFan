using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
    /// Talks to the SMC of T2 Macs through the PawnIO driver (https://pawnio.eu) and its signed
    /// AppleT2Smc module, using only PawnIO's device I/O control interface.
    /// </summary>
    public sealed class SmcDevice : IDisposable
    {
        const string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";
        const string ModuleFile = "AppleT2Smc.bin";
        const string MutexName = @"Global\AppleSmcAccess"; // also used by RPMac, the other user of this module

        // CTL_CODE(41394, function, METHOD_BUFFERED, FILE_ANY_ACCESS), see pawnio_um.h
        const uint IoctlLoadBinary = 41394u << 16 | 0x821 << 2;
        const uint IoctlExecute = 41394u << 16 | 0x841 << 2;
        const int FunctionNameSize = 32, CellSize = 8;

        // Commands of ioctl_smc_read, see third_party/PawnIO.Modules/AppleT2Smc.p
        const byte CmdRead = 0x10, CmdKeyAt = 0x12, CmdInfo = 0x13;
        const int MaxData = 32;

        const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorNotSupported = 50;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inLen, byte[] output, int outLen, out int returned, IntPtr overlapped);

        readonly SafeFileHandle handle;
        readonly Mutex busy;
        readonly object gate = new object();
        readonly Dictionary<string, SmcKeyInfo?> infoCache = new Dictionary<string, SmcKeyInfo?>();

        SmcDevice(SafeFileHandle h)
        {
            handle = h;
            busy = new Mutex(false, MutexName);
        }

        public static SmcDevice Open() { return Open(AppDomain.CurrentDomain.BaseDirectory); }

        public static SmcDevice Open(string moduleDirectory)
        {
            // Two controllers would keep overwriting each other's fan speeds.
            Process[] others = Process.GetProcessesByName("MacsFanControl");
            foreach (Process p in others) p.Dispose();
            if (others.Length > 0) throw new SmcException("Macs Fan Controlが動作中です。終了すると制御を始めます。");

            byte[] module;
            try { module = File.ReadAllBytes(Path.Combine(moduleDirectory, ModuleFile)); }
            catch (IOException) { throw new SmcException(ModuleFile + " が見つかりません。アプリを入れ直してください。"); }

            SafeFileHandle h = CreateFile(DevicePath, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                h.Dispose();
                if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                    throw new SmcException("PawnIOドライバが見つかりません。https://pawnio.eu からインストールしてください。");
                if (error == ErrorAccessDenied)
                    throw new SmcException("PawnIOドライバを開く権限がありません。管理者として実行してください。");
                throw new SmcException("PawnIOドライバを開けませんでした: " + new Win32Exception(error).Message);
            }
            var device = new SmcDevice(h);
            int returned = 0, loadError = 0;
            // Loading already talks to the SMC, so it needs the same protection as any other access.
            bool loaded = device.Exclusive(() =>
            {
                bool ok = DeviceIoControl(h, IoctlLoadBinary, module, module.Length, null, 0, out returned, IntPtr.Zero);
                if (!ok) loadError = Marshal.GetLastWin32Error();
                return ok;
            });
            if (loaded) return device;
            device.Dispose();
            throw new SmcException(loadError == ErrorNotSupported
                ? "このMacには対応していません。T2チップ搭載のIntel Macが必要です。"
                : loadError == 0 ? "SMCがほかのアプリに使われています。"
                : "SMCモジュールを読み込めませんでした: " + new Win32Exception(loadError).Message);
        }

        bool Exclusive(Func<bool> action)
        {
            lock (gate)
            {
                bool held;
                try { held = busy.WaitOne(1000); }
                catch (AbandonedMutexException) { held = true; } // the previous owner died; the SMC itself is fine
                if (!held) return false;
                try { return action(); }
                finally { busy.ReleaseMutex(); }
            }
        }

        /// <summary>Runs a module function. PawnIO passes every value as a 64-bit cell.</summary>
        long[] Execute(string function, long[] input, int outputCells)
        {
            var i = new byte[FunctionNameSize + input.Length * CellSize];
            Encoding.ASCII.GetBytes(function, 0, function.Length, i, 0);
            Buffer.BlockCopy(input, 0, i, FunctionNameSize, input.Length * CellSize);
            var o = new byte[outputCells * CellSize];
            int returned = 0;
            if (!Exclusive(() => !handle.IsClosed && DeviceIoControl(handle, IoctlExecute, i, i.Length, o, o.Length, out returned, IntPtr.Zero))) return null;
            if (returned < o.Length) return null;
            var cells = new long[outputCells];
            Buffer.BlockCopy(o, 0, cells, 0, o.Length);
            return cells;
        }

        byte[] Query(byte command, uint key, int length)
        {
            long[] cells = Execute("ioctl_smc_read", new long[] { command, key, length }, MaxData);
            if (cells == null) return null;
            var data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)cells[i];
            return data;
        }

        static uint Pack(string key)
        {
            if (key.Length != 4) throw new ArgumentException("SMC key must be 4 characters: " + key);
            return BitConverter.ToUInt32(Encoding.ASCII.GetBytes(key), 0);
        }

        public SmcKeyInfo? GetInfo(string key)
        {
            lock (gate)
            {
                SmcKeyInfo? cached;
                if (infoCache.TryGetValue(key, out cached)) return cached;
                byte[] d = Query(CmdInfo, Pack(key), 6); // size, type[4], attributes
                if (d == null || d[0] < 1 || d[0] > MaxData) return null; // not cached: the failure may be transient
                SmcKeyInfo? result = new SmcKeyInfo { Size = d[0], Type = Encoding.ASCII.GetString(d, 1, 4), Attributes = d[5] };
                infoCache[key] = result;
                return result;
            }
        }

        public byte[] ReadRaw(string key)
        {
            SmcKeyInfo? info = GetInfo(key);
            return info == null ? null : Query(CmdRead, Pack(key), info.Value.Size);
        }

        /// <summary>Returns NaN when the key is missing, unreadable, or not numeric.</summary>
        public double Read(string key)
        {
            byte[] d = ReadRaw(key);
            return d == null ? double.NaN : Decode(GetInfo(key).Value.Type, d);
        }

        public bool Write(string key, double value)
        {
            // Fan control is the only thing this app may ever change. The module enforces the same rule.
            bool allowed = key == "FS! " || (key[0] == 'F' && char.IsDigit(key[1]) && (key.EndsWith("Md") || key.EndsWith("Tg")));
            if (!allowed) throw new ArgumentException("Refusing to write SMC key " + key);
            SmcKeyInfo? info = GetInfo(key);
            if (info == null) return false;
            byte[] data = Encode(info.Value.Type, info.Value.Size, value);
            if (data == null) return false;
            var cells = new long[2 + MaxData];
            cells[0] = Pack(key);
            cells[1] = data.Length;
            for (int i = 0; i < data.Length; i++) cells[2 + i] = data[i];
            return Execute("ioctl_smc_write", cells, 0) != null;
        }

        public string KeyAt(uint index)
        {
            byte[] big = BitConverter.GetBytes(index);
            Array.Reverse(big); // the SMC expects the index big-endian
            byte[] d = Query(CmdKeyAt, BitConverter.ToUInt32(big, 0), 4);
            return d == null ? null : Encoding.ASCII.GetString(d);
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
            lock (gate)
            {
                handle.Dispose();
                busy.Dispose();
            }
        }
    }
}
