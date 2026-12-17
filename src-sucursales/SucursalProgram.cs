using System;
using System.Drawing;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace PanelAdministrativoUnificado
{
    public class SucursalDrawerForm : Form
    {
        public const int DRAWER_WIDTH = 560;
        private readonly string _url;
        private readonly CoreWebView2Environment _env;
        private readonly Action<bool> _onVis;
        private WebView2 _wv;
        private bool _init = false;
        private bool _force = false;

        public SucursalDrawerForm(string url, CoreWebView2Environment env, Icon icon, Action<bool> onVis)
        {
            _url = url; _env = env; _onVis = onVis;
            Text = "Interpases — Acción Rápida";
            Icon = icon;
            FormBorderStyle = FormBorderStyle.SizableToolWindow;
            MinimumSize = new Size(500, 560);
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(15, 23, 42);
            StartPosition = FormStartPosition.Manual;
            PositionRight();
            _wv = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_wv);
            FormClosing += (s, e) => { if (!_force && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; HideDrawer(); } };
        }

        private void PositionRight()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(DRAWER_WIDTH, Math.Max(480, wa.Width - 40));
            Location = new Point(Math.Max(wa.Left, wa.Right - w), wa.Top);
            Size = new Size(w, Math.Max(600, wa.Height));
        }

        public async void ShowDrawer()
        {
            PositionRight(); Show(); Activate();
            if (_onVis != null) _onVis(true);
            if (!_init) { _init = true; await _wv.EnsureCoreWebView2Async(_env); _wv.CoreWebView2.Settings.IsStatusBarEnabled = false; _wv.Source = new Uri(_url); }
        }

        public void HideDrawer() { Hide(); if (_onVis != null) _onVis(false); }
        public void ToggleDrawer() { if (Visible) HideDrawer(); else ShowDrawer(); }
        public void ForceClose() { _force = true; try { Close(); } catch { } }
    }

    public class SucursalMainForm : Form
    {
        private readonly string _url;
        private readonly string _dataDir;
        private WebView2 _wv;
        private CoreWebView2Environment _env;
        private SucursalDrawerForm _drawer;
        private readonly Action<bool> _onDrawerState;
        private bool _force = false;

        public SucursalMainForm(string url, string dataDir, Icon icon, Action<bool> onDrawerState)
        {
            _url = url; _dataDir = dataDir; _onDrawerState = onDrawerState;
            Text = "Sistema de Interpases — Sucursal";
            Icon = icon;
            Size = new Size(1240, 820);
            MinimumSize = new Size(920, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(248, 250, 252);

            _wv = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_wv);

            Load += async (s, e) =>
            {
                _env = await CoreWebView2Environment.CreateAsync(null, _dataDir);
                await _wv.EnsureCoreWebView2Async(_env);
                _wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _wv.Source = new Uri(_url);
            };
            FormClosing += (s, e) => { if (!_force && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        }

        public async void ToggleDrawer()
        {
            if (InvokeRequired) { BeginInvoke((Action)ToggleDrawer); return; }
            if (_env == null) _env = await CoreWebView2Environment.CreateAsync(null, _dataDir);
            if (_drawer == null || _drawer.IsDisposed) _drawer = new SucursalDrawerForm(_url + "#express", _env, Icon, _onDrawerState);
            _drawer.ToggleDrawer();
        }

        public void HideDrawer()
        {
            if (InvokeRequired) { BeginInvoke((Action)HideDrawer); return; }
            if (_drawer != null && !_drawer.IsDisposed) _drawer.HideDrawer();
        }

        public void ShowAndFocus()
        {
            if (InvokeRequired) { BeginInvoke((Action)ShowAndFocus); return; }
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        public void ForceExit()
        {
            _force = true;
            if (_drawer != null && !_drawer.IsDisposed) _drawer.ForceClose();
            Close();
        }
    }

    static class SucursalProgram
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static InterpasesService _svc;
        private static SucursalMainForm _form;
        private static NotifyIcon _tray;

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;

            bool silent = false;
            if (args != null) foreach (var a in args) if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase)) silent = true;

            bool created;
            using (Mutex m = new Mutex(true, "Local\\SistemaInterpasesSucursal_v2", out created))
            {
                if (!created) return;

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                string wvDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SistemaInterpases", "WebView2Data");
                Directory.CreateDirectory(wvDir);

                Icon ico = SystemIcons.Application;
                string icoPath = Path.Combine(baseDir, "assets", "app.ico");
                if (File.Exists(icoPath)) { try { ico = new Icon(icoPath); } catch { } }

                _svc = new InterpasesService(
                    Path.Combine(baseDir, "interpases"),
                    48765,
                    ShowBalloon,
                    (h) => { if (_form != null) _form.ShowAndFocus(); },
                    () => { if (_form != null) _form.ToggleDrawer(); },
                    () => { if (_form != null) _form.HideDrawer(); },
                    ApplyAutoStart,
                    true
                );
                _svc.Start();

                _form = new SucursalMainForm(_svc.BaseUrl, wvDir, ico, (open) => _svc.SetQuickTabPanelState(open, SucursalDrawerForm.DRAWER_WIDTH));

                var menu = new ContextMenuStrip();
                menu.Items.Add("Abrir Interpases Sucursal", null, (s, e) => _form.ShowAndFocus());
                menu.Items.Add("Acción Rápida Lateral", null, (s, e) => _form.ToggleDrawer());
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Salir", null, (s, e) => { _svc.Stop(); if (_tray != null) _tray.Visible = false; _form.ForceExit(); Application.Exit(); });

                _tray = new NotifyIcon { Icon = ico, Text = "Interpases — Sucursal", ContextMenuStrip = menu, Visible = true };
                _tray.DoubleClick += (s, e) => _form.ShowAndFocus();

                if (silent) { IntPtr h = _form.Handle; Application.Run(); }
                else Application.Run(_form);

                _svc.Stop();
            }
        }

        private static void ShowBalloon(string t, string msg, ToolTipIcon ic)
        {
            try { if (_tray != null) { _tray.BalloonTipTitle = t; _tray.BalloonTipText = msg; _tray.BalloonTipIcon = ic; _tray.ShowBalloonTip(7000); } } catch { }
        }

        private static void ApplyAutoStart(bool enable)
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    if (enable) k.SetValue("SistemaInterpasesSucursal", "\"" + Application.ExecutablePath + "\" --silent");
                    else k.DeleteValue("SistemaInterpasesSucursal", false);
                }
            }
            catch { }
        }
    }
}
