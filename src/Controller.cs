using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace BootCampFan
{
    public enum FanMode { Auto, Manual, Curve, Max }
    public enum TempSource { Hottest, Cpu, Gpu }

    public struct CurvePoint
    {
        public double Temp, Percent;
        public CurvePoint(double t, double p) { Temp = t; Percent = p; }
    }

    public class FanState
    {
        public int Index;
        public double Rpm, Min, Max, Target;
    }

    public class SensorState
    {
        public string Key, Name;
        public double Value;
    }

    public class Snapshot
    {
        public bool Connected;
        public string Message = "";
        public bool Warning;
        public double Cpu = double.NaN, Gpu = double.NaN, ControlTemp = double.NaN;
        public List<FanState> Fans = new List<FanState>();
        public List<SensorState> Sensors = new List<SensorState>();
    }

    public class Settings
    {
        public FanMode Mode = FanMode.Auto;
        public TempSource Source = TempSource.Hottest;
        public double[] Manual = { 50, 50 };
        public CurvePoint[] Curve = Preset("standard");

        static string FilePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"); } }

        public static CurvePoint[] Preset(string name)
        {
            switch (name)
            {
                case "quiet": return Parse("50:0,65:10,75:30,85:60,92:100");
                case "cool": return Parse("40:20,50:40,60:60,70:80,80:100");
                default: return Parse("45:0,60:20,70:40,80:70,90:100");
            }
        }

        static CurvePoint[] Parse(string s)
        {
            return s.Split(',').Select(p => p.Split(':')).Select(p => new CurvePoint(
                double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture))).ToArray();
        }

        static bool IsValid(CurvePoint[] c)
        {
            if (c.Length != 5) return false;
            for (int i = 0; i < c.Length; i++)
            {
                if (!(c[i].Temp >= 30 && c[i].Temp <= 100 && c[i].Percent >= 0 && c[i].Percent <= 100)) return false;
                if (i > 0 && (c[i].Temp <= c[i - 1].Temp || c[i].Percent < c[i - 1].Percent)) return false;
            }
            return true;
        }

        public static double Evaluate(CurvePoint[] c, double t)
        {
            if (t <= c[0].Temp) return c[0].Percent;
            for (int i = 1; i < c.Length; i++)
                if (t <= c[i].Temp)
                    return c[i - 1].Percent + (c[i].Percent - c[i - 1].Percent) * (t - c[i - 1].Temp) / (c[i].Temp - c[i - 1].Temp);
            return c[c.Length - 1].Percent;
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                    if (k == "mode") Enum.TryParse(v, out s.Mode);
                    else if (k == "source") Enum.TryParse(v, out s.Source);
                    else if (k == "manual")
                    {
                        double[] m = v.Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                        if (m.Length == 2 && m.All(x => x >= 0 && x <= 100)) s.Manual = m;
                    }
                    else if (k == "curve")
                    {
                        CurvePoint[] c = Parse(v);
                        if (IsValid(c)) s.Curve = c;
                    }
                }
            }
            catch (IOException) { }          // first run
            catch (UnauthorizedAccessException) { }
            catch (FormatException) { }      // damaged file: keep the defaults
            catch (IndexOutOfRangeException) { }
            if (!Enum.IsDefined(typeof(FanMode), s.Mode)) s.Mode = FanMode.Auto;
            if (!Enum.IsDefined(typeof(TempSource), s.Source)) s.Source = TempSource.Hottest;
            return s;
        }

        public void Save()
        {
            var ci = CultureInfo.InvariantCulture;
            try
            {
                File.WriteAllLines(FilePath, new[] {
                    "mode=" + Mode,
                    "source=" + Source,
                    "manual=" + string.Join(",", Manual.Select(x => x.ToString("0.#", ci))),
                    "curve=" + string.Join(",", Curve.Select(p => p.Temp.ToString("0.#", ci) + ":" + p.Percent.ToString("0.#", ci)))
                });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public Settings Clone()
        {
            return new Settings { Mode = Mode, Source = Source, Manual = (double[])Manual.Clone(), Curve = (CurvePoint[])Curve.Clone() };
        }
    }

    /// <summary>Background control loop. Every path out of it hands the fans back to the SMC.</summary>
    public class Controller
    {
        // Intel Macs touch 100 degrees in short bursts under Apple's own control, so only sustained heat counts.
        const double OverheatOn = 97, OverheatOff = 88;
        const int OverheatHoldMs = 10000;
        const int MaxBadTicks = 4;
        const int RetryAfterMs = 30000;

        const string RefusedMessage = "SMCがファン制御を受け付けないため、自動制御に戻しています";

        static readonly Dictionary<string, string> Names = new Dictionary<string, string> {
            {"TCMX","CPU 最高コア"},{"TCXC","CPU PECI"},{"TC0E","CPU ダイ E"},{"TC0F","CPU ダイ F"},{"TC0P","CPU 近接"},
            {"TCSA","CPU システムエージェント"},{"TCGC","CPU 内蔵GPU"},{"TPCD","チップセット"},
            {"TG0P","GPU 近接 1"},{"TG1P","GPU 近接 2"},{"TGDD","GPU ダイ"},{"TM0P","メモリ"},{"Tm0P","ロジックボード"},
            {"Th1H","ヒートシンク 1"},{"Th2H","ヒートシンク 2"},{"TB0T","バッテリー"},{"TB1T","バッテリー 1"},{"TB2T","バッテリー 2"},
            {"TW0P","Wi-Fi"},{"TaLC","吸気 左"},{"TaRC","吸気 右"},{"Ts0P","パームレスト 1"},{"Ts1P","パームレスト 2"},{"Ts0S","本体表面"},
            {"TH0X","SSD"},{"TTLD","Thunderbolt 左"},{"TTRD","Thunderbolt 右"},{"TA0V","外気"}
        };

        readonly object sync = new object();       // guards settings / paused
        readonly object controlLock = new object(); // guards SMC control state
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        volatile bool stopping;
        bool paused;
        Settings settings;

        SmcDevice smc;
        int fanCount;
        List<string> sensorKeys;
        bool engaged;      // true while any fan may be in forced mode
        bool overheated;
        readonly System.Diagnostics.Stopwatch hotFor = new System.Diagnostics.Stopwatch();
        double filtered = double.NaN;
        int badTemps, badWrites;
        readonly System.Diagnostics.Stopwatch sinceRefused = new System.Diagnostics.Stopwatch();

        public event Action<Snapshot> Updated;

        public Controller(Settings s)
        {
            settings = s.Clone();
            thread = new Thread(Loop) { IsBackground = true, Name = "FanControl" };
        }

        public void Start() { thread.Start(); }

        public void Apply(Settings s)
        {
            lock (sync) settings = s.Clone();
            wake.Set();
        }

        /// <summary>Sleep: release the fans now and stay released until resumed.</summary>
        public void Pause()
        {
            lock (sync) paused = true;
            lock (controlLock) Release();
        }

        public void Resume()
        {
            lock (sync) paused = false;
            wake.Set();
        }

        public void Stop()
        {
            stopping = true;
            wake.Set();
            if (thread.IsAlive) thread.Join(5000);
            lock (controlLock)
            {
                Release();
                if (smc != null) smc.Dispose();
                smc = null;
            }
        }

        void Loop()
        {
            while (!stopping)
            {
                Snapshot snap;
                int delay = 1000;
                try
                {
                    lock (controlLock)
                    {
                        // Stop() may have released the fans while we waited for the lock.
                        if (stopping) return;
                        if (smc == null) Connect();
                        if (stopping) return;
                        snap = Tick();
                    }
                }
                catch (Exception e)
                {
                    // Never let the loop die while the fans are forced.
                    lock (controlLock)
                    {
                        try { Release(); } catch (Exception) { }
                        if (smc != null) smc.Dispose();
                        smc = null;
                    }
                    snap = new Snapshot { Message = e.Message, Warning = true };
                    delay = 4000;
                }
                Action<Snapshot> handler = Updated;
                if (handler != null && !stopping) handler(snap);
                if (!stopping) wake.WaitOne(delay);
            }
        }

        void Connect()
        {
            smc = SmcDevice.Open();
            double n = smc.Read("FNum");
            if (double.IsNaN(n) || n < 1) throw new SmcException("SMCからファン情報を読み取れませんでした。");
            fanCount = (int)Math.Min(n, 10);

            var keys = new List<string>();
            uint count = (uint)Math.Max(0, Nz(smc.Read("#KEY")));
            for (uint i = 0; i < count && !stopping; i++)
            {
                string k = smc.KeyAt(i);
                if (k != null && k[0] == 'T' && IsTemp(smc.Read(k))) keys.Add(k);
            }
            sensorKeys = keys;
            filtered = double.NaN;
            badTemps = badWrites = 0;
            sinceRefused.Reset();
            overheated = false;
            engaged = true;   // a previous run may have crashed in forced mode
        }

        static double Nz(double v) { return double.IsNaN(v) ? 0 : v; }
        static bool IsTemp(double v) { return v > 5 && v < 130; }

        static bool IsCpu(string k)
        {
            return k == "TCMX" || k == "TCXC" || k == "TC0P" || k == "TC0E" || k == "TC0F" ||
                (k.StartsWith("TC") && char.IsDigit(k[2]) && k[3] == 'C');
        }

        static string NameOf(string k)
        {
            string name;
            if (Names.TryGetValue(k, out name)) return name;
            if (k.StartsWith("TC") && char.IsDigit(k[2]) && k[3] == 'C') return "CPU コア " + k[2];
            if (k.StartsWith("TG")) return "GPU (" + k + ")";
            return k;
        }

        static double Hottest(IEnumerable<SensorState> s)
        {
            return s.Select(x => x.Value).DefaultIfEmpty(double.NaN).Max();
        }

        Snapshot Tick()
        {
            Settings cfg; bool isPaused;
            lock (sync) { cfg = settings; isPaused = paused; }

            var snap = new Snapshot { Connected = true };
            foreach (string k in sensorKeys)
            {
                double v = smc.Read(k);
                if (IsTemp(v)) snap.Sensors.Add(new SensorState { Key = k, Name = NameOf(k), Value = v });
            }
            snap.Cpu = Hottest(snap.Sensors.Where(s => IsCpu(s.Key)));
            snap.Gpu = Hottest(snap.Sensors.Where(s => s.Key.StartsWith("TG")));
            for (int i = 0; i < fanCount; i++)
                snap.Fans.Add(new FanState {
                    Index = i, Rpm = Nz(smc.Read("F" + i + "Ac")), Min = Nz(smc.Read("F" + i + "Mn")),
                    Max = Nz(smc.Read("F" + i + "Mx")), Target = Nz(smc.Read("F" + i + "Tg"))
                });

            if (isPaused || cfg.Mode == FanMode.Auto)
            {
                overheated = false;
                hotFor.Reset();
                sinceRefused.Reset();
                badTemps = badWrites = 0;
                filtered = double.NaN;
                snap.ControlTemp = Pick(cfg.Source, snap);
                snap.Message = Release() ? "Macの標準制御（SMC）に任せています" : "自動制御へ戻せませんでした。再試行しています。";
                snap.Warning = engaged;
                return snap;
            }

            double hottest = Pick(TempSource.Hottest, snap);
            double source = Pick(cfg.Source, snap);
            if (double.IsNaN(snap.Cpu) || double.IsNaN(source)) badTemps++; else badTemps = 0;
            if (badTemps >= MaxBadTicks)
            {
                Release();
                snap.Message = "温度を読み取れないため、自動制御に戻しています";
                snap.Warning = true;
                return snap;
            }
            if (!double.IsNaN(source))
                filtered = double.IsNaN(filtered) ? source : filtered + (source > filtered ? 0.4 : 0.1) * (source - filtered);
            snap.ControlTemp = filtered;

            if (hottest >= OverheatOn) hotFor.Start(); else hotFor.Reset();
            if (hotFor.ElapsedMilliseconds >= OverheatHoldMs) overheated = true;
            else if (hottest < OverheatOff) overheated = false;

            // After giving up, leave the fans alone for a while instead of toggling them every second.
            if (sinceRefused.IsRunning && sinceRefused.ElapsedMilliseconds < RetryAfterMs)
            {
                Release();
                snap.Message = RefusedMessage;
                snap.Warning = true;
                return snap;
            }
            sinceRefused.Reset();

            bool ok = true;
            foreach (FanState f in snap.Fans)
            {
                if (f.Max < 1000 || f.Min <= 0 || f.Max <= f.Min) { ok = false; continue; }
                double pct = 100;
                if (!overheated && cfg.Mode == FanMode.Manual) pct = cfg.Manual[Math.Min(f.Index, cfg.Manual.Length - 1)];
                else if (!overheated && cfg.Mode == FanMode.Curve) pct = double.IsNaN(filtered) ? 100 : Settings.Evaluate(cfg.Curve, filtered);
                double rpm = Math.Round(f.Min + (f.Max - f.Min) * Math.Max(0, Math.Min(100, pct)) / 100);
                ok &= Force(f, rpm);
            }
            badWrites = ok ? 0 : badWrites + 1;
            if (badWrites >= MaxBadTicks)
            {
                Release();
                badWrites = 0;
                sinceRefused.Restart();
                snap.Message = RefusedMessage;
                snap.Warning = true;
            }
            else if (overheated && cfg.Mode != FanMode.Max)
            {
                snap.Message = "高温保護: " + OverheatOn + "℃以上が続いたため最大回転中（" + OverheatOff + "℃未満で解除）";
                snap.Warning = true;
            }
            else
                snap.Message = cfg.Mode == FanMode.Max ? "最大回転で動作中" : cfg.Mode == FanMode.Manual ? "手動設定で動作中" : "温度カーブで制御中";
            return snap;
        }

        static double Pick(TempSource s, Snapshot n)
        {
            if (s == TempSource.Cpu) return n.Cpu;
            if (s == TempSource.Gpu) return n.Gpu;
            return double.IsNaN(n.Gpu) ? n.Cpu : double.IsNaN(n.Cpu) ? n.Gpu : Math.Max(n.Cpu, n.Gpu);
        }

        // The SMC takes about 60 ms to reflect a write, so an immediate read-back returns the old value.
        bool WriteAndConfirm(string key, double value)
        {
            if (!smc.Write(key, value)) return false;
            for (int waited = 0; waited < 400; waited += 10)
            {
                Thread.Sleep(10);
                if (Math.Abs(smc.Read(key) - value) < 1) return true;
            }
            return false;
        }

        // T2-era SMCs have a per-fan mode key; older ones share the "FS! " bitmask.
        bool SetForced(int fan, bool on)
        {
            string md = "F" + fan + "Md";
            double want = on ? 1 : 0;
            if (smc.GetInfo(md) != null)
            {
                if (smc.Read(md) == want) return true;
                return WriteAndConfirm(md, want);
            }
            double raw = smc.Read("FS! ");
            if (double.IsNaN(raw)) return false;
            int mask = (int)raw, wanted = on ? mask | 1 << fan : mask & ~(1 << fan);
            if (mask == wanted) return true;
            return WriteAndConfirm("FS! ", wanted);
        }

        bool Force(FanState f, double rpm)
        {
            engaged = true;
            string tg = "F" + f.Index + "Tg";
            if (!SetForced(f.Index, true)) return false;
            bool ok = Math.Abs(smc.Read(tg) - rpm) < 1 || WriteAndConfirm(tg, rpm);
            f.Target = Nz(smc.Read(tg));
            return ok;
        }

        bool Release()
        {
            if (!engaged) return true;
            if (smc == null) return false;
            engaged = !ReleaseAll(smc, fanCount);
            return !engaged;
        }

        bool ReleaseAll(SmcDevice device, int fans)
        {
            bool ok = true;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ok = true;
                for (int i = 0; i < fans; i++) ok &= SetForced(i, false);
                if (ok) break;
                Thread.Sleep(30);
            }
            return ok;
        }

        /// <summary>Used by the watchdog process after the main process has gone away.</summary>
        public static void RestoreAutomatic()
        {
            using (SmcDevice device = SmcDevice.Open())
            {
                double fans = double.NaN;
                for (int attempt = 0; attempt < 10 && double.IsNaN(fans); attempt++)
                {
                    if (attempt > 0) Thread.Sleep(100);
                    fans = device.Read("FNum");
                }
                if (double.IsNaN(fans)) throw new SmcException("SMCからファン情報を読み取れませんでした。");
                new Controller(new Settings()) { smc = device }.ReleaseAll(device, (int)Math.Min(10, fans));
            }
        }
    }
}
