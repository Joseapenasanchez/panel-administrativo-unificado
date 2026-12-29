using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PanelAdministrativoUnificado
{
    /// <summary>
    /// Ventana principal corporativa del Panel Administrativo.
    /// Sidebar dinámico auto-colapsable al ingresar a un módulo y control de permisos por usuario.
    /// </summary>
    public class MainForm : Form
    {
        private readonly SuiteConfig _config;
        private readonly string _webViewDataDir;
        private readonly Action<string, string, ToolTipIcon> _showBalloon;
        private readonly Action _onCheckAlerts;
        private readonly Action _onLogout;
        private readonly Action _onCheckUpdates;

        private Panel _sidebar;
        private Panel _sidebarHeader;
        private Label _brandTitle;
        private Label _brandSubtitle;
        private Button _collapseBtn;
        private FlowLayoutPanel _navList;
        private Panel _sidebarFooter;
        private Button _btnAlerts;
        private Button _btnLogout;
        private Panel _contentHost;
        private Panel _topBar;
        private Label _activeTitleLabel;
        private Label _activeSubLabel;
        private Label _userLabel;
        private Button _updateBtn;
        private Button _reloadBtn;
        private Label _loadingOverlay;

        private CoreWebView2Environment _sharedEnv;
        private readonly Dictionary<string, WebView2> _views = new Dictionary<string, WebView2>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Button> _navButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ModuleDefinition> _moduleMap = new Dictionary<string, ModuleDefinition>(StringComparer.OrdinalIgnoreCase);

        private InternalAuthUser _currentUser;
        private string _activeModuleId = "hub";
        private bool _sidebarCollapsed = false;
        private bool _allowRealClose = false;
        private bool _showedHideHint = false;

        private const int SIDEBAR_EXPANDED = 228;
        private const int SIDEBAR_COLLAPSED = 60;

        public MainForm(
            SuiteConfig config,
            string webViewDataDir,
            Icon appIcon,
            InternalAuthUser initialUser,
            Action<string, string, ToolTipIcon> showBalloon,
            Action onCheckAlerts,
            Action onLogout,
            Action onCheckUpdates)
        {
            _config = config;
            _webViewDataDir = webViewDataDir;
            _currentUser = initialUser;
            _showBalloon = showBalloon;
            _onCheckAlerts = onCheckAlerts;
            _onLogout = onLogout;
            _onCheckUpdates = onCheckUpdates;

            foreach (var m in _config.modules)
            {
                if (m.enabled) _moduleMap[m.id] = m;
            }

            Text = _config.suiteName;
            Icon = appIcon;
            Rectangle wa = Screen.PrimaryScreen != null ? Screen.PrimaryScreen.WorkingArea : new Rectangle(0, 0, 1366, 768);
            Size = new Size(Math.Min(1380, Math.Max(860, wa.Width - 40)), Math.Min(860, Math.Max(560, wa.Height - 40)));
            MinimumSize = new Size(800, 520);
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;
            BackColor = Color.FromArgb(15, 23, 42);

            BuildLayout();
            ApplyUserPermissions(_currentUser);
            Load += MainForm_Load;
            Resize += (s, e) =>
            {
                if (Width < 1160 && !_sidebarCollapsed && !string.Equals(_activeModuleId, "hub", StringComparison.OrdinalIgnoreCase))
                    SetSidebarCollapsed(true);
                LayoutSidebarNav();
                PositionTopBarControls();
            };
            FormClosing += MainForm_FormClosing;
        }

        private void BuildLayout()
        {
            _sidebar = new Panel
            {
                Dock = DockStyle.Left,
                Width = SIDEBAR_EXPANDED,
                BackColor = Color.FromArgb(15, 23, 42)
            };

            _sidebarHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 66,
                BackColor = Color.FromArgb(11, 18, 34),
                Padding = new Padding(12, 10, 8, 10)
            };

            _collapseBtn = new Button
            {
                Text = "«",
                ForeColor = Color.FromArgb(203, 213, 225),
                BackColor = Color.FromArgb(30, 41, 59),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(28, 28),
                Location = new Point(SIDEBAR_EXPANDED - 38, 19),
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold)
            };
            _collapseBtn.FlatAppearance.BorderSize = 0;
            _collapseBtn.Click += (s, e) => SetSidebarCollapsed(!_sidebarCollapsed);

            var tipCollapse = new ToolTip();
            tipCollapse.SetToolTip(_collapseBtn, "Expandir o contraer menú de módulos");

            _brandTitle = new Label
            {
                Text = _config.suiteName,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10.2f, FontStyle.Bold),
                Location = new Point(14, 13),
                Size = new Size(168, 21),
                AutoEllipsis = true
            };

            _brandSubtitle = new Label
            {
                Text = string.IsNullOrWhiteSpace(_config.companyName) ? "Gestión Empresarial" : _config.companyName,
                ForeColor = Color.FromArgb(148, 163, 184),
                Font = new Font("Segoe UI", 8f, FontStyle.Regular),
                Location = new Point(14, 35),
                Size = new Size(168, 18),
                AutoEllipsis = true
            };

            _sidebarHeader.Controls.Add(_collapseBtn);
            _sidebarHeader.Controls.Add(_brandTitle);
            _sidebarHeader.Controls.Add(_brandSubtitle);

            _sidebarFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 94,
                BackColor = Color.FromArgb(11, 18, 34),
                Padding = new Padding(8, 8, 8, 8)
            };

            _btnAlerts = CreateFooterButton("Alertas de Vencimientos", "alert", 8, false);
            _btnAlerts.Click += (s, e) => { if (_onCheckAlerts != null) _onCheckAlerts(); };

            _btnLogout = CreateFooterButton("Cerrar Sesión", "logout", 46, true);
            _btnLogout.Click += (s, e) =>
            {
                var dr = MessageBox.Show(
                    this,
                    "¿Desea cerrar la sesión actual y volver a la pantalla de acceso?",
                    "Cerrar Sesión — " + _config.suiteName,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr == DialogResult.Yes && _onLogout != null)
                {
                    _onLogout();
                }
            };

            _sidebarFooter.Controls.Add(_btnAlerts);
            _sidebarFooter.Controls.Add(_btnLogout);

            _navList = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                Padding = new Padding(8, 8, 8, 8),
                BackColor = Color.FromArgb(15, 23, 42)
            };
            _navList.Resize += (s, e) => LayoutSidebarNav();

            AddNavButton("hub", "Inicio", "home", "Resumen ejecutivo y módulos", Color.FromArgb(37, 99, 235));
            foreach (var m in _config.modules)
            {
                if (!m.enabled) continue;
                AddNavButton(m.id, m.shortName ?? m.name, m.icon ?? "grid", m.subtitle ?? "", Color.FromArgb(37, 99, 235));
            }

            _sidebar.Controls.Add(_navList);
            _sidebar.Controls.Add(_sidebarHeader);
            _sidebar.Controls.Add(_sidebarFooter);

            Panel rightPanel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252)
            };

            _topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 42,
                BackColor = Color.White,
                Padding = new Padding(14, 0, 14, 0)
            };
            _topBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240)))
                {
                    e.Graphics.DrawLine(pen, 0, _topBar.Height - 1, _topBar.Width, _topBar.Height - 1);
                }
            };

            _activeTitleLabel = new Label
            {
                Text = _config.suiteName,
                ForeColor = Color.FromArgb(15, 23, 42),
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(14, 11)
            };

            _activeSubLabel = new Label
            {
                Text = "Resumen general",
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
                AutoSize = true,
                Location = new Point(210, 13)
            };

            _userLabel = new Label
            {
                Text = "",
                ForeColor = Color.FromArgb(51, 65, 85),
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(500, 13)
            };

            _updateBtn = new Button
            {
                Text = "v" + _config.version,
                ForeColor = Color.FromArgb(51, 65, 85),
                BackColor = Color.FromArgb(241, 245, 249),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                Size = new Size(84, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Cursor = Cursors.Hand
            };
            _updateBtn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _updateBtn.Click += (s, e) => { if (_onCheckUpdates != null) _onCheckUpdates(); };

            _reloadBtn = new Button
            {
                Text = "Recargar",
                ForeColor = Color.FromArgb(30, 41, 59),
                BackColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                Size = new Size(82, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Cursor = Cursors.Hand
            };
            _reloadBtn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _reloadBtn.Click += (s, e) => ReloadActiveModule();

            _topBar.Controls.Add(_activeTitleLabel);
            _topBar.Controls.Add(_activeSubLabel);
            _topBar.Controls.Add(_userLabel);
            _topBar.Controls.Add(_updateBtn);
            _topBar.Controls.Add(_reloadBtn);
            _topBar.Resize += (s, e) => PositionTopBarControls();

            _contentHost = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252)
            };

            _loadingOverlay = new Label
            {
                Text = "Cargando módulo...",
                ForeColor = Color.FromArgb(71, 85, 105),
                BackColor = Color.FromArgb(248, 250, 252),
                Font = new Font("Segoe UI", 11f, FontStyle.Regular),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter
            };
            _contentHost.Controls.Add(_loadingOverlay);

            rightPanel.Controls.Add(_contentHost);
            rightPanel.Controls.Add(_topBar);

            Controls.Add(rightPanel);
            Controls.Add(_sidebar);
            PositionTopBarControls();
        }

        private static string GetModuleAccessMode(InternalAuthUser user, string moduleId)
        {
            if (user == null || string.IsNullOrWhiteSpace(user.username)) return "none";
            if (string.Equals(user.rol, "admin", StringComparison.OrdinalIgnoreCase)) return "edit";
            if (user.modulos_permitidos == null || user.modulos_permitidos.Count == 0) return "none";

            foreach (string raw in user.modulos_permitidos)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (string.Equals(raw, moduleId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, moduleId + ":edit", StringComparison.OrdinalIgnoreCase))
                    return "edit";
                if (string.Equals(raw, moduleId + ":view", StringComparison.OrdinalIgnoreCase))
                    return "view";
            }
            return "none";
        }

        public void ApplyUserPermissions(InternalAuthUser user)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => ApplyUserPermissions(user)));
                return;
            }

            _currentUser = user;
            bool loggedIn = user != null && !string.IsNullOrWhiteSpace(user.username);

            foreach (var kv in _navButtons)
            {
                if (string.Equals(kv.Key, "hub", StringComparison.OrdinalIgnoreCase))
                {
                    kv.Value.Visible = true;
                    continue;
                }
                if (!loggedIn)
                {
                    kv.Value.Visible = false;
                }
                else
                {
                    kv.Value.Visible = GetModuleAccessMode(user, kv.Key) != "none";
                }
            }

            _sidebarFooter.Visible = loggedIn;
            if (_btnAlerts != null && _btnLogout != null)
            {
                bool showVencAlerts = loggedIn && HubServer.HasAlertEnabled(user, "cuentas_corrientes");
                _btnAlerts.Visible = showVencAlerts;
                _sidebarFooter.Height = showVencAlerts ? 94 : 54;
                _btnLogout.Location = new Point(8, showVencAlerts ? 46 : 8);
            }
            _userLabel.Text = loggedIn ? ("Usuario: " + user.nombre_completo) : "Acceso restringido";
            LayoutSidebarNav();
            PositionTopBarControls();

            if (!loggedIn)
            {
                SwitchModule("hub", "");
                ReloadHubView();
            }
            else if (loggedIn && !string.Equals(_activeModuleId, "hub", StringComparison.OrdinalIgnoreCase)
                     && GetModuleAccessMode(user, _activeModuleId) == "none")
            {
                SwitchModule("hub", "");
            }
        }

        private void PositionTopBarControls()
        {
            _reloadBtn.Location = new Point(_topBar.ClientSize.Width - _reloadBtn.Width - 14, 8);
            _updateBtn.Location = new Point(_reloadBtn.Left - _updateBtn.Width - 8, 8);
            _userLabel.Location = new Point(_updateBtn.Left - _userLabel.Width - 14, 13);
            _activeSubLabel.Location = new Point(_activeTitleLabel.Right + 12, 13);
            int maxSubW = _userLabel.Left - _activeSubLabel.Left - 14;
            _activeSubLabel.Visible = maxSubW > 80;
        }

        public void SetUpdateAvailableBadge(string latestVersion)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => SetUpdateAvailableBadge(latestVersion)));
                return;
            }
            _updateBtn.Size = new Size(146, 26);
            _updateBtn.Text = "Actualizar v" + latestVersion;
            _updateBtn.BackColor = Color.FromArgb(37, 99, 235);
            _updateBtn.ForeColor = Color.White;
            _updateBtn.FlatAppearance.BorderColor = Color.FromArgb(37, 99, 235);
            PositionTopBarControls();
        }

        public void SetUpdatingNowBadge(string latestVersion)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => SetUpdatingNowBadge(latestVersion)));
                return;
            }
            _updateBtn.Size = new Size(154, 26);
            _updateBtn.Text = "Instalando v" + latestVersion + "...";
            _updateBtn.BackColor = Color.FromArgb(16, 185, 129);
            _updateBtn.ForeColor = Color.White;
            _updateBtn.FlatAppearance.BorderColor = Color.FromArgb(16, 185, 129);
            PositionTopBarControls();
        }

        private static string JsEscape(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n");
        }

        public void ShowUpdateAlertInActiveView(string latestVersion, string currentVersion, string scheduledAt, bool forceOpen)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => ShowUpdateAlertInActiveView(latestVersion, currentVersion, scheduledAt, forceOpen)));
                return;
            }
            try
            {
                WebView2 wv;
                if (_views.TryGetValue(_activeModuleId, out wv) && wv.CoreWebView2 != null)
                {
                    string js = string.Format(
                        "window.SuiteUpdater && window.SuiteUpdater.showPrompt({{latestVersion:'{0}',currentVersion:'{1}',scheduledAt:'{2}'}}, {3});",
                        JsEscape(latestVersion), JsEscape(currentVersion), JsEscape(scheduledAt), forceOpen ? "true" : "false");
                    wv.CoreWebView2.ExecuteScriptAsync(js);
                }
            }
            catch { }
        }

        public void ShowSystemAlertInActiveView(string title, string message, string type)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => ShowSystemAlertInActiveView(title, message, type)));
                return;
            }
            try
            {
                WebView2 wv;
                if (_views.TryGetValue(_activeModuleId, out wv) && wv.CoreWebView2 != null)
                {
                    string js = string.Format(
                        "window.SuiteDialog ? window.SuiteDialog.alert('{0}', {{title:'{1}', type:'{2}'}}) : null;",
                        JsEscape(message), JsEscape(title), JsEscape(type));
                    wv.CoreWebView2.ExecuteScriptAsync(js);
                }
            }
            catch { }
        }

        private Button CreateFooterButton(string text, string iconKey, int top, bool isDanger)
        {
            var btn = new Button
            {
                Text = "      " + text,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = isDanger ? Color.White : Color.FromArgb(203, 213, 225),
                BackColor = isDanger ? Color.FromArgb(190, 18, 60) : Color.FromArgb(24, 34, 53),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", isDanger ? 9f : 8.2f, isDanger ? FontStyle.Bold : FontStyle.Regular),
                Size = new Size(SIDEBAR_EXPANDED - 16, isDanger ? 38 : 30),
                Location = new Point(8, top),
                Cursor = Cursors.Hand,
                Padding = new Padding(8, 0, 0, 0),
                Tag = new string[] { text, iconKey }
            };
            btn.FlatAppearance.BorderSize = isDanger ? 1 : 0;
            if (isDanger)
            {
                btn.FlatAppearance.BorderColor = Color.FromArgb(244, 63, 94);
                btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(225, 29, 72);
                btn.FlatAppearance.MouseDownBackColor = Color.FromArgb(159, 18, 57);
            }
            else
            {
                btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(30, 41, 59);
            }
            var tip = new ToolTip();
            tip.SetToolTip(btn, text);
            btn.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int ix = _sidebarCollapsed ? (btn.Width / 2 - 7) : 11;
                int iy = btn.Height / 2 - 7;
                DrawNavIcon(e.Graphics, iconKey, ix, iy, isDanger ? Color.White : Color.FromArgb(148, 163, 184));
            };
            return btn;
        }

        private void AddNavButton(string id, string label, string iconKey, string tooltip, Color accent)
        {
            var btn = new Button
            {
                Width = SIDEBAR_EXPANDED - 16,
                Height = 44,
                Margin = new Padding(0, 0, 0, 4),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(15, 23, 42),
                ForeColor = Color.FromArgb(203, 213, 225),
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 9.2f, FontStyle.Regular),
                Cursor = Cursors.Hand,
                Padding = new Padding(38, 0, 8, 0),
                Text = label,
                Tag = new object[] { id, label, iconKey, accent, tooltip }
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(30, 41, 59);

            var tip = new ToolTip();
            tip.SetToolTip(btn, string.IsNullOrEmpty(tooltip) ? label : (label + " — " + tooltip));

            btn.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                bool active = string.Equals(_activeModuleId, id, StringComparison.OrdinalIgnoreCase);
                if (active)
                {
                    using (var br = new SolidBrush(accent))
                    {
                        e.Graphics.FillRectangle(br, 0, 6, 4, btn.Height - 12);
                    }
                }
                int ix = _sidebarCollapsed ? (btn.Width / 2 - 8) : 13;
                int iy = btn.Height / 2 - 8;
                Color iconColor = active ? Color.White : Color.FromArgb(148, 163, 184);
                DrawNavIcon(e.Graphics, iconKey, ix, iy, iconColor);
            };
            btn.Click += (s, e) => SwitchModule(id, "");

            _navButtons[id] = btn;
            _navList.Controls.Add(btn);
        }

        private static void DrawNavIcon(Graphics g, string key, int x, int y, Color color)
        {
            using (var pen = new Pen(color, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                switch ((key ?? "").ToLowerInvariant())
                {
                    case "home":
                        g.DrawLines(pen, new[] { new Point(x + 1, y + 7), new Point(x + 8, y + 1), new Point(x + 15, y + 7) });
                        g.DrawRectangle(pen, x + 3, y + 7, 10, 7);
                        break;
                    case "cash":
                        g.DrawRectangle(pen, x + 1, y + 3, 14, 10);
                        g.DrawEllipse(pen, x + 6, y + 6, 4, 4);
                        break;
                    case "register":
                        g.DrawRectangle(pen, x + 3, y + 2, 10, 4);
                        g.DrawRectangle(pen, x + 1, y + 6, 14, 8);
                        g.DrawLine(pen, x + 4, y + 9, x + 6, y + 9);
                        g.DrawLine(pen, x + 10, y + 9, x + 12, y + 9);
                        g.DrawLine(pen, x + 4, y + 12, x + 12, y + 12);
                        break;
                    case "cow":
                        // Cabeza de vaca estilizada y profesional (cuernos, orejas, rostro y hocico)
                        g.DrawLines(pen, new[] { new Point(x + 2, y + 2), new Point(x + 4, y + 5), new Point(x + 12, y + 5), new Point(x + 14, y + 2) });
                        g.DrawLines(pen, new[] { new Point(x + 4, y + 5), new Point(x + 1, y + 7), new Point(x + 4, y + 8) });
                        g.DrawLines(pen, new[] { new Point(x + 12, y + 5), new Point(x + 15, y + 7), new Point(x + 12, y + 8) });
                        g.DrawLines(pen, new[] { new Point(x + 4, y + 5), new Point(x + 4, y + 12), new Point(x + 6, y + 14), new Point(x + 10, y + 14), new Point(x + 12, y + 12), new Point(x + 12, y + 5) });
                        g.DrawLine(pen, x + 5, y + 10, x + 11, y + 10);
                        g.DrawLine(pen, x + 6, y + 12, x + 6, y + 12);
                        g.DrawLine(pen, x + 10, y + 12, x + 10, y + 12);
                        break;
                    case "balance":
                        // Balance mensual / reporte consolidado (calendario con barras)
                        g.DrawRectangle(pen, x + 2, y + 3, 12, 12);
                        g.DrawLine(pen, x + 2, y + 6, x + 14, y + 6);
                        g.DrawLine(pen, x + 5, y + 1, x + 5, y + 4);
                        g.DrawLine(pen, x + 11, y + 1, x + 11, y + 4);
                        g.DrawLine(pen, x + 5, y + 13, x + 5, y + 10);
                        g.DrawLine(pen, x + 8, y + 13, x + 8, y + 8);
                        g.DrawLine(pen, x + 11, y + 13, x + 11, y + 9);
                        break;
                    case "box":
                        g.DrawRectangle(pen, x + 2, y + 4, 12, 10);
                        g.DrawLine(pen, x + 2, y + 7, x + 14, y + 7);
                        g.DrawLine(pen, x + 8, y + 4, x + 8, y + 7);
                        break;
                    case "audit":
                        g.DrawRectangle(pen, x + 2, y + 2, 12, 13);
                        g.DrawLines(pen, new[] { new Point(x + 5, y + 9), new Point(x + 7, y + 11), new Point(x + 11, y + 6) });
                        break;
                    case "ledger":
                        g.DrawRectangle(pen, x + 2, y + 1, 12, 14);
                        g.DrawLine(pen, x + 5, y + 5, x + 11, y + 5);
                        g.DrawLine(pen, x + 5, y + 8, x + 11, y + 8);
                        g.DrawLine(pen, x + 5, y + 11, x + 9, y + 11);
                        break;
                    case "cart":
                        g.DrawLines(pen, new[] { new Point(x + 1, y + 2), new Point(x + 3, y + 2), new Point(x + 5, y + 10), new Point(x + 13, y + 10), new Point(x + 15, y + 4), new Point(x + 4, y + 4) });
                        g.DrawEllipse(pen, x + 5, y + 12, 2, 2);
                        g.DrawEllipse(pen, x + 11, y + 12, 2, 2);
                        break;
                    case "users":
                        g.DrawEllipse(pen, x + 4, y + 2, 5, 5);
                        g.DrawArc(pen, x + 1, y + 9, 11, 8, 180, 180);
                        g.DrawEllipse(pen, x + 10, y + 4, 4, 4);
                        break;
                    case "transfer":
                        g.DrawLine(pen, x + 2, y + 5, x + 14, y + 5);
                        g.DrawLines(pen, new[] { new Point(x + 11, y + 2), new Point(x + 14, y + 5), new Point(x + 11, y + 8) });
                        g.DrawLine(pen, x + 14, y + 11, x + 2, y + 11);
                        g.DrawLines(pen, new[] { new Point(x + 5, y + 8), new Point(x + 2, y + 11), new Point(x + 5, y + 14) });
                        break;
                    case "shield":
                        g.DrawPolygon(pen, new[] { new Point(x + 8, y + 1), new Point(x + 14, y + 3), new Point(x + 13, y + 10), new Point(x + 8, y + 15), new Point(x + 3, y + 10), new Point(x + 2, y + 3) });
                        g.DrawLines(pen, new[] { new Point(x + 5, y + 8), new Point(x + 7, y + 10), new Point(x + 11, y + 6) });
                        break;
                    case "sales":
                        g.DrawLines(pen, new[] { new Point(x + 2, y + 12), new Point(x + 6, y + 8), new Point(x + 9, y + 10), new Point(x + 14, y + 4) });
                        g.DrawLines(pen, new[] { new Point(x + 10, y + 4), new Point(x + 14, y + 4), new Point(x + 14, y + 8) });
                        g.DrawLine(pen, x + 2, y + 14, x + 14, y + 14);
                        break;
                    case "logout":
                        g.DrawLines(pen, new[] { new Point(x + 7, y + 2), new Point(x + 2, y + 2), new Point(x + 2, y + 13), new Point(x + 7, y + 13) });
                        g.DrawLine(pen, x + 6, y + 7, x + 14, y + 7);
                        g.DrawLines(pen, new[] { new Point(x + 11, y + 4), new Point(x + 14, y + 7), new Point(x + 11, y + 10) });
                        break;
                    case "alert":
                        g.DrawArc(pen, x + 3, y + 2, 8, 8, 180, 180);
                        g.DrawLine(pen, x + 2, y + 10, x + 12, y + 10);
                        g.DrawLine(pen, x + 6, y + 12, x + 8, y + 12);
                        break;
                    case "backup":
                        g.DrawRectangle(pen, x + 2, y + 2, 10, 10);
                        g.DrawLine(pen, x + 7, y + 4, x + 7, y + 9);
                        g.DrawLines(pen, new[] { new Point(x + 5, y + 7), new Point(x + 7, y + 9), new Point(x + 9, y + 7) });
                        break;
                    default:
                        g.DrawRectangle(pen, x + 2, y + 2, 5, 5);
                        g.DrawRectangle(pen, x + 9, y + 2, 5, 5);
                        g.DrawRectangle(pen, x + 2, y + 9, 5, 5);
                        g.DrawRectangle(pen, x + 9, y + 9, 5, 5);
                        break;
                }
            }
        }

        public void SetSidebarCollapsed(bool collapsed)
        {
            if (_sidebarCollapsed == collapsed) return;
            _sidebarCollapsed = collapsed;
            int w = _sidebarCollapsed ? SIDEBAR_COLLAPSED : SIDEBAR_EXPANDED;
            _sidebar.Width = w;
            _brandTitle.Visible = !_sidebarCollapsed;
            _brandSubtitle.Visible = !_sidebarCollapsed;
            _collapseBtn.Text = _sidebarCollapsed ? "»" : "«";
            _collapseBtn.Location = new Point(_sidebarCollapsed ? 16 : (SIDEBAR_EXPANDED - 38), 19);

            foreach (var kv in _navButtons)
            {
                var btn = kv.Value;
                object[] meta = btn.Tag as object[];
                btn.Width = w - 16;
                if (meta != null)
                {
                    btn.Text = _sidebarCollapsed ? "" : Convert.ToString(meta[1]);
                    btn.Padding = _sidebarCollapsed ? new Padding(0) : new Padding(38, 0, 8, 0);
                }
                btn.Invalidate();
            }

            foreach (Control c in _sidebarFooter.Controls)
            {
                Button b = c as Button;
                if (b != null)
                {
                    string[] meta = b.Tag as string[];
                    b.Width = w - 16;
                    if (meta != null)
                    {
                        b.Text = _sidebarCollapsed ? "" : ("      " + meta[0]);
                        b.Padding = _sidebarCollapsed ? new Padding(0) : new Padding(8, 0, 0, 0);
                    }
                    b.Invalidate();
                }
            }
            LayoutSidebarNav();
        }

        private void LayoutSidebarNav()
        {
            if (_navList == null || _navButtons.Count == 0) return;
            int visibleCount = 0;
            foreach (var kv in _navButtons)
            {
                if (kv.Value.Visible) visibleCount++;
            }
            if (visibleCount <= 0) return;

            int availH = Math.Max(200, _navList.ClientSize.Height - 16);
            int gap = availH < 480 ? 2 : 3;
            int targetH = (availH - (visibleCount * gap)) / visibleCount;
            if (targetH > 42) targetH = 42;
            if (targetH < 28) targetH = 28;

            bool needsScroll = (visibleCount * (targetH + gap)) > availH;
            int innerW = (_sidebarCollapsed ? SIDEBAR_COLLAPSED : SIDEBAR_EXPANDED) - (needsScroll ? 26 : 16);
            if (innerW < 34) innerW = 34;

            _navList.SuspendLayout();
            foreach (var kv in _navButtons)
            {
                var btn = kv.Value;
                if (!btn.Visible) continue;
                btn.Width = innerW;
                btn.Height = targetH;
                btn.Margin = new Padding(0, 0, 0, gap);
                btn.Invalidate();
            }
            _navList.ResumeLayout(true);
        }

        private async void MainForm_Load(object sender, EventArgs e)
        {
            await EnsureWebViewEnvAsync();
            await SwitchModuleAsync("hub", "");
        }

        private async Task EnsureWebViewEnvAsync()
        {
            if (_sharedEnv != null) return;
            try
            {
                _sharedEnv = await CoreWebView2Environment.CreateAsync(null, _webViewDataDir);
            }
            catch (Exception ex)
            {
                SuiteLog.Write("WebView2 Environment error: " + ex.Message);
                MessageBox.Show(
                    "No se pudo inicializar WebView2: " + ex.Message + "\nVerifique que Microsoft Edge WebView2 Runtime esté instalado.",
                    _config.suiteName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        public void SwitchModule(string moduleId, string hashSuffix)
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)(() => SwitchModule(moduleId, hashSuffix)));
                return;
            }
            Task _ = SwitchModuleAsync(moduleId, hashSuffix);
        }

        public async Task SwitchModuleAsync(string moduleId, string hashSuffix)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) moduleId = "hub";

            // Bloquear cambio a módulos si no hay usuario interno autenticado
            string accessMode = "edit";
            if (!string.Equals(moduleId, "hub", StringComparison.OrdinalIgnoreCase))
            {
                if (_currentUser == null || string.IsNullOrWhiteSpace(_currentUser.username))
                {
                    moduleId = "hub";
                }
                else
                {
                    accessMode = GetModuleAccessMode(_currentUser, moduleId);
                    if (accessMode == "none")
                    {
                        MessageBox.Show("Su usuario no tiene permisos para acceder a este módulo.", "Acceso restringido", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
            }

            await EnsureWebViewEnvAsync();
            if (_sharedEnv == null) return;

            string targetUrl;
            string title;
            string subtitle;

            if (string.Equals(moduleId, "hub", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = "http://127.0.0.1:" + _config.hubPort + "/";
                title = _config.suiteName;
                subtitle = "Resumen ejecutivo y módulos del sistema";
                SetSidebarCollapsed(false);
            }
            else if (_moduleMap.ContainsKey(moduleId))
            {
                var m = _moduleMap[moduleId];
                targetUrl = m.GetEffectiveUrl() + (hashSuffix ?? "");
                title = m.name;
                subtitle = m.subtitle ?? "";
                // Auto-colapsar sidebar principal para dejar a la vista la interfaz y sidebar propio del módulo
                SetSidebarCollapsed(true);
            }
            else
            {
                return;
            }

            _activeModuleId = moduleId;
            _activeTitleLabel.Text = accessMode == "view" ? (title + "  [Solo Lectura]") : title;
            _activeSubLabel.Text = subtitle;
            PositionTopBarControls();
            HighlightNavButton(moduleId);

            WebView2 wv;
            if (!_views.TryGetValue(moduleId, out wv))
            {
                wv = new WebView2
                {
                    Dock = DockStyle.Fill,
                    Visible = false
                };
                _contentHost.Controls.Add(wv);
                _views[moduleId] = wv;

                await wv.EnsureCoreWebView2Async(_sharedEnv);
                wv.CoreWebView2.Settings.IsStatusBarEnabled = false;
                wv.CoreWebView2.Settings.IsZoomControlEnabled = true;
                wv.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;

                wv.CoreWebView2.NewWindowRequested += (s, args) =>
                {
                    if (!string.IsNullOrEmpty(args.Uri) && !args.Uri.StartsWith("http://127.0.0.1"))
                    {
                        args.Handled = true;
                        try { Process.Start(new ProcessStartInfo(args.Uri) { UseShellExecute = true }); } catch { }
                    }
                };

                wv.Source = new Uri(targetUrl);
            }
            else if (!string.IsNullOrEmpty(hashSuffix))
            {
                wv.Source = new Uri(targetUrl);
            }

            foreach (var kv in _views)
            {
                kv.Value.Visible = string.Equals(kv.Key, moduleId, StringComparison.OrdinalIgnoreCase);
            }
            wv.BringToFront();
            _loadingOverlay.Visible = false;
        }

        private void HighlightNavButton(string activeId)
        {
            foreach (var kv in _navButtons)
            {
                bool active = string.Equals(kv.Key, activeId, StringComparison.OrdinalIgnoreCase);
                kv.Value.BackColor = active ? Color.FromArgb(30, 41, 59) : Color.FromArgb(15, 23, 42);
                kv.Value.ForeColor = active ? Color.White : Color.FromArgb(148, 163, 184);
                kv.Value.Font = new Font("Segoe UI", 9.2f, active ? FontStyle.Bold : FontStyle.Regular);
                kv.Value.Invalidate();
            }
        }

        private void ReloadHubView()
        {
            WebView2 wv;
            if (_views.TryGetValue("hub", out wv) && wv.CoreWebView2 != null)
            {
                try { wv.CoreWebView2.Reload(); } catch { }
            }
        }

        private void ReloadActiveModule()
        {
            WebView2 wv;
            if (_views.TryGetValue(_activeModuleId, out wv) && wv.CoreWebView2 != null)
            {
                wv.CoreWebView2.Reload();
            }
        }

        public void ShowAndFocus()
        {
            if (InvokeRequired)
            {
                BeginInvoke((Action)ShowAndFocus);
                return;
            }
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Maximized;
            Activate();
            TopMost = true;
            TopMost = false;
            Focus();
        }

        public void ForceExit()
        {
            _allowRealClose = true;
            if (InvokeRequired)
            {
                BeginInvoke((Action)ForceExit);
                return;
            }
            Close();
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!_showedHideHint && _showBalloon != null)
                {
                    _showedHideHint = true;
                    _showBalloon(
                        _config.suiteName + " activo",
                        "La aplicación permanece disponible en la bandeja del sistema.",
                        ToolTipIcon.Info);
                }
            }
        }
    }
}
