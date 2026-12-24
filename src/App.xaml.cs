using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;

namespace BootCampFan
{
    static class Program
    {
        const string InstanceName = @"Local\BootCampFan.Instance", ShowName = @"Local\BootCampFan.Show", QuitName = @"Local\BootCampFan.Quit";

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--watchdog") return Watchdog(int.Parse(args[1]));

            if (args.Contains("--exit")) return RequestExit();

            using var mutex = new Mutex(true, InstanceName, out bool first);
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName);
            if (!first) { show.Set(); return 0; }

            Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--watchdog " + Environment.ProcessId) { UseShellExecute = false }).Dispose();
            WinRT.ComWrappersSupport.InitializeComWrappers();
            App app = null;
            try
            {
                Application.Start(_ =>
                {
                    var queue = DispatcherQueue.GetForCurrentThread();
                    SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(queue));
                    app = new App(args.Contains("--tray"));
                    ThreadPool.RegisterWaitForSingleObject(show, delegate { queue.TryEnqueue(app.ShowWindow); }, null, -1, false);
                    ThreadPool.RegisterWaitForSingleObject(quit, delegate { queue.TryEnqueue(app.Quit); }, null, -1, true);
                });
            }
            finally { app?.ReleaseFans(); }
            return 0;
        }

        // For the installer: quit a running copy cleanly, so the fans are released and no file stays locked.
        static int RequestExit()
        {
            if (!EventWaitHandle.TryOpenExisting(QuitName, out EventWaitHandle quit)) return 0;
            using (quit) quit.Set();
            for (int i = 0; i < 150; i++)
            {
                Process[] running = Process.GetProcessesByName("BootCampFan");
                foreach (Process p in running) p.Dispose();
                if (running.Length <= 1) return 0; // only this process is left
                Thread.Sleep(100);
            }
            return 1;
        }

        // If the main process is killed, forced fan speeds would otherwise persist in the SMC.
        static int Watchdog(int pid)
        {
            try { using Process p = Process.GetProcessById(pid); p.WaitForExit(); }
            catch (ArgumentException) { } // already gone
            if (Mutex.TryOpenExisting(InstanceName, out Mutex other)) { other.Dispose(); return 0; } // a new copy has taken over
            try { Controller.RestoreAutomatic(); return 0; }
            catch (SmcException) { return 1; }
        }
    }

    public partial class App : Application
    {
        readonly bool startHidden;
        readonly Settings settings = Settings.Load();
        readonly Controller controller;
        MainWindow window;
        TrayIcon tray;
        int released;

        public App(bool startHidden)
        {
            this.startHidden = startHidden;
            InitializeComponent();
            DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
            controller = new Controller(settings);
            UnhandledException += delegate { ReleaseFans(); };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            window = new MainWindow(settings, controller);
            tray = new TrayIcon(ShowWindow, window.SelectMode, Quit);
            window.ModeChanged += tray.SetMode;
            window.HiddenToTray += tray.NotifyHidden;
            tray.SetMode(settings.Mode);

            controller.Updated += snap => window.DispatcherQueue.TryEnqueue(() =>
            {
                if (released != 0) return;
                window.Render(snap);
                tray.Render(snap);
            });
            SubscribeSystemEvents();
            controller.Start();
            if (!startHidden) ShowWindow();
        }

        void SubscribeSystemEvents()
        {
            SystemEvents.PowerModeChanged += (s, e) =>
            {
                if (e.Mode == PowerModes.Suspend) controller.Pause();
                else if (e.Mode == PowerModes.Resume) controller.Resume();
            };
            // Another app may still cancel the shutdown, so only pause here and carry on if we survive.
            SystemEvents.SessionEnding += async delegate
            {
                controller.Pause();
                await Task.Delay(TimeSpan.FromSeconds(30));
                if (released == 0) controller.Resume();
            };
            SystemEvents.SessionEnded += delegate { ReleaseFans(); };
        }

        public void ShowWindow() { window?.BringToFront(); }

        public void ReleaseFans()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            controller.Stop();
            settings.Save();
        }

        public void Quit()
        {
            ReleaseFans();
            tray.Dispose();
            Exit();
        }
    }

    static class AutoStart
    {
        const string TaskName = "BootCampFan";

        static int Schtasks(string arguments)
        {
            using Process p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true });
            p.WaitForExit();
            return p.ExitCode;
        }

        public static bool IsEnabled() { return Schtasks("/Query /TN " + TaskName) == 0; }

        public static bool Set(bool on)
        {
            if (!on) return Schtasks("/Delete /F /TN " + TaskName) == 0;
            // XML rather than /SC ONLOGON: the defaults would stop the app whenever the Mac runs on battery.
            string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().Name);
            string exe = SecurityElement.Escape(Environment.ProcessPath);
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<Triggers><LogonTrigger><UserId>" + user + "</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + exe + "</Command><Arguments>--tray</Arguments></Exec></Actions></Task>";
            // Next to the exe rather than in %TEMP%, so it is as protected as the exe itself.
            string file = Path.Combine(AppContext.BaseDirectory, "autostart.xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                return Schtasks("/Create /F /TN " + TaskName + " /XML \"" + file + "\"") == 0;
            }
            finally { File.Delete(file); }
        }
    }
}
