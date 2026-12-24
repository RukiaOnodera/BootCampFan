using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;

namespace BootCampFan
{
    public class SensorRow : INotifyPropertyChanged
    {
        static readonly PropertyChangedEventArgs All = new PropertyChangedEventArgs(null);
        public string Key { get; set; }
        public string Name { get; set; }
        public string KeyTip { get { return "SMCキー " + Key; } }
        public string Text { get; private set; }
        public Brush Brush { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;

        public void Set(double value)
        {
            Text = MainWindow.Deg(value);
            Brush = MainWindow.TempBrush(value);
            PropertyChanged?.Invoke(this, All);
        }
    }

    public sealed partial class MainWindow : Window
    {
        const double MinT = 30, MaxT = 100, PadL = 48, PadR = 22, PadT = 12, PadB = 28;

        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);

        readonly Settings settings;
        readonly Controller controller;
        readonly DispatcherTimer saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        readonly Dictionary<string, SensorRow> rows = new Dictionary<string, SensorRow>();
        readonly ObservableCollection<SensorRow> sensors = new ObservableCollection<SensorRow>();
        Snapshot last = new Snapshot();
        bool loading = true;
        int dragging = -1;

        public event Action<FanMode> ModeChanged;
        public event Action HiddenToTray;

        public static string Deg(double t) { return double.IsNaN(t) ? "–" : t.ToString("0") + "℃"; }
        static Brush Theme(string key) { return (Brush)Application.Current.Resources[key]; }
        public static Brush TempBrush(double t)
        {
            return Theme(t >= 90 ? "SystemFillColorCriticalBrush" : t >= 75 ? "SystemFillColorCautionBrush" : "TextFillColorPrimaryBrush");
        }

        public MainWindow(Settings settings, Controller controller)
        {
            this.settings = settings;
            this.controller = controller;
            InitializeComponent();
            ExtendsContentIntoTitleBar = true;
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico"));
            SetTitleBar(AppTitleBar);
            MatchCaptionButtons();
            ((FrameworkElement)Content).ActualThemeChanged += delegate { MatchCaptionButtons(); };

            double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
            AppWindow.Resize(new SizeInt32((int)(980 * scale), (int)(740 * scale)));
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                p.PreferredMinimumWidth = (int)(860 * scale);
                p.PreferredMinimumHeight = (int)(640 * scale);
            }
            AppWindow.Closing += (s, e) =>
            {
                e.Cancel = true;
                AppWindow.Hide();
                HiddenToTray?.Invoke();
            };

            SensorList.ItemsSource = sensors;
            Manual0.Value = settings.Manual[0];
            Manual1.Value = settings.Manual[1];
            LinkFans.IsChecked = settings.Manual[0] == settings.Manual[1];
            SourceBox.SelectedIndex = (int)settings.Source;
            saveTimer.Tick += delegate { saveTimer.Stop(); settings.Save(); };
            SelectMode(settings.Mode);
            loading = false;
            ShowMode();
            UpdateManualLabels();
            _ = LoadAutoStart();
        }

        // The minimize/maximize/close glyphs do not follow the app theme by themselves.
        void MatchCaptionButtons()
        {
            bool dark = ((FrameworkElement)Content).ActualTheme == ElementTheme.Dark;
            AppWindow.TitleBar.PreferredTheme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        }

