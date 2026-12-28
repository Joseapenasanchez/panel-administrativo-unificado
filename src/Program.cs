using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PanelAdministrativoUnificado
{
    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static SuiteConfig _config;
        private static string _baseDir;
        private static string _appDataDir;
        private static string _webViewDataDir;

        private static MainForm _mainForm;
        private static NotifyIcon _trayIcon;
        private static HubServer _hubServer;
        private static InterpasesService _interpasesService;
        private static MayoristasService _mayoristasService;
        private static CajasService _cajasService;
        private static AutoUpdater _autoUpdater;
        private static System.Threading.Timer _updateTimer;
        private static System.Threading.Timer _scheduleUpdateTimer;
        private static UpdateCheckResult _detectedUpdate;
        private static DateTime _scheduledAutoUpdateLocal = DateTime.MaxValue;
        private static volatile bool _autoUpdateApplying = false;
        private static readonly List<StaticModuleServer> _staticServers = new List<StaticModuleServer>();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;

            bool silentStartup = false;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase) || a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
                        silentStartup = true;
                }
            }

            _baseDir = ResolveBaseDir();
            _config = ModuleConfigLoader.Load(_baseDir);
            _autoUpdater = new AutoUpdater(_config.githubRepo, _config.version, "Instalador-PanelAdministrativoUnificado.exe");

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\PanelAdministrativoUnificado_v1", out createdNew))
            {
                if (!createdNew)
                {
                    SignalExistingInstanceToShow(_config.hubPort);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                _appDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PanelAdministrativoUnificado");
                try
                {
                    Directory.CreateDirectory(_appDataDir);
                }
                catch
                {
                    _appDataDir = Path.Combine(Path.GetTempPath(), "PanelAdministrativoUnificado");
                    try { Directory.CreateDirectory(_appDataDir); } catch { }
                }
                _webViewDataDir = Path.Combine(_appDataDir, "WebView2Data");
                try { Directory.CreateDirectory(_webViewDataDir); } catch { }

                Icon appIcon = LoadOrCreateAppIcon();

                StartAllModuleServices();
                StartHubServer();

                _mainForm = new MainForm(
                    _config,
                    _webViewDataDir,
                    appIcon,
                    _hubServer != null ? _hubServer.CurrentUser : null,
                    ShowBalloon,
                    () => ThreadPool.QueueUserWorkItem(_ => { if (_mayoristasService != null) _mayoristasService.CheckAlerts(true); }),
                    () => { if (_hubServer != null) _hubServer.Logout(); },
                    () => CheckUpdatesInteractive(true)
                );

                SetupTrayIcon(appIcon);
                ScheduleBackgroundUpdateCheck();

                if (silentStartup)
                {
                    IntPtr h = _mainForm.Handle;
                    ShowBalloon(_config.suiteName + " activo", "Sistema iniciado en segundo plano.", ToolTipIcon.Info);
                    Application.Run();
                }
                else
                {
                    Application.Run(_mainForm);
                }

                StopAllServices();
            }
        }

        private static void ScheduleBackgroundUpdateCheck()
        {
            _updateTimer = new System.Threading.Timer(_ => RunAutomaticUpdateCheck(), null, 3000, 30 * 60 * 1000);
            _scheduleUpdateTimer = new System.Threading.Timer(_ => CheckScheduledUpdate23(), null, 30000, 60000);
        }

        private static void RunAutomaticUpdateCheck()
        {
            try
            {
                if (_autoUpdater == null || _autoUpdateApplying) return;
                var res = _autoUpdater.CheckForUpdates();
                if (res != null && res.updateAvailable)
                {
                    bool isNew = (_detectedUpdate == null || _detectedUpdate.latestVersion != res.latestVersion);
                    _detectedUpdate = res;
                    if (isNew || _scheduledAutoUpdateLocal == DateTime.MaxValue)
                    {
                        DateTime now = DateTime.Now;
                        DateTime today23 = new DateTime(now.Year, now.Month, now.Day, 23, 0, 0);
                        _scheduledAutoUpdateLocal = now < today23 ? today23 : now.AddMinutes(10);
                    }
                    if (_mainForm != null && _mainForm.IsHandleCreated)
                    {
                        _mainForm.SetUpdateAvailableBadge(res.latestVersion);
                        _mainForm.ShowUpdateAlertInActiveView(res.latestVersion, _config.version, _scheduledAutoUpdateLocal.ToString("HH:mm"), false);
                    }
                    ShowBalloon("Nueva versión v" + res.latestVersion, "Disponible para actualizar ahora o automáticamente a las " + _scheduledAutoUpdateLocal.ToString("HH:mm") + " hs.", ToolTipIcon.Info);
                }
            }
            catch { }
        }

        private static void CheckScheduledUpdate23()
        {
            try
            {
                if (_autoUpdater == null || _autoUpdateApplying) return;
                if (_detectedUpdate == null || !_detectedUpdate.updateAvailable) return;
                if (DateTime.Now >= _scheduledAutoUpdateLocal)
                {
                    _autoUpdateApplying = true;
                    if (_mainForm != null && _mainForm.IsHandleCreated)
                    {
                        _mainForm.SetUpdatingNowBadge(_detectedUpdate.latestVersion);
                    }
                    ShowBalloon("Actualización automática", "Instalando v" + _detectedUpdate.latestVersion + "...", ToolTipIcon.Info);
                    ApplyUpdateNow();
                }
            }
            catch
            {
                _autoUpdateApplying = false;
            }
        }

        private static void CheckUpdatesInteractive(bool showUpToDateDialog)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (_autoUpdater == null) return;
                var res = _autoUpdater.CheckForUpdates();
                if (res != null && res.updateAvailable)
                {
                    _detectedUpdate = res;
                    if (_scheduledAutoUpdateLocal == DateTime.MaxValue)
                    {
                        DateTime now = DateTime.Now;
                        DateTime today23 = new DateTime(now.Year, now.Month, now.Day, 23, 0, 0);
                        _scheduledAutoUpdateLocal = now < today23 ? today23 : now.AddMinutes(10);
                    }
                    if (_mainForm != null && _mainForm.IsHandleCreated)
                    {
                        _mainForm.SetUpdateAvailableBadge(res.latestVersion);
                        _mainForm.ShowUpdateAlertInActiveView(res.latestVersion, _config.version, _scheduledAutoUpdateLocal.ToString("HH:mm"), true);
                    }
                    return;
                }
                if (showUpToDateDialog && _mainForm != null && _mainForm.IsHandleCreated)
                {
                    string msg = res != null ? res.message : "No se pudo verificar actualizaciones.";
                    _mainForm.ShowSystemAlertInActiveView("Actualizaciones", msg, "info");
                }
            });
        }

        private static string ApplyUpdateNow()
        {
            if (_autoUpdater == null) return "Actualizador no disponible";
            _autoUpdateApplying = true;
            if (_mainForm != null && _mainForm.IsHandleCreated && _detectedUpdate != null)
            {
                _mainForm.SetUpdatingNowBadge(_detectedUpdate.latestVersion);
            }
            return _autoUpdater.DownloadAndInstallUpdate(() =>
            {
                try
                {
                    StopAllServices();
                    if (_mainForm != null && _mainForm.IsHandleCreated)
                    {
                        _mainForm.BeginInvoke((Action)(() =>
                        {
                            try { _mainForm.ForceExit(); } catch { }
                            Application.Exit();
                        }));
                    }
                    else
                    {
                        Environment.Exit(0);
                    }
                }
                catch
                {
                    Environment.Exit(0);
                }
            });
        }

        private static void StopLegacyStandalone(string procName)
        {
            try
            {
                var procs = System.Diagnostics.Process.GetProcessesByName(procName);
                if (procs != null && procs.Length > 0)
                {
                    foreach (var p in procs)
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                    }
                    Thread.Sleep(250);
                }
            }
            catch { }
        }

        private static string ResolveBaseDir()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            if (File.Exists(Path.Combine(exeDir, "modules.json"))) return exeDir;
            DirectoryInfo parent = Directory.GetParent(exeDir);
            if (parent != null && File.Exists(Path.Combine(parent.FullName, "modules.json"))) return parent.FullName;
            return exeDir;
        }

        private static void StartAllModuleServices()
        {
            foreach (var m in _config.modules)
            {
                if (!m.enabled) continue;
                try
                {
                    string type = (m.type ?? "static-web").ToLowerInvariant();

                    if (type == "interpases")
                    {
                        string modRoot = Path.Combine(_baseDir, "modules", "interpases");
                        _interpasesService = new InterpasesService(
                            modRoot,
                            m.port > 0 ? m.port : 48772,
                            ShowBalloon,
                            (hash) =>
                            {
                                if (_mainForm != null)
                                {
                                    _mainForm.ShowAndFocus();
                                    _mainForm.SwitchModule(m.id, hash);
                                }
                            },
                            () => { },
                            () => { },
                            ApplyAutoStart
                        );
                        _interpasesService.Start();
                    }
                    else if (type == "mayoristas")
                    {
                        string webDir = Path.Combine(_baseDir, (m.webDir ?? "modules/cuentas-mayoristas/web").Replace('/', Path.DirectorySeparatorChar));
                        _mayoristasService = new MayoristasService(
                            webDir,
                            m.port > 0 ? m.port : 8765,
                            ShowBalloon,
                            () =>
                            {
                                if (_mainForm != null)
                                {
                                    _mainForm.ShowAndFocus();
                                    _mainForm.SwitchModule(m.id, "");
                                }
                            }
                        );
                        _mayoristasService.Start();
                    }
                    else if (type == "cajas")
                    {
                        string modRoot = Path.Combine(_baseDir, "modules", "cajas");
                        _cajasService = new CajasService(modRoot, m.port > 0 ? m.port : 48775);
                        _cajasService.Start();
                    }
                    else if (type == "static-web")
                    {
                        string webDir = Path.Combine(_baseDir, (m.webDir ?? ("modules/" + m.id + "/web")).Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(webDir))
                        {
                            var srv = new StaticModuleServer(m.id, webDir, m.port);
                            srv.Start();
                            _staticServers.Add(srv);
                        }
                        else
                        {
                            SuiteLog.Write("Carpeta web no encontrada para módulo " + m.id + ": " + webDir);
                        }
                    }
                }
                catch (Exception ex)
                {
                    SuiteLog.Write("Error iniciando módulo " + m.id + ": " + ex.Message);
                }
            }
        }

        private static void StartHubServer()
        {
            string hubDir = Path.Combine(_baseDir, "hub");
            _hubServer = new HubServer(
                hubDir,
                _appDataDir,
                _config,
                BuildSuiteInfoPayload,
                (id) =>
                {
                    if (_mainForm != null)
                    {
                        _mainForm.ShowAndFocus();
                        _mainForm.SwitchModule(id, "");
                    }
                },
                () =>
                {
                    if (_mainForm != null) _mainForm.ShowAndFocus();
                },
                () => _mayoristasService != null ? _mayoristasService.CheckAlerts(true) : "Módulo no habilitado",
                () => _mayoristasService != null ? _mayoristasService.RunBackup(true) : "Módulo no habilitado",
                () => { if (_mayoristasService != null) _mayoristasService.OpenBackupFolder(); },
                () => _autoUpdater != null ? _autoUpdater.CheckForUpdates() : null,
                () => BuildUpdateStatusPayload(),
                () => ApplyUpdateNow(),
                (user) => { if (_mainForm != null) _mainForm.ApplyUserPermissions(user); }
            );
            _hubServer.Start();
        }

        private static object BuildUpdateStatusPayload()
        {
            var upd = _detectedUpdate ?? (_autoUpdater != null ? _autoUpdater.LastResult : null);
            return new
            {
                ok = true,
                updateAvailable = upd != null && upd.updateAvailable,
                currentVersion = _config.version,
                latestVersion = upd != null && !string.IsNullOrEmpty(upd.latestVersion) ? upd.latestVersion : _config.version,
                releaseNotes = upd != null ? (upd.releaseNotes ?? "") : "",
                scheduledAt = _scheduledAutoUpdateLocal < DateTime.MaxValue ? _scheduledAutoUpdateLocal.ToString("HH:mm") : "23:00",
                isUpdating = _autoUpdateApplying,
                message = upd != null ? (upd.message ?? "") : ("El sistema está actualizado (v" + _config.version + ").")
            };
        }

        private static object BuildSuiteInfoPayload()
        {
            var enabledModules = new List<ModuleDefinition>();
            foreach (var m in _config.modules)
            {
                if (m.enabled) enabledModules.Add(m);
            }

            return new
            {
                suiteName = _config.suiteName,
                companyName = _config.companyName,
                version = _config.version,
                modules = enabledModules,
                update = BuildUpdateStatusPayload()
            };
        }

        private static void StopAllServices()
        {
            try { if (_updateTimer != null) { _updateTimer.Dispose(); _updateTimer = null; } } catch { }
            try { if (_scheduleUpdateTimer != null) { _scheduleUpdateTimer.Dispose(); _scheduleUpdateTimer = null; } } catch { }
            try { if (_hubServer != null) _hubServer.Stop(); } catch { }
            try { if (_interpasesService != null) _interpasesService.Stop(); } catch { }
            try { if (_mayoristasService != null) _mayoristasService.Stop(); } catch { }
            try { if (_cajasService != null) _cajasService.Stop(); } catch { }
            foreach (var s in _staticServers)
            {
                try { s.Stop(); } catch { }
            }
            try { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); } } catch { }
        }

        private static void SetupTrayIcon(Icon appIcon)
        {
            var menu = new ContextMenuStrip();

            var miOpen = new ToolStripMenuItem("Abrir " + _config.suiteName);
            miOpen.Font = new Font(miOpen.Font, FontStyle.Bold);
            miOpen.Click += (s, e) => { if (_mainForm != null) _mainForm.ShowAndFocus(); };
            menu.Items.Add(miOpen);

            menu.Items.Add(new ToolStripSeparator());

            foreach (var m in _config.modules)
            {
                if (!m.enabled) continue;
                string mid = m.id;
                menu.Items.Add("Abrir " + m.name, null, (s, e) =>
                {
                    if (_mainForm != null)
                    {
                        _mainForm.ShowAndFocus();
                        _mainForm.SwitchModule(mid, "");
                    }
                });
            }

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Buscar actualizaciones", null, (s, e) => CheckUpdatesInteractive(true));

            if (_mayoristasService != null)
            {
                menu.Items.Add("Verificar alertas de vencimientos", null, (s, e) => ThreadPool.QueueUserWorkItem(_ => _mayoristasService.CheckAlerts(true)));
            }

            menu.Items.Add(new ToolStripSeparator());

            var miAuto = new ToolStripMenuItem("Iniciar automáticamente con Windows") { CheckOnClick = true, Checked = IsAutoStartEnabled() };
            miAuto.Click += (s, e) => ApplyAutoStart(miAuto.Checked);
            menu.Items.Add(miAuto);

            menu.Items.Add(new ToolStripSeparator());

            menu.Items.Add("Salir completamente", null, (s, e) =>
            {
                StopAllServices();
                if (_mainForm != null) _mainForm.ForceExit();
                Application.Exit();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = appIcon,
                Text = _config.suiteName,
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left && _mainForm != null) _mainForm.ShowAndFocus(); };
            _trayIcon.DoubleClick += (s, e) => { if (_mainForm != null) _mainForm.ShowAndFocus(); };
            _trayIcon.BalloonTipClicked += (s, e) => { if (_mainForm != null) _mainForm.ShowAndFocus(); };
        }

        public static void ShowBalloon(string title, string message, ToolTipIcon icon)
        {
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.BalloonTipTitle = title;
                    _trayIcon.BalloonTipText = message.Length > 250 ? message.Substring(0, 247) + "..." : message;
                    _trayIcon.BalloonTipIcon = icon;
                    _trayIcon.ShowBalloonTip(9000);
                }
            }
            catch { }
        }

        private static void SignalExistingInstanceToShow(int hubPort)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + hubPort + "/api/suite/show-window");
                req.Method = "POST";
                req.ContentLength = 0;
                req.Timeout = 3000;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { }
            }
            catch { }
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (key == null) return false;
                    return key.GetValue("PanelAdministrativoUnificado") != null;
                }
            }
            catch { return false; }
        }

        public static void ApplyAutoStart(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (enable)
                        key.SetValue("PanelAdministrativoUnificado", "\"" + Application.ExecutablePath + "\" --silent");
                    else
                        key.DeleteValue("PanelAdministrativoUnificado", false);
                }
            }
            catch { }
        }

        private static Icon LoadOrCreateAppIcon()
        {
            try
            {
                string icoPath = Path.Combine(_baseDir, "assets", "app.ico");
                if (File.Exists(icoPath)) return new Icon(icoPath);
            }
            catch { }

            Bitmap bmp = new Bitmap(64, 64);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var br = new LinearGradientBrush(new Rectangle(2, 2, 60, 60), Color.FromArgb(37, 99, 235), Color.FromArgb(79, 70, 229), 45f))
                {
                    g.FillEllipse(br, 2, 2, 60, 60);
                }
                using (var f = new Font("Segoe UI", 24, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString("PA", f, Brushes.White, new RectangleF(2, 4, 60, 56), sf);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
