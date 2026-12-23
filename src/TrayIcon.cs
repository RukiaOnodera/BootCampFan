using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace BootCampFan
{
    sealed class TrayIcon : IDisposable
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        readonly NotifyIcon icon = new NotifyIcon();
        readonly Dictionary<FanMode, ToolStripMenuItem> modes = new Dictionary<FanMode, ToolStripMenuItem>();
        bool balloonShown;

        public TrayIcon(Action show, Action<FanMode> selectMode, Action quit)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("開く", null, delegate { show(); });
            menu.Items.Add(new ToolStripSeparator());
            foreach (var (mode, text) in new[] { (FanMode.Auto, "自動"), (FanMode.Manual, "手動"), (FanMode.Curve, "温度カーブ"), (FanMode.Max, "最大") })
            {
                modes[mode] = new ToolStripMenuItem(text, null, delegate { selectMode(mode); });
                menu.Items.Add(modes[mode]);
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("終了（自動制御に戻す）", null, delegate { quit(); });
            icon.ContextMenuStrip = menu;
            icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) show(); };
            icon.Text = "Boot Camp Fan";
            Draw("–", Color.White);
            icon.Visible = true;
        }

        public void SetMode(FanMode mode)
        {
            foreach (var kv in modes) kv.Value.Checked = kv.Key == mode;
        }

        public void NotifyHidden()
        {
            if (balloonShown) return;
            balloonShown = true;
            icon.ShowBalloonTip(4000, "Boot Camp Fan", "通知領域で動作を続けています。終了は右クリックメニューから。", ToolTipIcon.Info);
        }

        public void Render(Snapshot s)
        {
            icon.Text = s.Connected && s.Fans.Count > 0
                ? "CPU " + MainWindow.Deg(s.Cpu) + " / GPU " + MainWindow.Deg(s.Gpu) + "\n" + string.Join(" / ", s.Fans.Take(2).Select(f => f.Rpm.ToString("N0"))) + " rpm"
                : "Boot Camp Fan: 未接続";
            Draw(double.IsNaN(s.Cpu) ? "–" : s.Cpu.ToString("0"), s.Cpu >= 90 ? Color.FromArgb(240, 113, 103) : Color.White);
        }

        void Draw(string text, Color color)
        {
            using var bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            using (var font = new Font("Segoe UI", text.Length > 2 ? 16 : 22, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var brush = new SolidBrush(color))
            using (var fmt = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.Clear(Color.FromArgb(31, 36, 41));
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.DrawString(text, font, brush, new RectangleF(0, 0, 32, 32), fmt);
            }
            IntPtr h = bmp.GetHicon();
            Icon old = icon.Icon;
            using (Icon temp = Icon.FromHandle(h)) icon.Icon = (Icon)temp.Clone();
            // Clone() of a handle-based icon owns its own copy, so the original can go.
            DestroyIcon(h);
            old?.Dispose();
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
        }
    }
}