        public void BringToFront()
        {
            AppWindow.Show();
            if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized) p.Restore();
            Activate();
            SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        }

        void Changed()
        {
            if (loading) return;
            controller.Apply(settings);
            saveTimer.Stop();
            saveTimer.Start();
        }

        // ---- modes ----

        SelectorBarItem ItemFor(FanMode m)
        {
            return m == FanMode.Manual ? ModeManual : m == FanMode.Curve ? ModeCurve : m == FanMode.Max ? ModeMax : ModeAuto;
        }

        public void SelectMode(FanMode m) { Modes.SelectedItem = ItemFor(m); }

        void Modes_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs e)
        {
            if (loading || sender.SelectedItem == null) return;
            foreach (FanMode m in Enum.GetValues<FanMode>()) if (ItemFor(m) == sender.SelectedItem) settings.Mode = m;
            ShowMode();
            Changed();
            ModeChanged?.Invoke(settings.Mode);
        }

        void ShowMode()
        {
            FanMode m = settings.Mode;
            ManualPanel.Visibility = m == FanMode.Manual ? Visibility.Visible : Visibility.Collapsed;
            CurvePanel.Visibility = m == FanMode.Curve ? Visibility.Visible : Visibility.Collapsed;
            InfoPanel.Visibility = m == FanMode.Auto || m == FanMode.Max ? Visibility.Visible : Visibility.Collapsed;
            InfoPanel.Text = m == FanMode.Auto
                ? "Mac本体のSMCが回転数を決めます。このアプリは温度と回転数を表示するだけです。"
                : "すべてのファンを最大回転で固定します。";
            if (m == FanMode.Curve) DrawCurve();
        }

        // ---- manual ----

        void Manual_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (loading) return;
            int n = ReferenceEquals(sender, Manual0) ? 0 : 1;
            settings.Manual[n] = Math.Round(e.NewValue);
            Slider other = n == 0 ? Manual1 : Manual0;
            if (LinkFans.IsChecked == true && other.Value != e.NewValue) other.Value = e.NewValue;
            UpdateManualLabels();
            Changed();
        }

        void LinkFans_Click(object sender, RoutedEventArgs e)
        {
            if (LinkFans.IsChecked == true) Manual1.Value = Manual0.Value;
        }

        string ManualLabel(int i)
        {
            string t = settings.Manual[i].ToString("0") + "%";
            if (i >= last.Fans.Count) return t;
            FanState f = last.Fans[i];
            return t + "　" + (f.Min + (f.Max - f.Min) * settings.Manual[i] / 100).ToString("N0") + " rpm";
        }

        void UpdateManualLabels()
        {
            Manual0Value.Text = ManualLabel(0);
            Manual1Value.Text = ManualLabel(1);
        }

        // ---- live values ----

        public void Render(Snapshot s)
        {
            last = s;
            Status.Message = s.Message;
            Status.Severity = s.Warning ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            CpuText.Text = Deg(s.Cpu); CpuText.Foreground = TempBrush(s.Cpu);
            GpuText.Text = Deg(s.Gpu); GpuText.Foreground = TempBrush(s.Gpu);
            RenderFan(s, 0, Fan0Text, Fan0Range);
            RenderFan(s, 1, Fan1Text, Fan1Range);
            if (s.Connected) Fan1Card.Visibility = Manual1Panel.Visibility = s.Fans.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            UpdateManualLabels();

            foreach (SensorState x in s.Sensors)
            {
                if (!rows.TryGetValue(x.Key, out SensorRow row))
                {
                    rows[x.Key] = row = new SensorRow { Key = x.Key, Name = x.Name };
                    row.Set(x.Value);
                    sensors.Add(row);
                }
                else row.Set(x.Value);
            }
            var live = s.Sensors.Select(x => x.Key).ToHashSet();
            foreach (var kv in rows) if (!live.Contains(kv.Key)) kv.Value.Set(double.NaN);
            if (settings.Mode == FanMode.Curve && dragging < 0) DrawCurve();
        }

        static void RenderFan(Snapshot s, int i, TextBlock rpm, TextBlock range)
        {
            bool has = i < s.Fans.Count;
            rpm.Text = has ? s.Fans[i].Rpm.ToString("N0") : "–";
            range.Text = has ? s.Fans[i].Min.ToString("N0") + "–" + s.Fans[i].Max.ToString("N0") + " rpm" : "";
        }

        // ---- auto start ----

        async Task LoadAutoStart()
        {
            bool on = await Task.Run(AutoStart.IsEnabled);
            AutoStartSwitch.IsOn = on;
            AutoStartSwitch.IsEnabled = true;
            AutoStartSwitch.Toggled += AutoStart_Toggled;
        }

        async void AutoStart_Toggled(object sender, RoutedEventArgs e)
        {
            bool want = AutoStartSwitch.IsOn;
            AutoStartSwitch.IsEnabled = false;
            bool ok = await Task.Run(() => AutoStart.Set(want));
            if (!ok)
            {
                AutoStartSwitch.Toggled -= AutoStart_Toggled;
                AutoStartSwitch.IsOn = !want;
                AutoStartSwitch.Toggled += AutoStart_Toggled;
                await new ContentDialog
                {
                    XamlRoot = Content.XamlRoot, Title = "自動起動の設定を変更できませんでした",
                    Content = "タスクスケジューラへの登録に失敗しました。", CloseButtonText = "閉じる"
                }.ShowAsync();
            }
            AutoStartSwitch.IsEnabled = true;
        }

        // ---- curve editor ----

        void Source_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (loading || SourceBox.SelectedIndex < 0) return;
            settings.Source = (TempSource)SourceBox.SelectedIndex;
            Changed();
        }

        void Preset_Click(object sender, RoutedEventArgs e)
        {
            settings.Curve = Settings.Preset((string)((Button)sender).Tag);
            Changed();
            DrawCurve();
        }

        void Curve_SizeChanged(object sender, SizeChangedEventArgs e) { DrawCurve(); }

        Point ToScreen(double temp, double pct)
        {
            return new Point(PadL + (temp - MinT) / (MaxT - MinT) * (CurveCanvas.ActualWidth - PadL - PadR),
                             PadT + (1 - pct / 100) * (CurveCanvas.ActualHeight - PadT - PadB));
        }

        void AddLabel(string text, double x, double y, double width, TextAlignment align)
        {
            var t = new TextBlock { Text = text, Foreground = Theme("TextFillColorSecondaryBrush"), FontSize = 12, Width = width, TextAlignment = align };
            Canvas.SetLeft(t, x); Canvas.SetTop(t, y);
            CurveCanvas.Children.Add(t);
        }

        void AddLine(Point a, Point b, Brush brush, double thickness)
        {
            CurveCanvas.Children.Add(new Line { X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, Stroke = brush, StrokeThickness = thickness });
        }

        void DrawCurve()
        {
            CurveCanvas.Children.Clear();
            if (CurveCanvas.ActualWidth < 100 || CurveCanvas.ActualHeight < 80) return;
            Brush grid = Theme("DividerStrokeColorDefaultBrush"), accent = Theme("AccentFillColorDefaultBrush");
            for (int p = 0; p <= 100; p += 25)
            {
                Point a = ToScreen(MinT, p);
                AddLine(a, ToScreen(MaxT, p), grid, 1);
                AddLabel(p + "%", 0, a.Y - 9, PadL - 8, TextAlignment.Right);
            }
            for (int t = 30; t <= 100; t += 10) AddLabel(t + "℃", ToScreen(t, 0).X - 22, CurveCanvas.ActualHeight - PadB + 6, 44, TextAlignment.Center);
            if (!double.IsNaN(last.ControlTemp))
            {
                double t = Math.Clamp(last.ControlTemp, MinT, MaxT);
                AddLine(ToScreen(t, 0), ToScreen(t, 100), Theme("SystemFillColorCautionBrush"), 1.5);
            }

            CurvePoint[] k = settings.Curve;
            var line = new Polyline { Stroke = accent, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round };
            line.Points.Add(ToScreen(MinT, k[0].Percent));
            foreach (CurvePoint p in k) line.Points.Add(ToScreen(p.Temp, p.Percent));
            line.Points.Add(ToScreen(MaxT, k[k.Length - 1].Percent));
            CurveCanvas.Children.Add(line);
            for (int i = 0; i < k.Length; i++)
            {
                Point s = ToScreen(k[i].Temp, k[i].Percent);
                double r = i == dragging ? 10 : 8;
                var dot = new Ellipse { Width = r * 2, Height = r * 2, Fill = accent, Stroke = Theme("ControlSolidFillColorDefaultBrush"), StrokeThickness = 3 };
                Canvas.SetLeft(dot, s.X - r); Canvas.SetTop(dot, s.Y - r);
                CurveCanvas.Children.Add(dot);
            }
            CurveHint.Text = dragging >= 0
                ? k[dragging].Temp.ToString("0") + "℃ で " + k[dragging].Percent.ToString("0") + "%"
                : "点をドラッグして調整できます。縦線は現在の制御温度" + (double.IsNaN(last.ControlTemp) ? "" : "（" + Deg(last.ControlTemp) + "）") + "です。";
        }

        void Curve_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            PointerPoint m = e.GetCurrentPoint(CurveCanvas);
            if (!m.Properties.IsLeftButtonPressed) return;
            int best = -1; double bestDist = 24;
            for (int i = 0; i < settings.Curve.Length; i++)
            {
                Point s = ToScreen(settings.Curve[i].Temp, settings.Curve[i].Percent);
                double d = Math.Sqrt(Math.Pow(s.X - m.Position.X, 2) + Math.Pow(s.Y - m.Position.Y, 2));
                if (d < bestDist) { best = i; bestDist = d; }
            }
            if (best < 0 || !CurveCanvas.CapturePointer(e.Pointer)) return;
            dragging = best;
            DrawCurve();
        }

        void Curve_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (dragging < 0) return;
            if (!e.Pointer.IsInContact) { Curve_DragEnded(sender, e); return; }
            Point m = e.GetCurrentPoint(CurveCanvas).Position;
            CurvePoint[] k = settings.Curve;
            int i = dragging;
            double t = Math.Round(MinT + (m.X - PadL) / (CurveCanvas.ActualWidth - PadL - PadR) * (MaxT - MinT));
            double p = Math.Round((1 - (m.Y - PadT) / (CurveCanvas.ActualHeight - PadT - PadB)) * 100);
            // Keep the curve rising: hotter must never mean slower.
            t = Math.Clamp(t, i > 0 ? k[i - 1].Temp + 1 : MinT, i < k.Length - 1 ? k[i + 1].Temp - 1 : MaxT);
            p = Math.Clamp(p, i > 0 ? k[i - 1].Percent : 0, i < k.Length - 1 ? k[i + 1].Percent : 100);
            k[i] = new CurvePoint(t, p);
            Changed();
            DrawCurve();
        }

        // Wired to release, cancel and capture loss: touch does not reliably raise the last one.
        void Curve_DragEnded(object sender, PointerRoutedEventArgs e)
        {
            if (dragging < 0) return;
            dragging = -1;
            CurveCanvas.ReleasePointerCaptures();
            DrawCurve();
        }
    }
}
