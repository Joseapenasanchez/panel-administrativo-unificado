using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Media;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PanelAdministrativoUnificado
{
    public class InterpasesPcSettings
    {
        public const string DefaultAppsScriptUrl = "https://script.google.com/macros/s/AKfycbzcAgbdwRhI1IfHnBdag_kE75Lw2oO1XYLbFe_dvYicNv0W-3uRx8NAf3ud2dHXPrqa-A/exec";

        public string printerName { get; set; }
        public string paperFormat { get; set; }
        public bool escPosCut { get; set; }
        public bool autoStart { get; set; }
        public bool showQuickTab { get; set; }
        public string appsScriptUrl { get; set; }
        public int settingsVersion { get; set; }

        public InterpasesPcSettings()
        {
            printerName = "";
            paperFormat = "80MM";
            escPosCut = false;
            autoStart = true;
            showQuickTab = true;
            appsScriptUrl = DefaultAppsScriptUrl;
            settingsVersion = 6;
        }
    }

    public class InterpasesActiveSession
    {
        public string id { get; set; }
        public string nombre { get; set; }
        public string rol { get; set; }
        public string pin { get; set; }
    }

    /// <summary>
    /// Servicio independiente del Módulo 1: Sistema de Interpases entre Sucursales.
    /// Base de datos propia e intacta: Google Drive / Apps Script (Registro de Interpases + Buscador Excel).
    /// Mantiene %LOCALAPPDATA%\SistemaInterpases para preservar impresora, sucursal y caché al migrar.
    /// </summary>
    public class InterpasesService
    {
        private readonly int _port;
        private readonly string _uiHtmlPath;
        private readonly string _catalogoPath;
        private readonly string _dataDir;
        private readonly Action<string, string, ToolTipIcon> _notify;
        private readonly Action<string> _onOpenInterpases;
        private readonly Action _onToggleExpress;
        private readonly Action _onHideExpress;
        private readonly Action<bool> _onSetAutoStart;
        private readonly bool _allowQuickTab;
        private readonly Func<bool> _canAlert;

        private TcpListener _listener;
        private Thread _serverThread;
        private System.Windows.Forms.Timer _pollTimer;
        private System.Windows.Forms.Timer _hourlySyncTimer;
        private QuickTabForm _quickTab;
        private volatile bool _running = false;

        private readonly object _dbLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 50 * 1024 * 1024 };
        private readonly HttpClient _httpNoRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25) };
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };

        private InterpasesPcSettings _settings;
        private InterpasesActiveSession _session = new InterpasesActiveSession();
        private HashSet<string> _notifiedIds = new HashSet<string>();
        private bool _firstPollDone = false;
        private string _uiHtml = "";
        private Dictionary<string, object> _localDb;
        private Dictionary<string, object> _cloudCache = null;
        private DateTime _lastCloudRefreshUtc = DateTime.MinValue;
        private int _sessionVersion = 1;
        private bool _cloudRefreshing = false;

        private readonly string _settingsPath;
        private readonly string _sessionPath;
        private readonly string _localDbPath;
        private readonly string _cloudCachePath;

        public int Port { get { return _port; } }
        public string BaseUrl { get { return "http://127.0.0.1:" + _port + "/"; } }
        public string ActiveSessionName { get { return _session != null ? (_session.nombre ?? "") : ""; } }
        public bool IsCloudMode { get { return _settings != null && !string.IsNullOrWhiteSpace(_settings.appsScriptUrl); } }
        public bool QuickTabVisible { get { return _settings != null && _settings.showQuickTab; } }

        public InterpasesService(
            string moduleRootDir,
            int port,
            Action<string, string, ToolTipIcon> notify,
            Action<string> onOpenInterpases,
            Action onToggleExpress,
            Action onHideExpress,
            Action<bool> onSetAutoStart,
            bool allowQuickTab = false,
            Func<bool> canAlert = null)
        {
            _port = port;
            _allowQuickTab = allowQuickTab;
            _canAlert = canAlert;
            _uiHtmlPath = Path.Combine(moduleRootDir, "web", "index.html");
            _catalogoPath = Path.Combine(moduleRootDir, "catalogo.json");
            _notify = notify;
            _onOpenInterpases = onOpenInterpases;
            _onToggleExpress = onToggleExpress;
            _onHideExpress = onHideExpress;
            _onSetAutoStart = onSetAutoStart;

            _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SistemaInterpases");
            try
            {
                Directory.CreateDirectory(_dataDir);
            }
            catch
            {
                _dataDir = Path.Combine(Path.GetTempPath(), "SistemaInterpases");
                try { Directory.CreateDirectory(_dataDir); } catch { }
            }

            _settingsPath = Path.Combine(_dataDir, "pc_settings.json");
            _sessionPath = Path.Combine(_dataDir, "session.json");
            _localDbPath = Path.Combine(_dataDir, "datos_locales.json");
            _cloudCachePath = Path.Combine(_dataDir, "cloud_cache.json");
        }

        public void Start()
        {
            if (_running) return;
            LoadUiHtml();
            LoadSettings();
            LoadSession();
            LoadOrInitLocalDb();
            LoadCloudCache();

            StartHttpServer();
            InitQuickTab();
            StartBackgroundPoller();

            if (!string.IsNullOrWhiteSpace(_settings.appsScriptUrl))
            {
                Task.Run(() => WarmCloudCacheAsync());
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_pollTimer != null) _pollTimer.Stop(); } catch { }
            try { if (_hourlySyncTimer != null) _hourlySyncTimer.Stop(); } catch { }
            try { if (_quickTab != null) { _quickTab.Close(); _quickTab.Dispose(); } } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        public void SetQuickTabPanelState(bool open, int panelWidth)
        {
            if (_quickTab != null)
            {
                try { _quickTab.SetPanelOpen(open, panelWidth); } catch { }
            }
        }

        public string ToggleQuickTabVisibility()
        {
            _settings.showQuickTab = !_settings.showQuickTab;
            SaveSettings();
            ApplyQuickTabVisibility();
            return _settings.showQuickTab ? "Pestaña lateral de Interpases activada" : "Pestaña lateral de Interpases oculta";
        }

        public void SetQuickTabVisibility(bool visible)
        {
            _settings.showQuickTab = visible;
            SaveSettings();
            ApplyQuickTabVisibility();
        }

        private void ApplyQuickTabVisibility()
        {
            if (_quickTab == null) return;
            try
            {
                if (_quickTab.InvokeRequired)
                {
                    _quickTab.BeginInvoke((Action)(() =>
                    {
                        if (_settings.showQuickTab) _quickTab.Show();
                        else _quickTab.Hide();
                    }));
                }
                else
                {
                    if (_settings.showQuickTab) _quickTab.Show();
                    else _quickTab.Hide();
                }
            }
            catch { }
        }

        private void InitQuickTab()
        {
            if (!_allowQuickTab)
            {
                _settings.showQuickTab = false;
                return;
            }
            _quickTab = new QuickTabForm(() =>
            {
                if (_onToggleExpress != null) _onToggleExpress();
            });
            if (_settings.showQuickTab)
            {
                _quickTab.Show();
            }
        }

        private void LoadUiHtml()
        {
            if (File.Exists(_uiHtmlPath))
            {
                _uiHtml = File.ReadAllText(_uiHtmlPath, Encoding.UTF8);
            }
            else
            {
                _uiHtml = "<html><body><h2>No se encontró modules/interpases/web/index.html</h2></body></html>";
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(_settingsPath))
                {
                    _settings = _json.Deserialize<InterpasesPcSettings>(File.ReadAllText(_settingsPath, Encoding.UTF8)) ?? new InterpasesPcSettings();
                    if (_settings.settingsVersion < 6)
                    {
                        if (_settings.settingsVersion < 2) _settings.escPosCut = false;
                        if (_settings.settingsVersion < 3) _settings.showQuickTab = true;
                        _settings.appsScriptUrl = InterpasesPcSettings.DefaultAppsScriptUrl;
                        _settings.settingsVersion = 6;
                        SaveSettings();
                    }
                    return;
                }
            }
            catch { }
            _settings = new InterpasesPcSettings();
            SaveSettings();
        }

        private void SaveSettings()
        {
            try { File.WriteAllText(_settingsPath, _json.Serialize(_settings), new UTF8Encoding(false)); } catch { }
        }

        private void LoadSession()
        {
            try
            {
                if (File.Exists(_sessionPath))
                {
                    _session = _json.Deserialize<InterpasesActiveSession>(File.ReadAllText(_sessionPath, Encoding.UTF8)) ?? new InterpasesActiveSession();
                }
            }
            catch { _session = new InterpasesActiveSession(); }
        }

        private void SaveSession()
        {
            try { File.WriteAllText(_sessionPath, _json.Serialize(_session), new UTF8Encoding(false)); } catch { }
        }

        private void LoadOrInitLocalDb()
        {
            lock (_dbLock)
            {
                if (File.Exists(_localDbPath))
                {
                    try
                    {
                        _localDb = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_localDbPath, Encoding.UTF8));
                        if (_localDb != null && _localDb.ContainsKey("catalogo"))
                        {
                            if (!_localDb.ContainsKey("cajeros"))
                            {
                                _localDb["cajeros"] = DefaultCajeros();
                                SaveLocalDb();
                            }
                            if (!_localDb.ContainsKey("preciosSucursal"))
                            {
                                _localDb["preciosSucursal"] = new Dictionary<string, object>();
                                SaveLocalDb();
                            }
                            return;
                        }
                    }
                    catch { }
                }

                object[] catalogo = new object[0];
                try
                {
                    if (File.Exists(_catalogoPath))
                    {
                        catalogo = _json.Deserialize<object[]>(File.ReadAllText(_catalogoPath, Encoding.UTF8)) ?? new object[0];
                    }
                }
                catch { }

                _localDb = new Dictionary<string, object>
                {
                    { "config", new Dictionary<string, object>
                        {
                            { "nombreEmpresa", "Mi Empresa" },
                            { "cuitEmpresa", "" },
                            { "direccionEmpresa", "" },
                            { "telefonoEmpresa", "" },
                            { "formatoImpresion", "80MM" },
                            { "formatoNoPesable", "UU000" },
                            { "excelCatalogoId", "1OMf7VgNa0DEmevYQygYGXhfCLra2SRfU" },
                            { "nextSuc", 1 },
                            { "nextProd", 1 }
                        }
                    },
                    { "sucursales", new object[]
                        {
                            new Dictionary<string, object> { { "id","SUC-01" }, { "nombre","Casa Central" }, { "esProduccion",false }, { "rol","SUCURSAL" }, { "pin","1111" }, { "activa",true } },
                            new Dictionary<string, object> { { "id","SUC-02" }, { "nombre","Sucursal 2" }, { "esProduccion",false }, { "rol","SUCURSAL" }, { "pin","2222" }, { "activa",true } },
                            new Dictionary<string, object> { { "id","SUC-03" }, { "nombre","Centro de Producción" }, { "esProduccion",true }, { "rol","SUCURSAL" }, { "pin","3333" }, { "activa",true } },
                            new Dictionary<string, object> { { "id","ADMIN" }, { "nombre","Administrador" }, { "esProduccion",false }, { "rol","ADMIN" }, { "pin","0000" }, { "activa",true } }
                        }
                    },
                    { "cajeros", DefaultCajeros() },
                    { "preciosSucursal", new Dictionary<string, object>() },
                    { "catalogo", catalogo },
                    { "interpases", new object[0] }
                };
                SaveLocalDb();
            }
        }

        private static object[] DefaultCajeros()
        {
            return new object[]
            {
                new Dictionary<string, object> { { "id","CAJ-01" }, { "nombre","Cajero 1" }, { "activo",true }, { "sucursalId","SUC-01" } },
                new Dictionary<string, object> { { "id","CAJ-02" }, { "nombre","Cajero 2" }, { "activo",true }, { "sucursalId","SUC-02" } },
                new Dictionary<string, object> { { "id","CAJ-03" }, { "nombre","Encargado" }, { "activo",true }, { "sucursalId","SUC-03" } }
            };
        }

        private void SaveLocalDb()
        {
            try { File.WriteAllText(_localDbPath, _json.Serialize(_localDb), new UTF8Encoding(false)); } catch { }
        }

        private void LoadCloudCache()
        {
            try
            {
                if (File.Exists(_cloudCachePath))
                {
                    _cloudCache = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_cloudCachePath, Encoding.UTF8));
                }
            }
            catch { _cloudCache = null; }
        }

        private void SaveCloudCache(Dictionary<string, object> data)
        {
            if (data == null) return;
            lock (_dbLock)
            {
                if (_cloudCache == null) _cloudCache = new Dictionary<string, object>();
                foreach (var kv in data)
                {
                    if (kv.Key == "config" || kv.Key == "sucursales" || kv.Key == "cajeros" || kv.Key == "preciosSucursal" || kv.Key == "catalogo" || kv.Key == "interpases")
                    {
                        _cloudCache[kv.Key] = kv.Value;
                    }
                }
                try { File.WriteAllText(_cloudCachePath, _json.Serialize(_cloudCache), new UTF8Encoding(false)); } catch { }
            }
        }

        private async Task WarmCloudCacheAsync()
        {
            if (_cloudRefreshing || string.IsNullOrWhiteSpace(_settings.appsScriptUrl)) return;
            _cloudRefreshing = true;
            try
            {
                if (!string.IsNullOrEmpty(_session.id) && !string.IsNullOrEmpty(_session.pin))
                {
                    var res = await ForwardToAppsScriptAsync("loginSucursal", new object[] { _session.id, _session.pin });
                    if (res != null && Bool(res, "ok")) SaveCloudCache(res);
                }
                else
                {
                    var res = await ForwardToAppsScriptAsync("refrescarDatos", new object[] { "ADMIN" });
                    if (res != null && Bool(res, "ok"))
                    {
                        SaveCloudCache(res);
                    }
                    else
                    {
                        var boot = await ForwardToAppsScriptAsync("getPublicBootstrap", new object[0]);
                        if (boot != null && boot.ContainsKey("sucursales"))
                        {
                            lock (_dbLock)
                            {
                                if (_cloudCache == null) _cloudCache = new Dictionary<string, object>();
                                _cloudCache["config"] = boot["config"];
                                _cloudCache["sucursalesPublicas"] = boot["sucursales"];
                                try { File.WriteAllText(_cloudCachePath, _json.Serialize(_cloudCache), new UTF8Encoding(false)); } catch { }
                            }
                        }
                    }
                }
            }
            catch { }
            finally { _cloudRefreshing = false; }
        }

        private void PlayNotificationSound()
        {
            try
            {
                SystemSounds.Exclamation.Play();
                Task.Run(() =>
                {
                    Thread.Sleep(260);
                    try { SystemSounds.Asterisk.Play(); } catch { }
                });
            }
            catch { }
        }

        private void StartBackgroundPoller()
        {
            _pollTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            _pollTimer.Tick += async (s, e) => await CheckIncomingTransfersAsync();
            _pollTimer.Start();

            _hourlySyncTimer = new System.Windows.Forms.Timer { Interval = 3600000 };
            _hourlySyncTimer.Tick += async (s, e) =>
            {
                if (!string.IsNullOrWhiteSpace(_settings.appsScriptUrl))
                {
                    try { await ForwardToAppsScriptAsync("sincronizarDesdeExcelDrive", new object[0]); } catch { }
                }
            };
            _hourlySyncTimer.Start();
        }

        private async Task CheckIncomingTransfersAsync()
        {
            if (string.IsNullOrEmpty(_session.id) || _session.rol == "ADMIN") return;
            try
            {
                List<Dictionary<string, object>> entrantes = null;
                if (!string.IsNullOrWhiteSpace(_settings.appsScriptUrl))
                {
                    var resp = await ForwardToAppsScriptAsync("checkNuevos", new object[] { _session.id });
                    if (resp != null && resp.ContainsKey("entrantes"))
                    {
                        entrantes = ConvertList(resp["entrantes"]);
                    }
                }
                else
                {
                    lock (_dbLock)
                    {
                        entrantes = new List<Dictionary<string, object>>();
                        foreach (var item in ConvertList(_localDb["interpases"]))
                        {
                            string dest = Str(item, "destinoId");
                            string est = Str(item, "estado");
                            if (dest == _session.id && (est == "ENVIADO" || est == "EN_PRODUCCION"))
                            {
                                var itemsEnv = ConvertList(item.ContainsKey("itemsEnviados") ? item["itemsEnviados"] : null);
                                entrantes.Add(new Dictionary<string, object>
                                {
                                    { "id", Str(item, "id") },
                                    { "tipo", Str(item, "tipo") },
                                    { "origenNombre", Str(item, "origenNombre") },
                                    { "destinoNombre", Str(item, "destinoNombre") },
                                    { "estado", est },
                                    { "totalEnviado", Num(item, "totalEnviado") },
                                    { "cantItems", itemsEnv.Count }
                                });
                            }
                        }
                    }
                }

                if (entrantes == null) return;
                if (_quickTab != null) { try { _quickTab.SetBadgeCount(entrantes.Count); } catch { } }

                if (!_firstPollDone)
                {
                    foreach (var x in entrantes) _notifiedIds.Add(Str(x, "id"));
                    _firstPollDone = true;
                    return;
                }

                foreach (var x in entrantes)
                {
                    string id = Str(x, "id");
                    if (!_notifiedIds.Contains(id))
                    {
                        _notifiedIds.Add(id);
                        string origen = Str(x, "origenNombre");
                        string tipo = Str(x, "tipo");
                        int cant = (int)Num(x, "cantItems");
                        double tot = Num(x, "totalEnviado");
                        string title = (tipo == "PRODUCCION" ? "Envío a Producción " : "Nuevo Interpase ") + id;
                        string body = string.Format("Desde: {0}\n{1} artículo(s) · $ {2:N2}\nHacé clic aquí para abrir.", origen, cant, tot);
                        if (_canAlert == null || _canAlert())
                        {
                            PlayNotificationSound();
                            if (_notify != null) _notify(title, body, ToolTipIcon.Info);
                        }
                    }
                }
            }
            catch { }
        }

        private void StartHttpServer()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
                _running = true;
                _serverThread = new Thread(ServerLoop) { IsBackground = true };
                _serverThread.Start();
                SuiteLog.Write("InterpasesService listening on 127.0.0.1:" + _port);
            }
            catch (Exception ex)
            {
                SuiteLog.Write("InterpasesService StartHttpServer error: " + ex.Message);
            }
        }

        private void ServerLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    Task.Run(() => HandleTcpClientAsync(client));
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 15000;
                NetworkStream stream = client.GetStream();
                try
                {
                    var headerBuf = new MemoryStream();
                    byte[] tmp = new byte[4096];
                    int headerEnd = -1;
                    int totalRead = 0;
                    while (headerEnd == -1 && totalRead < 65536)
                    {
                        int n = await stream.ReadAsync(tmp, 0, tmp.Length);
                        if (n <= 0) return;
                        headerBuf.Write(tmp, 0, n);
                        totalRead += n;
                        byte[] arr = headerBuf.ToArray();
                        for (int i = 0; i <= arr.Length - 4; i++)
                        {
                            if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10)
                            {
                                headerEnd = i + 4;
                                break;
                            }
                        }
                    }
                    if (headerEnd == -1) return;

                    byte[] allBytes = headerBuf.ToArray();
                    string headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
                    string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;
                    string[] reqLine = lines[0].Split(' ');
                    if (reqLine.Length < 2) return;
                    string method = reqLine[0].ToUpperInvariant();
                    string rawUrl = reqLine[1];
                    int qIdx = rawUrl.IndexOf('?');
                    string path = qIdx >= 0 ? rawUrl.Substring(0, qIdx) : rawUrl;

                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int col = lines[i].IndexOf(':');
                        if (col > 0)
                        {
                            string hk = lines[i].Substring(0, col).Trim();
                            if (hk.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                            {
                                int.TryParse(lines[i].Substring(col + 1).Trim(), out contentLength);
                            }
                        }
                    }

                    var bodyMs = new MemoryStream();
                    int already = allBytes.Length - headerEnd;
                    if (already > 0) bodyMs.Write(allBytes, headerEnd, already);
                    while (bodyMs.Length < contentLength)
                    {
                        int toRead = (int)Math.Min(tmp.Length, contentLength - bodyMs.Length);
                        int n = await stream.ReadAsync(tmp, 0, toRead);
                        if (n <= 0) break;
                        bodyMs.Write(tmp, 0, n);
                    }
                    string bodyText = Encoding.UTF8.GetString(bodyMs.ToArray());

                    await RouteRequestAsync(stream, method, path, rawUrl, bodyText);
                }
                catch (Exception ex)
                {
                    try { WriteHttpJson(stream, 200, new { ok = false, error = ex.Message }); } catch { }
                }
            }
        }

        private async Task RouteRequestAsync(NetworkStream stream, string method, string path, string rawUrl, string bodyText)
        {
            if (method == "OPTIONS")
            {
                WriteHttpResponse(stream, 200, "", "text/plain; charset=utf-8");
                return;
            }
            if (path == "/" || path == "/index.html")
            {
                WriteHttpResponse(stream, 200, _uiHtml, "text/html; charset=utf-8");
                return;
            }
            if (path == "/api/host/focus")
            {
                if (_onOpenInterpases != null) _onOpenInterpases("");
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/open-express")
            {
                if (_onToggleExpress != null) _onToggleExpress();
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/hide-express")
            {
                if (_onHideExpress != null) _onHideExpress();
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/open-url" && method == "POST")
            {
                var payload = _json.Deserialize<Dictionary<string, object>>(bodyText);
                string u = Str(payload, "url");
                if (u.StartsWith("https://"))
                {
                    try { Process.Start(new ProcessStartInfo(u) { UseShellExecute = true }); } catch { }
                }
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path.StartsWith("/api/admin/interpases-data", StringComparison.OrdinalIgnoreCase))
            {
                bool forceRefresh = !string.IsNullOrEmpty(rawUrl) && rawUrl.IndexOf("refresh=1", StringComparison.OrdinalIgnoreCase) >= 0;
                Dictionary<string, object> src = null;
                bool staleCache = false;
                lock (_dbLock)
                {
                    src = !string.IsNullOrWhiteSpace(_settings.appsScriptUrl) ? _cloudCache : _localDb;
                    staleCache = (DateTime.UtcNow - _lastCloudRefreshUtc).TotalSeconds > 25;
                }
                if (forceRefresh || staleCache || src == null || !src.ContainsKey("interpases"))
                {
                    if (!string.IsNullOrWhiteSpace(_settings.appsScriptUrl))
                    {
                        try
                        {
                            var fresh = await ForwardToAppsScriptAsync("refrescarDatos", new object[] { "ADMIN" });
                            if (fresh != null && Bool(fresh, "ok"))
                            {
                                SaveCloudCache(fresh);
                                _lastCloudRefreshUtc = DateTime.UtcNow;
                                src = fresh;
                            }
                        }
                        catch { }
                    }
                }
                if (src == null) src = _localDb ?? new Dictionary<string, object>();
                WriteHttpJson(stream, 200, new
                {
                    ok = true,
                    config = src.ContainsKey("config") ? src["config"] : new Dictionary<string, object>(),
                    sucursales = src.ContainsKey("sucursales") ? src["sucursales"] : (src.ContainsKey("sucursalesPublicas") ? src["sucursalesPublicas"] : new object[0]),
                    interpases = src.ContainsKey("interpases") ? src["interpases"] : new object[0]
                });
                return;
            }
            if (path == "/api/admin/save-sucursal" && method == "POST")
            {
                var input = string.IsNullOrWhiteSpace(bodyText)
                    ? new Dictionary<string, object>()
                    : (_json.Deserialize<Dictionary<string, object>>(bodyText) ?? new Dictionary<string, object>());
                string nombre = Str(input, "nombre").Trim();
                if (string.IsNullOrEmpty(nombre))
                {
                    WriteHttpJson(stream, 200, new { ok = false, error = "Nombre de sucursal obligatorio." });
                    return;
                }
                string reqId = Str(input, "id").Trim();
                string reqPin = Str(input, "pin").Trim();
                bool hasPin = input.ContainsKey("pin") && !string.IsNullOrWhiteSpace(reqPin);
                bool hasProd = input.ContainsKey("esProduccion");
                bool reqProd = Bool(input, "esProduccion", false);
                bool reqActiva = Bool(input, "activa", true);

                Dictionary<string, object> src = null;
                bool useCloud = !string.IsNullOrWhiteSpace(_settings.appsScriptUrl);
                if (useCloud)
                {
                    var fresh = await ForwardToAppsScriptAsync("refrescarDatos", new object[] { "ADMIN" });
                    if (fresh != null && Bool(fresh, "ok"))
                    {
                        SaveCloudCache(fresh);
                        src = fresh;
                    }
                    else
                    {
                        lock (_dbLock) { src = _cloudCache; }
                    }
                }
                else
                {
                    lock (_dbLock) { src = _localDb; }
                }

                var existingList = (src != null && src.ContainsKey("sucursales"))
                    ? ConvertList(src["sucursales"])
                    : new List<Dictionary<string, object>>();

                string normTarget = NormalizeNameKey(nombre);
                var existing = existingList.FirstOrDefault(x =>
                    (!string.IsNullOrEmpty(reqId) && Str(x, "id").Equals(reqId, StringComparison.OrdinalIgnoreCase)) ||
                    NormalizeNameKey(Str(x, "nombre")) == normTarget);

                var payload = new Dictionary<string, object>
                {
                    { "id", existing != null ? Str(existing, "id") : "" },
                    { "nombre", nombre },
                    { "esProduccion", hasProd ? reqProd : (existing != null ? Bool(existing, "esProduccion", false) : false) },
                    { "rol", existing != null ? Str(existing, "rol", "SUCURSAL") : "SUCURSAL" },
                    { "pin", hasPin ? reqPin : (existing != null && !string.IsNullOrWhiteSpace(Str(existing, "pin")) ? Str(existing, "pin") : "1234") },
                    { "activa", reqActiva }
                };

                bool syncedCloud = false;
                object rpcRes = null;
                if (useCloud)
                {
                    rpcRes = await ForwardToAppsScriptAsync("guardarSucursal", new object[] { payload });
                    syncedCloud = true;
                    var after = await ForwardToAppsScriptAsync("refrescarDatos", new object[] { "ADMIN" });
                    if (after != null && Bool(after, "ok")) SaveCloudCache(after);
                }
                else
                {
                    rpcRes = ExecuteLocalRpc("guardarSucursal", new object[] { payload });
                }

                WriteHttpJson(stream, 200, new { ok = true, syncedCloud = syncedCloud, sucursal = payload, rpc = rpcRes });
                return;
            }
            if (path == "/api/admin/anular-interpase" && method == "POST")
            {
                var req = string.IsNullOrWhiteSpace(bodyText)
                    ? new Dictionary<string, object>()
                    : _json.Deserialize<Dictionary<string, object>>(bodyText);
                string id = Str(req, "id").Trim();
                string motivo = Str(req, "motivo").Trim();
                string usuario = Str(req, "usuario", "Administrador").Trim();
                if (string.IsNullOrEmpty(id))
                {
                    WriteHttpJson(stream, 400, new { ok = false, error = "Falta el número de interpase." });
                    return;
                }

                bool useCloud = !string.IsNullOrWhiteSpace(_settings.appsScriptUrl);
                object rpcRes = null;
                if (useCloud)
                {
                    rpcRes = await ForwardToAppsScriptAsync("anularInterpase", new object[] { id, motivo, usuario });
                    var after = await ForwardToAppsScriptAsync("refrescarDatos", new object[] { "ADMIN" });
                    if (after != null && Bool(after, "ok")) SaveCloudCache(after);
                }
                else
                {
                    rpcRes = ExecuteLocalRpc("anularInterpase", new object[] { id, motivo, usuario });
                }

                WriteHttpJson(stream, 200, new { ok = true, syncedCloud = useCloud, rpc = rpcRes });
                return;
            }
            if (path == "/api/host/info")
            {
                var printers = new List<string>();
                foreach (string p in PrinterSettings.InstalledPrinters) printers.Add(p);
                WriteHttpJson(stream, 200, new { ok = true, settings = _settings, printers = printers, activeSession = _session, sessionVersion = _sessionVersion });
                return;
            }
            if (path == "/api/host/fast-state")
            {
                Dictionary<string, object> snap = null;
                lock (_dbLock)
                {
                    var src = !string.IsNullOrWhiteSpace(_settings.appsScriptUrl) ? _cloudCache : _localDb;
                    if (src != null && src.ContainsKey("catalogo") && !string.IsNullOrEmpty(_session.id))
                    {
                        snap = new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "usuario", new Dictionary<string, object>
                                {
                                    { "id", _session.id }, { "nombre", _session.nombre }, { "rol", _session.rol },
                                    { "esProduccion", false }
                                }
                            },
                            { "config", src.ContainsKey("config") ? src["config"] : new Dictionary<string, object>() },
                            { "sucursales", src.ContainsKey("sucursales") ? src["sucursales"] : new object[0] },
                            { "cajeros", src.ContainsKey("cajeros") ? src["cajeros"] : new object[0] },
                            { "preciosSucursal", src.ContainsKey("preciosSucursal") ? src["preciosSucursal"] : new Dictionary<string, object>() },
                            { "catalogo", src["catalogo"] },
                            { "interpases", src.ContainsKey("interpases") ? src["interpases"] : new object[0] }
                        };
                    }
                }
                if (snap != null) WriteHttpJson(stream, 200, snap);
                else WriteHttpJson(stream, 200, new { ok = false });
                return;
            }
            if (path == "/api/host/settings" && method == "POST")
            {
                var body = string.IsNullOrWhiteSpace(bodyText) ? null : _json.Deserialize<InterpasesPcSettings>(bodyText);
                if (body != null)
                {
                    _settings = body;
                    SaveSettings();
                    if (_onSetAutoStart != null) _onSetAutoStart(_settings.autoStart);
                    ApplyQuickTabVisibility();
                    _firstPollDone = false;
                    _notifiedIds.Clear();
                }
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/session" && method == "POST")
            {
                var body = string.IsNullOrWhiteSpace(bodyText) ? null : _json.Deserialize<InterpasesActiveSession>(bodyText);
                _session = body ?? new InterpasesActiveSession();
                _sessionVersion++;
                SaveSession();
                _firstPollDone = false;
                _notifiedIds.Clear();
                WriteHttpJson(stream, 200, new { ok = true, sessionVersion = _sessionVersion });
                return;
            }
            if (path == "/api/host/auto-login-branch" && method == "POST")
            {
                var body = string.IsNullOrWhiteSpace(bodyText) ? new Dictionary<string, object>() : _json.Deserialize<Dictionary<string, object>>(bodyText);
                string reqId = Str(body, "id", "").Trim();
                string reqBranch = Str(body, "branch", "").Trim();
                string reqNorm = NormalizeNameKey(reqBranch);

                Dictionary<string, object> matchedSuc = null;
                lock (_dbLock)
                {
                    var sucs = new List<Dictionary<string, object>>();
                    IEnumerable rawSucs = null;
                    if (_cloudCache != null && _cloudCache.ContainsKey("sucursales"))
                        rawSucs = _cloudCache["sucursales"] as IEnumerable;
                    if (rawSucs == null && _cloudCache != null && _cloudCache.ContainsKey("sucursalesPublicas"))
                        rawSucs = _cloudCache["sucursalesPublicas"] as IEnumerable;
                    if (rawSucs == null && _localDb != null && _localDb.ContainsKey("sucursales"))
                        rawSucs = _localDb["sucursales"] as IEnumerable;
                    if (rawSucs != null)
                    {
                        foreach (object so in rawSucs)
                        {
                            var sd = so as Dictionary<string, object>;
                            if (sd != null) sucs.Add(sd);
                        }
                    }
                    if (sucs.Count == 0 && _localDb != null && _localDb.ContainsKey("sucursales"))
                    {
                        var fb = _localDb["sucursales"] as IEnumerable;
                        if (fb != null)
                        {
                            foreach (object so in fb)
                            {
                                var sd = so as Dictionary<string, object>;
                                if (sd != null) sucs.Add(sd);
                            }
                        }
                    }
                    if (sucs.Count > 0)
                    {
                        foreach (var s in sucs)
                        {
                            string sid = Str(s, "id", "");
                            string snm = Str(s, "nombre", "");
                            string snorm = NormalizeNameKey(snm);
                            if ((!string.IsNullOrEmpty(reqId) && string.Equals(sid, reqId, StringComparison.OrdinalIgnoreCase))
                                || (!string.IsNullOrEmpty(reqNorm) && snorm == reqNorm))
                            {
                                matchedSuc = s;
                                break;
                            }
                        }
                        if (matchedSuc == null && !string.IsNullOrEmpty(reqNorm))
                        {
                            // Match por número de sucursal o subcadena
                            foreach (var s in sucs)
                            {
                                string snorm = NormalizeNameKey(Str(s, "nombre", ""));
                                if (!string.IsNullOrEmpty(snorm) && (snorm.Contains(reqNorm) || reqNorm.Contains(snorm)))
                                {
                                    matchedSuc = s;
                                    break;
                                }
                            }
                        }
                        if (matchedSuc == null && !string.IsNullOrEmpty(reqNorm))
                        {
                            // Match por dígito (ej: "Sucursal 3 — Sur" vs "Suc. 3")
                            string reqDigits = "";
                            foreach (char ch in reqNorm) if (char.IsDigit(ch)) reqDigits += ch;
                            if (!string.IsNullOrEmpty(reqDigits))
                            {
                                foreach (var s in sucs)
                                {
                                    string snorm = NormalizeNameKey(Str(s, "nombre", ""));
                                    string sDigits = "";
                                    foreach (char ch in snorm) if (char.IsDigit(ch)) sDigits += ch;
                                    if (sDigits == reqDigits)
                                    {
                                        matchedSuc = s;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }

                if (matchedSuc == null)
                {
                    WriteHttpJson(stream, 200, new { ok = false, matched = false, error = "No se encontró la sucursal en Interpases: " + reqBranch });
                    return;
                }

                _session = new InterpasesActiveSession
                {
                    id = Str(matchedSuc, "id", ""),
                    nombre = Str(matchedSuc, "nombre", reqBranch),
                    rol = Str(matchedSuc, "rol", "SUCURSAL"),
                    pin = Str(matchedSuc, "pin", "")
                };
                _sessionVersion++;
                SaveSession();
                _firstPollDone = false;
                _notifiedIds.Clear();

                Dictionary<string, object> fastSnap = null;
                lock (_dbLock)
                {
                    var src = !string.IsNullOrWhiteSpace(_settings.appsScriptUrl) ? _cloudCache : _localDb;
                    if (src != null && src.ContainsKey("catalogo"))
                    {
                        fastSnap = new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "usuario", new Dictionary<string, object>
                                {
                                    { "id", _session.id }, { "nombre", _session.nombre }, { "rol", _session.rol },
                                    { "esProduccion", Bool(matchedSuc, "esProduccion") }
                                }
                            },
                            { "config", src.ContainsKey("config") ? src["config"] : new Dictionary<string, object>() },
                            { "sucursales", src.ContainsKey("sucursales") ? src["sucursales"] : new object[0] },
                            { "cajeros", src.ContainsKey("cajeros") ? src["cajeros"] : new object[0] },
                            { "preciosSucursal", src.ContainsKey("preciosSucursal") ? src["preciosSucursal"] : new Dictionary<string, object>() },
                            { "catalogo", src["catalogo"] },
                            { "interpases", src.ContainsKey("interpases") ? src["interpases"] : new object[0] }
                        };
                    }
                }

                WriteHttpJson(stream, 200, new { ok = true, matched = true, session = _session, sessionVersion = _sessionVersion, fastState = fastSnap });
                return;
            }
            if (path == "/api/host/print" && method == "POST")
            {
                var payload = _json.Deserialize<Dictionary<string, object>>(bodyText);
                string empresa = Str(payload, "empresa", "Mi Empresa");
                var empresaInfo = payload.ContainsKey("empresaInfo") ? payload["empresaInfo"] as Dictionary<string, object> : null;
                var interpase = payload["interpase"] as Dictionary<string, object>;
                InterpasesPrinterEngine.PrintOriginalAndCopy(_settings, empresa, empresaInfo, interpase);
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/test-print" && method == "POST")
            {
                var payload = string.IsNullOrWhiteSpace(bodyText) ? new Dictionary<string, object>() : _json.Deserialize<Dictionary<string, object>>(bodyText);
                string empresa = Str(payload, "empresa", "Mi Empresa");
                var empresaInfo = payload.ContainsKey("empresaInfo") ? payload["empresaInfo"] as Dictionary<string, object> : null;
                var sample = new Dictionary<string, object>
                {
                    { "id", "PRUEBA-0001" },
                    { "tipo", "SUCURSAL" },
                    { "sector", "CARNE" },
                    { "cajero", "Cajero 1" },
                    { "estado", "ENVIADO" },
                    { "fechaCreacion", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                    { "origenNombre", "Casa Central" },
                    { "destinoNombre", "Sucursal 2" },
                    { "totalEnviado", 143750.0 },
                    { "totalKgEnviado", 8.250 },
                    { "totalUnidEnviado", 2 },
                    { "totalDevuelto", 0.0 },
                    { "totalKgDevuelto", 0.0 },
                    { "totalUnidDevuelto", 0 },
                    { "observaciones", "Prueba de anchos, precios altos y corte automático" },
                    { "itemsEnviados", new object[]
                        {
                            new Dictionary<string, object> { { "nombre","LOMO LISO" }, { "unidad","KG" }, { "cantidad",8.250 }, { "precioUnitario",16500.0 }, { "subtotal",136125.0 } },
                            new Dictionary<string, object> { { "nombre","YERBA MATE TARAGUI ROJA 500G" }, { "unidad","UN" }, { "cantidad",2 }, { "precioUnitario",3812.5 }, { "subtotal",7625.0 } }
                        }
                    },
                    { "itemsDevueltos", new object[0] }
                };
                InterpasesPrinterEngine.PrintOriginalAndCopy(_settings, empresa, empresaInfo, sample);
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/host/test-notify" && method == "POST")
            {
                PlayNotificationSound();
                if (_notify != null) _notify("Nuevo Interpase INT-00099 (Prueba)", "Desde: Casa Central\n3 artículos · $ 32.500,00\nHacé clic aquí para abrir.", ToolTipIcon.Info);
                WriteHttpJson(stream, 200, new { ok = true });
                return;
            }
            if (path == "/api/rpc" && method == "POST")
            {
                var req = _json.Deserialize<Dictionary<string, object>>(bodyText);
                string action = Str(req, "action");
                var argsList = new List<object>();
                if (req != null && req.ContainsKey("args") && req["args"] is IEnumerable && !(req["args"] is string))
                {
                    foreach (var a in (IEnumerable)req["args"]) argsList.Add(a);
                }
                object[] args = argsList.ToArray();

                object result;
                if (!string.IsNullOrWhiteSpace(_settings.appsScriptUrl))
                {
                    if (action == "getPublicBootstrap" && _cloudCache != null && (_cloudCache.ContainsKey("sucursalesPublicas") || _cloudCache.ContainsKey("sucursales")))
                    {
                        object pubSucs = _cloudCache.ContainsKey("sucursalesPublicas")
                            ? _cloudCache["sucursalesPublicas"]
                            : ConvertList(_cloudCache["sucursales"]).Where(s => Bool(s, "activa")).Select(s => new Dictionary<string, object>
                            {
                                { "id", Str(s, "id") }, { "nombre", Str(s, "nombre") },
                                { "esProduccion", Bool(s, "esProduccion") }, { "rol", Str(s, "rol") }, { "activa", true }
                            }).ToList();
                        result = new Dictionary<string, object>
                        {
                            { "config", _cloudCache.ContainsKey("config") ? _cloudCache["config"] : new Dictionary<string, object>() },
                            { "sucursales", pubSucs }
                        };
                        Task.Run(() => WarmCloudCacheAsync());
                    }
                    else
                    {
                        var cloudRes = await ForwardToAppsScriptAsync(action, args);
                        result = cloudRes;
                        if (cloudRes != null && (action == "loginSucursal" || action == "refrescarDatos") && Bool(cloudRes, "ok"))
                        {
                            SaveCloudCache(cloudRes);
                        }
                        else if (cloudRes != null && action == "crearInterpase" && Bool(cloudRes, "ok") && cloudRes.ContainsKey("interpase") && _cloudCache != null)
                        {
                            lock (_dbLock)
                            {
                                var curInts = ConvertList(_cloudCache.ContainsKey("interpases") ? _cloudCache["interpases"] : null);
                                var ni = cloudRes["interpase"] as Dictionary<string, object>;
                                if (ni != null) { curInts.Insert(0, ni); _cloudCache["interpases"] = curInts.ToArray(); }
                            }
                        }
                    }
                }
                else
                {
                    result = ExecuteLocalRpc(action, args);
                }
                WriteHttpJson(stream, 200, result);
                return;
            }

            WriteHttpResponse(stream, 404, "Not found", "text/plain");
        }

        private void WriteHttpJson(NetworkStream stream, int code, object obj)
        {
            WriteHttpResponse(stream, code, _json.Serialize(obj), "application/json; charset=utf-8");
        }

        private static string NormalizeNameKey(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string norm = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (char ch in norm)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }
            return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        private void WriteHttpResponse(NetworkStream stream, int code, string body, string contentType)
        {
            byte[] data = Encoding.UTF8.GetBytes(body ?? "");
            string statusText = code == 200 ? "OK" : "Not Found";
            string headers = string.Format(
                "HTTP/1.1 {0} {1}\r\nContent-Type: {2}\r\nContent-Length: {3}\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n",
                code, statusText, contentType, data.Length);
            byte[] hBytes = Encoding.ASCII.GetBytes(headers);
            stream.Write(hBytes, 0, hBytes.Length);
            stream.Write(data, 0, data.Length);
            stream.Flush();
        }

        private async Task<Dictionary<string, object>> ForwardToAppsScriptAsync(string action, object[] args)
        {
            string url = _settings.appsScriptUrl.Trim();
            string jsonBody = _json.Serialize(new { action = action, args = args });
            var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            var resp = await _httpNoRedirect.PostAsync(url, content);

            string text;
            int code = (int)resp.StatusCode;
            if (code >= 300 && code < 400 && resp.Headers.Location != null)
            {
                string loc = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location.AbsoluteUri
                    : new Uri(new Uri(url), resp.Headers.Location).AbsoluteUri;
                if (loc.IndexOf("accounts.google.com", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    throw new Exception("Google Apps Script pidió iniciar sesión. Verificá que el acceso sea 'Cualquier persona'.");
                }
                var getResp = await _http.GetAsync(loc);
                text = await getResp.Content.ReadAsStringAsync();
            }
            else
            {
                text = await resp.Content.ReadAsStringAsync();
            }

            if (text.TrimStart().StartsWith("<"))
            {
                string plain = System.Text.RegularExpressions.Regex.Replace(text, "<script[\\s\\S]*?</script>|<style[\\s\\S]*?</style>|<[^>]+>", " ");
                plain = System.Text.RegularExpressions.Regex.Replace(plain, "\\s+", " ").Trim();
                throw new Exception("Respuesta HTML de Google Apps Script: " + (plain.Length > 220 ? plain.Substring(0, 220) : plain));
            }
            return _json.Deserialize<Dictionary<string, object>>(text);
        }

        private object ExecuteLocalRpc(string action, object[] args)
        {
            lock (_dbLock)
            {
                var cfg = (Dictionary<string, object>)_localDb["config"];
                var sucs = ConvertList(_localDb["sucursales"]);
                var cajs = _localDb.ContainsKey("cajeros") ? ConvertList(_localDb["cajeros"]) : ConvertList(DefaultCajeros());
                var preciosSuc = (_localDb.ContainsKey("preciosSucursal") ? _localDb["preciosSucursal"] as Dictionary<string, object> : null) ?? new Dictionary<string, object>();
                _localDb["preciosSucursal"] = preciosSuc;
                var cat = ConvertList(_localDb["catalogo"]);
                var ints = ConvertList(_localDb["interpases"]);

                Action<string, string, double> setPrecioSuc = (sId, cod, pr) =>
                {
                    if (string.IsNullOrEmpty(sId) || string.IsNullOrEmpty(cod)) return;
                    var mapa = preciosSuc.ContainsKey(sId) ? preciosSuc[sId] as Dictionary<string, object> : null;
                    if (mapa == null) { mapa = new Dictionary<string, object>(); preciosSuc[sId] = mapa; }
                    mapa[cod] = Math.Round(pr, 2);
                };

                if (action == "getPublicBootstrap")
                {
                    var pub = sucs.Where(s => Bool(s, "activa")).Select(s => new Dictionary<string, object>
                    {
                        { "id", Str(s, "id") }, { "nombre", Str(s, "nombre") },
                        { "esProduccion", Bool(s, "esProduccion") }, { "rol", Str(s, "rol") }, { "activa", true }
                    }).ToList();
                    return new Dictionary<string, object> { { "config", cfg }, { "sucursales", pub } };
                }

                if (action == "loginSucursal")
                {
                    string id = Convert.ToString(args[0] ?? "");
                    string pin = Convert.ToString(args[1] ?? "").Trim();
                    var found = sucs.FirstOrDefault(s => Str(s, "id") == id && Bool(s, "activa"));
                    if (found == null) return new { ok = false, error = "Sucursal no encontrada." };
                    if (Str(found, "pin") != pin) return new { ok = false, error = "PIN incorrecto." };
                    bool isAdmin = Str(found, "rol") == "ADMIN";
                    var sucsOut = sucs.Select(s => new Dictionary<string, object>
                    {
                        { "id", Str(s, "id") }, { "nombre", Str(s, "nombre") },
                        { "esProduccion", Bool(s, "esProduccion") }, { "rol", Str(s, "rol") },
                        { "activa", Bool(s, "activa") }, { "pin", isAdmin ? Str(s, "pin") : "" }
                    }).ToList();
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "usuario", new Dictionary<string, object>
                            {
                                { "id", Str(found, "id") }, { "nombre", Str(found, "nombre") },
                                { "esProduccion", Bool(found, "esProduccion") }, { "rol", Str(found, "rol") }
                            }
                        },
                        { "config", cfg }, { "sucursales", sucsOut }, { "cajeros", cajs }, { "preciosSucursal", preciosSuc }, { "catalogo", cat }, { "interpases", ints }
                    };
                }

                if (action == "refrescarDatos")
                {
                    bool isAdmin = Convert.ToString(args.Length > 0 ? args[0] : "") == "ADMIN";
                    var sucsOut = sucs.Select(s => new Dictionary<string, object>
                    {
                        { "id", Str(s, "id") }, { "nombre", Str(s, "nombre") },
                        { "esProduccion", Bool(s, "esProduccion") }, { "rol", Str(s, "rol") },
                        { "activa", Bool(s, "activa") }, { "pin", isAdmin ? Str(s, "pin") : "" }
                    }).ToList();
                    return new Dictionary<string, object> { { "ok", true }, { "config", cfg }, { "sucursales", sucsOut }, { "cajeros", cajs }, { "preciosSucursal", preciosSuc }, { "catalogo", cat }, { "interpases", ints } };
                }

                if (action == "crearInterpase")
                {
                    var p = (Dictionary<string, object>)args[0];
                    string tipo = Str(p, "tipo", "SUCURSAL").ToUpper();
                    bool isProd = tipo == "PRODUCCION";
                    var orig = sucs.First(s => Str(s, "id") == Str(p, "origenId"));
                    var dest = sucs.First(s => Str(s, "id") == Str(p, "destinoId"));

                    int seq = (int)Num(cfg, isProd ? "nextProd" : "nextSuc", 1);
                    cfg[isProd ? "nextProd" : "nextSuc"] = seq + 1;
                    string id = (isProd ? "PROD-" : "INT-") + seq.ToString("D5");

                    double tot = 0, kg = 0, un = 0;
                    var cleanItems = new List<Dictionary<string, object>>();
                    foreach (var it in ConvertList(p["items"]))
                    {
                        string u = Str(it, "unidad", "UN").ToUpper() == "KG" ? "KG" : "UN";
                        double c = Math.Round(Num(it, "cantidad"), 3);
                        double pr = Math.Round(Num(it, "precioUnitario"), 2);
                        double sub = Math.Round(c * pr, 2);
                        tot = Math.Round(tot + sub, 2);
                        if (u == "KG") kg = Math.Round(kg + c, 3); else un = Math.Round(un + c, 3);
                        string ci = Str(it, "codigoInterno");
                        if (!string.IsNullOrEmpty(ci) && pr > 0) setPrecioSuc(Str(orig, "id"), ci, pr);
                        cleanItems.Add(new Dictionary<string, object>
                        {
                            { "codigoInterno", ci }, { "codigoBarras", Str(it, "codigoBarras") },
                            { "nombre", Str(it, "nombre") }, { "rubro", Str(it, "rubro", "ALMACEN") },
                            { "unidad", u }, { "cantidad", c }, { "precioUnitario", pr }, { "subtotal", sub }
                        });
                    }

                    var nuevo = new Dictionary<string, object>
                    {
                        { "id", id }, { "fechaCreacion", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                        { "tipo", tipo }, { "sector", Str(p, "sector", "GENERAL").ToUpper() },
                        { "cajero", Str(p, "cajero") },
                        { "origenId", Str(orig, "id") }, { "origenNombre", Str(orig, "nombre") },
                        { "destinoId", Str(dest, "id") }, { "destinoNombre", Str(dest, "nombre") },
                        { "estado", isProd ? "EN_PRODUCCION" : "ENVIADO" },
                        { "totalEnviado", tot }, { "totalKgEnviado", kg }, { "totalUnidEnviado", un },
                        { "totalDevuelto", 0.0 }, { "totalKgDevuelto", 0.0 }, { "totalUnidDevuelto", 0.0 },
                        { "fechaRecepcion", "" }, { "recibidoPor", "" }, { "observaciones", Str(p, "observaciones") },
                        { "impreso", !isProd }, { "itemsEnviados", cleanItems.ToArray() }, { "itemsDevueltos", new object[0] }
                    };
                    ints.Insert(0, nuevo);
                    _localDb["interpases"] = ints.ToArray();
                    _localDb["catalogo"] = cat.ToArray();
                    SaveLocalDb();
                    return new Dictionary<string, object> { { "ok", true }, { "interpase", nuevo } };
                }

                if (action == "confirmarRecepcion")
                {
                    string id = Convert.ToString(args[0]);
                    string recPor = Convert.ToString(args[1] ?? "");
                    string obs = Convert.ToString(args[2] ?? "").Trim();
                    var it = ints.First(x => Str(x, "id") == id);
                    string f = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    it["estado"] = "RECIBIDO";
                    it["fechaRecepcion"] = f;
                    it["recibidoPor"] = recPor;
                    if (!string.IsNullOrEmpty(obs))
                    {
                        string prev = Str(it, "observaciones");
                        it["observaciones"] = string.IsNullOrEmpty(prev) ? "Recepción: " + obs : prev + " | Recepción: " + obs;
                    }
                    _localDb["interpases"] = ints.ToArray();
                    SaveLocalDb();
                    return new { ok = true, fechaRecepcion = f, observaciones = Str(it, "observaciones") };
                }

                if (action == "completarProduccion")
                {
                    string id = Convert.ToString(args[0]);
                    var devIn = ConvertList(args[1]);
                    string recPor = Convert.ToString(args[2] ?? "");
                    string obs = Convert.ToString(args[3] ?? "").Trim();
                    var it = ints.First(x => Str(x, "id") == id);

                    double tot = 0, kg = 0, un = 0;
                    var cleanDev = new List<Dictionary<string, object>>();
                    foreach (var d in devIn)
                    {
                        string u = Str(d, "unidad", "UN").ToUpper() == "KG" ? "KG" : "UN";
                        double c = Math.Round(Num(d, "cantidad"), 3);
                        double pr = Math.Round(Num(d, "precioUnitario"), 2);
                        double sub = Math.Round(c * pr, 2);
                        tot = Math.Round(tot + sub, 2);
                        if (u == "KG") kg = Math.Round(kg + c, 3); else un = Math.Round(un + c, 3);
                        string ci = Str(d, "codigoInterno");
                        if (!string.IsNullOrEmpty(ci) && pr > 0) setPrecioSuc(Str(it, "origenId"), ci, pr);
                        cleanDev.Add(new Dictionary<string, object>
                        {
                            { "codigoInterno", ci }, { "codigoBarras", Str(d, "codigoBarras") },
                            { "nombre", Str(d, "nombre") }, { "rubro", Str(d, "rubro", "ALMACEN") },
                            { "unidad", u }, { "cantidad", c }, { "precioUnitario", pr }, { "subtotal", sub }
                        });
                    }
                    it["estado"] = "COMPLETADO";
                    it["itemsDevueltos"] = cleanDev.ToArray();
                    it["totalDevuelto"] = tot; it["totalKgDevuelto"] = kg; it["totalUnidDevuelto"] = un;
                    it["fechaRecepcion"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    it["recibidoPor"] = recPor; it["impreso"] = true;
                    if (!string.IsNullOrEmpty(obs))
                    {
                        string prev = Str(it, "observaciones");
                        it["observaciones"] = string.IsNullOrEmpty(prev) ? "Producción: " + obs : prev + " | Producción: " + obs;
                    }
                    _localDb["interpases"] = ints.ToArray();
                    _localDb["catalogo"] = cat.ToArray();
                    SaveLocalDb();
                    return new Dictionary<string, object> { { "ok", true }, { "interpase", it } };
                }

                if (action == "anularInterpase")
                {
                    string id = Convert.ToString(args[0]);
                    string mot = Convert.ToString(args[1] ?? "");
                    string usr = Convert.ToString(args[2] ?? "Admin");
                    var it = ints.First(x => Str(x, "id") == id);
                    it["estado"] = "ANULADO";
                    string nota = "ANULADO por " + usr + (string.IsNullOrEmpty(mot) ? "" : ": " + mot);
                    string prev = Str(it, "observaciones");
                    it["observaciones"] = string.IsNullOrEmpty(prev) ? nota : prev + " | " + nota;
                    _localDb["interpases"] = ints.ToArray();
                    SaveLocalDb();
                    return new { ok = true };
                }

                if (action == "actualizarProductoPesable")
                {
                    string cod = Convert.ToString(args[0]);
                    bool val = Convert.ToBoolean(args[1]);
                    var p = cat.FirstOrDefault(x => Str(x, "codigoInterno") == cod);
                    if (p != null) { p["esPesable"] = val; _localDb["catalogo"] = cat.ToArray(); SaveLocalDb(); }
                    return new { ok = true };
                }

                if (action == "guardarProducto")
                {
                    var p = (Dictionary<string, object>)args[0];
                    string rubro = Str(p, "rubro", "ALMACEN").ToUpper();
                    string pref = rubro == "CARNE" ? "C" : rubro == "FIAMBRE" ? "F" : rubro == "VERDURA" ? "V" : rubro == "PANADERIA" ? "P" : "A";
                    string cod = pref + (cat.Count + 1).ToString("D4");
                    var nuevo = new Dictionary<string, object>
                    {
                        { "codigoInterno", cod }, { "codigoBarras", Str(p, "codigoBarras") },
                        { "nombre", Str(p, "nombre").ToUpper() }, { "rubro", rubro },
                        { "esPesable", Bool(p, "esPesable") }, { "precioUltimo", 0.0 }
                    };
                    cat.Add(nuevo);
                    _localDb["catalogo"] = cat.ToArray();
                    SaveLocalDb();
                    return new Dictionary<string, object> { { "ok", true }, { "producto", nuevo } };
                }

                if (action == "actualizarPrecioProducto")
                {
                    string sId = Convert.ToString(args[0] ?? "").Trim();
                    string cod = Convert.ToString(args[1] ?? "").Trim();
                    double pr = Math.Round(Convert.ToDouble(args[2], CultureInfo.InvariantCulture), 2);
                    setPrecioSuc(sId, cod, pr);
                    SaveLocalDb();
                    return new { ok = true };
                }

                if (action == "aumentarPreciosRubro")
                {
                    string sId = Convert.ToString(args[0] ?? "").Trim();
                    string target = Convert.ToString(args[1] ?? "TODOS").ToUpper();
                    double pct = Convert.ToDouble(args[2], CultureInfo.InvariantCulture);
                    double factor = 1.0 + (pct / 100.0);
                    int count = 0;
                    var mapa = preciosSuc.ContainsKey(sId) ? preciosSuc[sId] as Dictionary<string, object> : null;
                    if (mapa != null)
                    {
                        var rubroByCod = new Dictionary<string, string>();
                        foreach (var p in cat) rubroByCod[Str(p, "codigoInterno")] = Str(p, "rubro").ToUpper();
                        foreach (var k in mapa.Keys.ToList())
                        {
                            double pr = Convert.ToDouble(mapa[k], CultureInfo.InvariantCulture);
                            string r = rubroByCod.ContainsKey(k) ? rubroByCod[k] : "ALMACEN";
                            if (pr > 0 && (target == "TODOS" || r == target))
                            {
                                mapa[k] = Math.Round(pr * factor);
                                count++;
                            }
                        }
                        SaveLocalDb();
                    }
                    return new Dictionary<string, object> { { "ok", true }, { "modificados", count }, { "preciosSucursal", preciosSuc } };
                }

                if (action == "copiarPreciosSucursal")
                {
                    string srcId = Convert.ToString(args[0] ?? "").Trim();
                    string dstId = Convert.ToString(args[1] ?? "").Trim();
                    int copied = 0;
                    var srcMap = preciosSuc.ContainsKey(srcId) ? preciosSuc[srcId] as Dictionary<string, object> : null;
                    if (srcMap != null && !string.IsNullOrEmpty(dstId))
                    {
                        foreach (var kv in srcMap)
                        {
                            double pr = Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture);
                            if (pr > 0) { setPrecioSuc(dstId, kv.Key, pr); copied++; }
                        }
                        SaveLocalDb();
                    }
                    return new Dictionary<string, object> { { "ok", true }, { "copiados", copied }, { "preciosSucursal", preciosSuc } };
                }

                if (action == "guardarCajero")
                {
                    var c = (Dictionary<string, object>)args[0];
                    string id = Str(c, "id");
                    string nombre = Str(c, "nombre").Trim();
                    string sucursalId = Str(c, "sucursalId").Trim();
                    bool activo = Bool(c, "activo", true);
                    if (string.IsNullOrEmpty(nombre)) throw new Exception("Nombre de cajero obligatorio.");
                    Dictionary<string, object> saved = null;
                    if (!string.IsNullOrEmpty(id))
                    {
                        saved = cajs.FirstOrDefault(x => Str(x, "id") == id);
                        if (saved != null)
                        {
                            saved["nombre"] = nombre;
                            saved["activo"] = activo;
                            if (!string.IsNullOrEmpty(sucursalId)) saved["sucursalId"] = sucursalId;
                        }
                    }
                    if (saved == null)
                    {
                        string nid = "CAJ-" + (cajs.Count + 1).ToString("D2");
                        saved = new Dictionary<string, object> { { "id", nid }, { "nombre", nombre }, { "activo", activo }, { "sucursalId", sucursalId } };
                        cajs.Add(saved);
                    }
                    _localDb["cajeros"] = cajs.ToArray();
                    SaveLocalDb();
                    return new Dictionary<string, object> { { "ok", true }, { "cajero", saved }, { "cajeros", cajs } };
                }

                if (action == "actualizarCajeroInterpase")
                {
                    string id = Convert.ToString(args[0]);
                    string caj = Convert.ToString(args[1] ?? "").Trim();
                    var it = ints.FirstOrDefault(x => Str(x, "id") == id);
                    if (it != null) { it["cajero"] = caj; _localDb["interpases"] = ints.ToArray(); SaveLocalDb(); }
                    return new { ok = true };
                }

                if (action == "guardarSucursal")
                {
                    var s = (Dictionary<string, object>)args[0];
                    string id = Str(s, "id");
                    if (!string.IsNullOrEmpty(id))
                    {
                        var ex = sucs.FirstOrDefault(x => Str(x, "id") == id);
                        if (ex != null)
                        {
                            ex["nombre"] = Str(s, "nombre"); ex["esProduccion"] = Bool(s, "esProduccion");
                            ex["rol"] = Str(s, "rol", "SUCURSAL"); ex["pin"] = Str(s, "pin"); ex["activa"] = Bool(s, "activa", true);
                        }
                    }
                    else
                    {
                        string nid = "SUC-" + (sucs.Count + 1).ToString("D2");
                        sucs.Add(new Dictionary<string, object>
                        {
                            { "id", nid }, { "nombre", Str(s, "nombre") }, { "esProduccion", Bool(s, "esProduccion") },
                            { "rol", Str(s, "rol", "SUCURSAL") }, { "pin", Str(s, "pin") }, { "activa", Bool(s, "activa", true) }
                        });
                    }
                    _localDb["sucursales"] = sucs.ToArray();
                    SaveLocalDb();
                    return new { ok = true };
                }

                if (action == "guardarConfiguracion")
                {
                    var c = (Dictionary<string, object>)args[0];
                    foreach (var kv in c) cfg[kv.Key] = kv.Value;
                    SaveLocalDb();
                    return new { ok = true };
                }

                if (action == "sincronizarDesdeExcelDrive")
                {
                    return new { ok = false, error = "Para sincronizar con Google Drive, pegá primero la URL de Google Apps Script en Configuración." };
                }

                throw new Exception("Acción desconocida: " + action);
            }
        }

        public static List<Dictionary<string, object>> ConvertList(object obj)
        {
            var res = new List<Dictionary<string, object>>();
            var arr = obj as object[];
            if (arr != null)
            {
                foreach (var o in arr)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null) res.Add(d);
                }
                return res;
            }
            var en = obj as IEnumerable;
            if (en != null && !(obj is string))
            {
                foreach (var o in en)
                {
                    var d = o as Dictionary<string, object>;
                    if (d != null) res.Add(d);
                }
            }
            return res;
        }

        public static string Str(Dictionary<string, object> d, string k, string def = "")
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            return Convert.ToString(d[k]);
        }

        public static double Num(Dictionary<string, object> d, string k, double def = 0)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToDouble(d[k], CultureInfo.InvariantCulture); } catch { return def; }
        }

        public static bool Bool(Dictionary<string, object> d, string k, bool def = false)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return def;
            try { return Convert.ToBoolean(d[k]); } catch { return def; }
        }
    }

    // Pestaña flotante fina (22x92 px) para acceso rápido a Interpases + atajo Ctrl+Alt+I
    public class QuickTabForm : Form
    {
        private readonly Action _onToggle;
        private int _badgeCount = 0;
        private bool _panelOpen = false;
        private bool _dragging = false;
        private bool _moved = false;
        private int _dragStartY = 0;
        private int _formStartY = 0;

        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 9001;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint VK_I = 0x49;

        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public QuickTabForm(Action onToggle)
        {
            _onToggle = onToggle;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            MinimumSize = new Size(1, 1);
            MaximumSize = new Size(24, 96);
            Size = new Size(22, 92);
            Cursor = Cursors.Hand;
            BackColor = Color.FromArgb(67, 56, 202);
            Opacity = 0.90;

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(wa.Right - Width, wa.Top + (wa.Height - Height) / 2);

            var tip = new ToolTip();
            tip.SetToolTip(this, "Interpase rápido (1 clic abre / 1 clic guarda · Ctrl+Alt+I)");

            MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    _dragging = true;
                    _moved = false;
                    _dragStartY = Cursor.Position.Y;
                    _formStartY = Top;
                }
            };
            MouseMove += (s, e) =>
            {
                if (_dragging)
                {
                    int dy = Cursor.Position.Y - _dragStartY;
                    if (Math.Abs(dy) > 5) _moved = true;
                    Rectangle w = Screen.PrimaryScreen.WorkingArea;
                    int ny = Math.Max(w.Top + 10, Math.Min(w.Bottom - Height - 10, _formStartY + dy));
                    Top = ny;
                }
            };
            MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    bool wasClick = !_moved;
                    _dragging = false;
                    if (wasClick && _onToggle != null) _onToggle();
                }
            };
            MouseEnter += (s, e) => { Opacity = 1.0; Invalidate(); };
            MouseLeave += (s, e) => { Opacity = 0.88; Invalidate(); };
        }

        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            base.SetBoundsCore(x, y, Math.Min(width, 22), Math.Min(height, 92), specified);
        }

        public void SetPanelOpen(bool open, int panelWidth)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetPanelOpen(open, panelWidth))); return; }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int targetX = open ? Math.Max(0, wa.Right - panelWidth - Width) : (wa.Right - Width);
            if (_panelOpen != open || Left != targetX)
            {
                _panelOpen = open;
                Left = targetX;
                TopMost = true;
                Invalidate();
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { RegisterHotKey(Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT, VK_I); } catch { }
            try
            {
                var path = new GraphicsPath();
                int r = 12;
                path.AddArc(0, 0, r, r, 180, 90);
                path.AddLine(r, 0, Width, 0);
                path.AddLine(Width, 0, Width, Height);
                path.AddLine(Width, Height, r, Height);
                path.AddArc(0, Height - r, r, r, 90, 90);
                path.CloseFigure();
                Region = new Region(path);
            }
            catch { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
            {
                if (_onToggle != null) _onToggle();
            }
            base.WndProc(ref m);
        }

        public void SetBadgeCount(int count)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetBadgeCount(count))); return; }
            if (_badgeCount != count)
            {
                _badgeCount = count;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Color cTop = _panelOpen ? Color.FromArgb(30, 41, 59) : Color.FromArgb(79, 70, 229);
            Color cBot = _panelOpen ? Color.FromArgb(15, 23, 42) : Color.FromArgb(49, 46, 129);
            using (var br = new LinearGradientBrush(ClientRectangle, cTop, cBot, 90f))
                g.FillRectangle(br, ClientRectangle);

            if (_badgeCount > 0 && !_panelOpen)
            {
                using (var red = new SolidBrush(Color.FromArgb(225, 29, 72)))
                    g.FillEllipse(red, 3, 6, 16, 16);
                using (var f = new Font("Segoe UI", 7.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(_badgeCount > 9 ? "9" : _badgeCount.ToString(), f, Brushes.White, new RectangleF(3, 6, 16, 16), sf);
            }
            else
            {
                string arrow = _panelOpen ? "▶" : "◀";
                using (var f = new Font("Segoe UI", 8.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center })
                    g.DrawString(arrow, f, _panelOpen ? Brushes.LightSkyBlue : Brushes.Gold, new RectangleF(0, 7, Width, 16), sf);
            }

            g.TranslateTransform(Width / 2f, Height / 2f + 10);
            g.RotateTransform(-90);
            using (var fTxt = new Font("Segoe UI", 7.2f, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(_panelOpen ? "OCULTAR" : "ENVÍO", fTxt, Brushes.White, new RectangleF(-32, -10, 64, 20), sf);
            }
        }
    }

    public static class InterpasesPrinterEngine
    {
        private static readonly CultureInfo ArCulture = new CultureInfo("es-AR");

        public static void PrintOriginalAndCopy(InterpasesPcSettings settings, string empresa, Dictionary<string, object> empresaInfo, Dictionary<string, object> interpase)
        {
            if (interpase == null) throw new Exception("Datos de interpase inválidos.");
            string tipo = InterpasesService.Str(interpase, "tipo", "SUCURSAL");
            string estado = InterpasesService.Str(interpase, "estado");
            if (tipo == "PRODUCCION" && estado == "EN_PRODUCCION")
                throw new Exception("No se puede imprimir un interpase de producción hasta cargar lo devuelto ya producido.");

            bool isA4 = string.Equals(settings.paperFormat, "A4", StringComparison.OrdinalIgnoreCase);
            string printerName = ResolvePrinterName(settings.printerName);

            PrintSingleCopy(printerName, isA4, empresa, empresaInfo, interpase, "ORIGINAL");
            if (!isA4 && settings.escPosCut) RawPrinterHelper.SendEscPosCut(printerName);

            Thread.Sleep(450);

            PrintSingleCopy(printerName, isA4, empresa, empresaInfo, interpase, "COPIA");
            if (!isA4 && settings.escPosCut) RawPrinterHelper.SendEscPosCut(printerName);
        }

        private static string ResolvePrinterName(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            var ps = new PrinterSettings();
            if (!ps.IsValid) throw new Exception("No hay una impresora instalada en Windows. Elegí una en Configuración.");
            return ps.PrinterName;
        }

        private static void PrintSingleCopy(string printerName, bool isA4, string empresa, Dictionary<string, object> empresaInfo, Dictionary<string, object> it, string etiqueta)
        {
            using (var doc = new PrintDocument())
            {
                doc.PrinterSettings.PrinterName = printerName;
                if (!doc.PrinterSettings.IsValid)
                    throw new Exception("Impresora no válida: " + printerName);

                doc.DocumentName = string.Format("Interpase {0} - {1}", InterpasesService.Str(it, "id"), etiqueta);
                doc.PrintController = new StandardPrintController();

                if (!isA4)
                {
                    int exactHeight = Measure80mmHeight(empresa, empresaInfo, it, etiqueta);
                    doc.DefaultPageSettings.PaperSize = new PaperSize("Ticket80mm", 280, Math.Max(260, exactHeight));
                    doc.DefaultPageSettings.Margins = new Margins(4, 4, 4, 4);
                    doc.PrintPage += (s, e) => Draw80mm(e.Graphics, e.PageBounds.Width, empresa, empresaInfo, it, etiqueta, false);
                }
                else
                {
                    doc.DefaultPageSettings.Margins = new Margins(45, 45, 40, 40);
                    doc.PrintPage += (s, e) => DrawA4(e.Graphics, e.MarginBounds, empresa, empresaInfo, it, etiqueta);
                }

                doc.Print();
            }
        }

        private static int Measure80mmHeight(string empresa, Dictionary<string, object> empresaInfo, Dictionary<string, object> it, string etiqueta)
        {
            using (var bmp = new Bitmap(280, 100))
            using (var g = Graphics.FromImage(bmp))
            {
                float finalY = Draw80mm(g, 280, empresa, empresaInfo, it, etiqueta, true);
                return (int)Math.Ceiling(finalY) + 12;
            }
        }

        private static string FmtMoney(double v) { return "$" + v.ToString("N2", ArCulture); }
        private static string FmtMoneyCompact(double v) { return (v % 1 == 0) ? ("$" + v.ToString("N0", ArCulture)) : ("$" + v.ToString("N2", ArCulture)); }
        private static string FmtQty(double v, string u) { return u == "KG" ? v.ToString("N3", ArCulture) : (v % 1 == 0 ? ((int)v).ToString() : v.ToString("N2", ArCulture)); }

        private static float Draw80mm(Graphics g, int pageWidth, string empresa, Dictionary<string, object> empresaInfo, Dictionary<string, object> it, string etiqueta, bool measureOnly)
        {
            float clipW = measureOnly ? 260f : g.VisibleClipBounds.Width;
            float maxSafe = (clipW > 180f && clipW < 320f) ? Math.Min(clipW, 260f) : Math.Min(pageWidth, 260f);
            float pad = 4f;
            float w = Math.Max(215f, maxSafe - 12f);
            float y = 4f;

            var fEmpresa = new Font("Arial", 12f, FontStyle.Bold);
            var fEmpSub = new Font("Arial", 8f, FontStyle.Regular);
            var fBanner = new Font("Arial", 11.5f, FontStyle.Bold);
            var fTitle = new Font("Arial", 10.5f, FontStyle.Bold);
            var fMeta = new Font("Arial", 9f, FontStyle.Bold);
            var fSec = new Font("Arial", 9.5f, FontStyle.Bold);
            var fProd = new Font("Arial", 9.5f, FontStyle.Bold);
            var fQty = new Font("Arial", 8.5f, FontStyle.Regular);
            var fSub = new Font("Arial", 9f, FontStyle.Bold);
            var fTotal = new Font("Arial", 11.5f, FontStyle.Bold);
            var fTotalSm = new Font("Arial", 9.5f, FontStyle.Bold);
            var fSmall = new Font("Arial", 8.2f, FontStyle.Bold);

            var sfCenter = new StringFormat { Alignment = StringAlignment.Center };
            var sfRight = new StringFormat { Alignment = StringAlignment.Far };
            var penSolid = new Pen(Color.Black, 1.4f);
            var penDash = new Pen(Color.Black, 1.0f) { DashStyle = DashStyle.Dash };

            var empSize = g.MeasureString(empresa.ToUpper(), fEmpresa, (int)w);
            g.DrawString(empresa.ToUpper(), fEmpresa, Brushes.Black, new RectangleF(pad, y, w, empSize.Height + 2), sfCenter);
            y += empSize.Height + 3;

            if (empresaInfo != null)
            {
                string dir = InterpasesService.Str(empresaInfo, "direccionEmpresa");
                string cuit = InterpasesService.Str(empresaInfo, "cuitEmpresa");
                string tel = InterpasesService.Str(empresaInfo, "telefonoEmpresa");
                var subParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(dir)) subParts.Add(dir);
                if (!string.IsNullOrWhiteSpace(tel)) subParts.Add("Tel: " + tel);
                if (!string.IsNullOrWhiteSpace(cuit)) subParts.Add("CUIT: " + cuit);
                if (subParts.Count > 0)
                {
                    string subTxt = string.Join(" · ", subParts);
                    var ss = g.MeasureString(subTxt, fEmpSub, (int)w);
                    g.DrawString(subTxt, fEmpSub, Brushes.Black, new RectangleF(pad, y, w, ss.Height + 2), sfCenter);
                    y += ss.Height + 4;
                }
            }

            string banTxt = "*** " + etiqueta + " ***";
            var banSz = g.MeasureString(banTxt, fBanner, (int)(w - 8f));
            float banH = Math.Max(24f, banSz.Height + 8f);
            g.FillRectangle(Brushes.Black, pad, y, w, banH);
            g.DrawString(banTxt, fBanner, Brushes.White, new RectangleF(pad + 4f, y + (banH - banSz.Height) / 2f, w - 8f, banSz.Height + 2f), sfCenter);
            y += banH + 5f;

            string id = InterpasesService.Str(it, "id");
            string tipo = InterpasesService.Str(it, "tipo", "SUCURSAL");
            string sector = InterpasesService.Str(it, "sector", "GENERAL");
            var idSz = g.MeasureString("INTERPASE " + id, fTitle, (int)w);
            g.DrawString("INTERPASE " + id, fTitle, Brushes.Black, new RectangleF(pad, y, w, idSz.Height + 2), sfCenter);
            y += idSz.Height + 2;
            string secLine = (tipo == "PRODUCCION" ? "PRODUCCIÓN" : "SUCURSALES") + " · SECTOR: " + sector;
            var secSz = g.MeasureString(secLine, fSmall, (int)w);
            g.DrawString(secLine, fSmall, Brushes.Black, new RectangleF(pad, y, w, secSz.Height + 2), sfCenter);
            y += secSz.Height + 4;

            g.DrawLine(penSolid, pad, y, pad + w, y);
            y += 5;

            Action<string, Font> drawWrap = (txt, fn) =>
            {
                var sz = g.MeasureString(txt, fn, (int)w);
                g.DrawString(txt, fn, Brushes.Black, new RectangleF(pad, y, w, sz.Height + 2));
                y += sz.Height + 2;
            };

            drawWrap("ORIGEN:  " + InterpasesService.Str(it, "origenNombre"), fMeta);
            drawWrap("DESTINO: " + InterpasesService.Str(it, "destinoNombre"), fMeta);
            string cajero = InterpasesService.Str(it, "cajero");
            if (!string.IsNullOrEmpty(cajero)) drawWrap("CAJERO:  " + cajero, fMeta);
            drawWrap("FECHA:   " + InterpasesService.Str(it, "fechaCreacion"), fSmall);
            string fRec = InterpasesService.Str(it, "fechaRecepcion");
            if (!string.IsNullOrEmpty(fRec)) drawWrap("CIERRE:  " + fRec, fSmall);
            y += 3;

            Action<string, List<Dictionary<string, object>>, double, double, double> drawBlock = (titulo, items, totM, totKg, totUn) =>
            {
                g.DrawLine(penSolid, pad, y, pad + w, y); y += 4;
                g.DrawString(titulo, fSec, Brushes.Black, new RectangleF(pad, y, w, 20), sfCenter); y += 20;
                g.DrawLine(penSolid, pad, y, pad + w, y); y += 5;

                foreach (var item in items)
                {
                    string nombre = InterpasesService.Str(item, "nombre");
                    string u = InterpasesService.Str(item, "unidad", "UN");
                    double c = InterpasesService.Num(item, "cantidad");
                    double pr = InterpasesService.Num(item, "precioUnitario");
                    double sub = InterpasesService.Num(item, "subtotal");

                    var ns = g.MeasureString(nombre, fProd, (int)w);
                    g.DrawString(nombre, fProd, Brushes.Black, new RectangleF(pad, y, w, ns.Height + 2));
                    y += ns.Height + 2;

                    string left = string.Format("{0} {1} x {2}", FmtQty(c, u), u, FmtMoneyCompact(pr));
                    string right = FmtMoney(sub);
                    float leftW = g.MeasureString(left, fQty).Width;
                    float rightW = g.MeasureString(right, fSub).Width;

                    if (leftW + rightW + 6f <= w)
                    {
                        g.DrawString(left, fQty, Brushes.Black, pad, y + 1);
                        g.DrawString(right, fSub, Brushes.Black, new RectangleF(pad, y, w, 20), sfRight);
                        y += 20;
                    }
                    else
                    {
                        g.DrawString(left, fQty, Brushes.Black, new RectangleF(pad, y, w, 18));
                        y += 17;
                        g.DrawString(right, fSub, Brushes.Black, new RectangleF(pad, y, w, 20), sfRight);
                        y += 20;
                    }

                    g.DrawLine(penDash, pad, y, pad + w, y);
                    y += 4;
                }

                g.DrawString(string.Format("KG/UN: {0:N3} kg | {1} un", totKg, totUn), fSmall, Brushes.Black, pad, y);
                y += 18;

                string totStr = FmtMoney(totM);
                Font useTotF = (g.MeasureString("TOTAL: " + totStr, fTotal).Width + 8f <= w) ? fTotal : fTotalSm;
                float tLblW = g.MeasureString("TOTAL:", useTotF).Width;
                float tValW = g.MeasureString(totStr, useTotF).Width;
                float tH = Math.Max(g.MeasureString("TOTAL:", useTotF).Height, g.MeasureString(totStr, useTotF).Height);
                if (tLblW + tValW + 8f <= w)
                {
                    g.DrawString("TOTAL:", useTotF, Brushes.Black, pad, y);
                    g.DrawString(totStr, useTotF, Brushes.Black, new RectangleF(pad, y, w, tH + 2f), sfRight);
                    y += tH + 5f;
                }
                else
                {
                    g.DrawString("TOTAL:", useTotF, Brushes.Black, pad, y);
                    y += tH + 1f;
                    g.DrawString(totStr, useTotF, Brushes.Black, new RectangleF(pad, y, w, tH + 2f), sfRight);
                    y += tH + 5f;
                }
            };

            drawBlock(
                tipo == "PRODUCCION" ? "ENVIADO A PRODUCCIÓN" : "DETALLE DE MERCADERÍA",
                InterpasesService.ConvertList(it.ContainsKey("itemsEnviados") ? it["itemsEnviados"] : null),
                InterpasesService.Num(it, "totalEnviado"),
                InterpasesService.Num(it, "totalKgEnviado"),
                InterpasesService.Num(it, "totalUnidEnviado")
            );

            var dev = InterpasesService.ConvertList(it.ContainsKey("itemsDevueltos") ? it["itemsDevueltos"] : null);
            if (tipo == "PRODUCCION" && dev.Count > 0)
            {
                y += 5;
                drawBlock(
                    "DEVUELTO YA PRODUCIDO",
                    dev,
                    InterpasesService.Num(it, "totalDevuelto"),
                    InterpasesService.Num(it, "totalKgDevuelto"),
                    InterpasesService.Num(it, "totalUnidDevuelto")
                );
            }

            string obs = InterpasesService.Str(it, "observaciones");
            if (!string.IsNullOrEmpty(obs)) drawWrap("OBS: " + obs, fSmall);

            y += 24;
            float half = (w - 14) / 2f;
            g.DrawLine(penSolid, pad, y, pad + half, y);
            g.DrawLine(penSolid, pad + half + 14, y, pad + w, y);
            y += 4;
            g.DrawString("Firma Entrega", fSmall, Brushes.Black, new RectangleF(pad, y, half, 18), sfCenter);
            g.DrawString("Firma Recibe", fSmall, Brushes.Black, new RectangleF(pad + half + 14, y, half, 18), sfCenter);
            y += 22;
            if (!measureOnly) g.DrawString("--- " + etiqueta + " ---", fSmall, Brushes.Black, new RectangleF(pad, y, w, 18), sfCenter);
            return y + 20f;
        }

        private static void DrawA4(Graphics g, Rectangle bounds, string empresa, Dictionary<string, object> empresaInfo, Dictionary<string, object> it, string etiqueta)
        {
            float x = bounds.Left;
            float w = bounds.Width;
            float y = bounds.Top;

            var fEmp = new Font("Arial", 20f, FontStyle.Bold);
            var fEmpSub = new Font("Arial", 10f, FontStyle.Regular);
            var fTag = new Font("Arial", 16f, FontStyle.Bold);
            var fNum = new Font("Arial", 14.5f, FontStyle.Bold);
            var fMeta = new Font("Arial", 12f, FontStyle.Bold);
            var fSec = new Font("Arial", 13f, FontStyle.Bold);
            var fTh = new Font("Arial", 11f, FontStyle.Bold);
            var fTd = new Font("Arial", 11f, FontStyle.Regular);
            var fTdB = new Font("Arial", 11f, FontStyle.Bold);
            var fTot = new Font("Arial", 15f, FontStyle.Bold);

            var sfRight = new StringFormat { Alignment = StringAlignment.Far };
            var sfCenter = new StringFormat { Alignment = StringAlignment.Center };
            var penThick = new Pen(Color.Black, 2f);
            var penThin = new Pen(Color.Gray, 0.8f);

            g.DrawString(empresa.ToUpper(), fEmp, Brushes.Black, x, y);
            g.FillRectangle(Brushes.Black, x + w - 170, y, 170, 36);
            g.DrawString(etiqueta, fTag, Brushes.White, new RectangleF(x + w - 170, y + 5, 170, 28), sfCenter);
            y += 34;

            if (empresaInfo != null)
            {
                var parts = new List<string>();
                string dir = InterpasesService.Str(empresaInfo, "direccionEmpresa");
                string tel = InterpasesService.Str(empresaInfo, "telefonoEmpresa");
                string cuit = InterpasesService.Str(empresaInfo, "cuitEmpresa");
                if (!string.IsNullOrWhiteSpace(dir)) parts.Add(dir);
                if (!string.IsNullOrWhiteSpace(tel)) parts.Add("Tel: " + tel);
                if (!string.IsNullOrWhiteSpace(cuit)) parts.Add("CUIT: " + cuit);
                if (parts.Count > 0)
                {
                    g.DrawString(string.Join("  ·  ", parts), fEmpSub, Brushes.Black, x, y);
                    y += 18;
                }
            }

            string id = InterpasesService.Str(it, "id");
            string tipo = InterpasesService.Str(it, "tipo", "SUCURSAL");
            string sector = InterpasesService.Str(it, "sector", "GENERAL");
            g.DrawString("INTERPASE N° " + id + "  ·  SECTOR: " + sector + (tipo == "PRODUCCION" ? "  (PRODUCCIÓN)" : ""), fNum, Brushes.Black, x, y + 4);
            y += 32;
            g.DrawLine(penThick, x, y, x + w, y);
            y += 10;

            g.DrawString("ORIGEN: " + InterpasesService.Str(it, "origenNombre"), fMeta, Brushes.Black, x, y);
            g.DrawString("FECHA: " + InterpasesService.Str(it, "fechaCreacion"), fMeta, Brushes.Black, new RectangleF(x, y, w, 24), sfRight);
            y += 25;
            g.DrawString("DESTINO: " + InterpasesService.Str(it, "destinoNombre"), fMeta, Brushes.Black, x, y);
            string fRec = InterpasesService.Str(it, "fechaRecepcion");
            if (!string.IsNullOrEmpty(fRec)) g.DrawString("CIERRE: " + fRec, fMeta, Brushes.Black, new RectangleF(x, y, w, 24), sfRight);
            y += 26;
            string cajeroA4 = InterpasesService.Str(it, "cajero");
            if (!string.IsNullOrEmpty(cajeroA4))
            {
                g.DrawString("CAJERO: " + cajeroA4, fMeta, Brushes.Black, x, y);
                y += 24;
            }
            y += 6;

            Action<string, List<Dictionary<string, object>>, double, double, double> drawTable = (titulo, items, totM, totKg, totUn) =>
            {
                g.FillRectangle(new SolidBrush(Color.FromArgb(235, 238, 245)), x, y, w, 28);
                g.DrawString(titulo, fSec, Brushes.Black, x + 8, y + 4);
                y += 34;

                g.DrawString("ARTÍCULO", fTh, Brushes.Black, x + 4, y);
                g.DrawString("CANTIDAD", fTh, Brushes.Black, new RectangleF(x + w - 350, y, 110, 24), sfRight);
                g.DrawString("P. UNIT", fTh, Brushes.Black, new RectangleF(x + w - 235, y, 110, 24), sfRight);
                g.DrawString("SUBTOTAL", fTh, Brushes.Black, new RectangleF(x + w - 120, y, 120, 24), sfRight);
                y += 24;
                g.DrawLine(penThick, x, y, x + w, y);
                y += 6;

                foreach (var item in items)
                {
                    string nombre = InterpasesService.Str(item, "nombre");
                    string u = InterpasesService.Str(item, "unidad", "UN");
                    double c = InterpasesService.Num(item, "cantidad");
                    double pr = InterpasesService.Num(item, "precioUnitario");
                    double sub = InterpasesService.Num(item, "subtotal");

                    g.DrawString(nombre, fTdB, Brushes.Black, new RectangleF(x + 4, y, w - 360, 26));
                    g.DrawString(FmtQty(c, u) + " " + u, fTdB, Brushes.Black, new RectangleF(x + w - 350, y, 110, 26), sfRight);
                    g.DrawString(FmtMoney(pr), fTd, Brushes.Black, new RectangleF(x + w - 235, y, 110, 26), sfRight);
                    g.DrawString(FmtMoney(sub), fTdB, Brushes.Black, new RectangleF(x + w - 120, y, 120, 26), sfRight);
                    y += 26;
                    g.DrawLine(penThin, x, y, x + w, y);
                    y += 5;
                }

                y += 4;
                g.DrawString(string.Format("Totales: {0:N3} kg  ·  {1} unid.", totKg, totUn), fMeta, Brushes.Black, x + 4, y + 4);
                g.DrawString("TOTAL: " + FmtMoney(totM), fTot, Brushes.Black, new RectangleF(x, y, w, 28), sfRight);
                y += 38;
            };

            drawTable(
                tipo == "PRODUCCION" ? "1. ENVIADO A PRODUCCIÓN" : "MERCADERÍA ENVIADA",
                InterpasesService.ConvertList(it.ContainsKey("itemsEnviados") ? it["itemsEnviados"] : null),
                InterpasesService.Num(it, "totalEnviado"),
                InterpasesService.Num(it, "totalKgEnviado"),
                InterpasesService.Num(it, "totalUnidEnviado")
            );

            var dev = InterpasesService.ConvertList(it.ContainsKey("itemsDevueltos") ? it["itemsDevueltos"] : null);
            if (tipo == "PRODUCCION" && dev.Count > 0)
            {
                drawTable(
                    "2. DEVUELTO YA PRODUCIDO",
                    dev,
                    InterpasesService.Num(it, "totalDevuelto"),
                    InterpasesService.Num(it, "totalKgDevuelto"),
                    InterpasesService.Num(it, "totalUnidDevuelto")
                );
            }

            string obs = InterpasesService.Str(it, "observaciones");
            if (!string.IsNullOrEmpty(obs))
            {
                g.DrawString("Observaciones: " + obs, fTd, Brushes.Black, new RectangleF(x, y, w, 40));
                y += 36;
            }

            y = Math.Max(y + 50, bounds.Bottom - 65);
            float colW = (w - 60) / 3f;
            for (int i = 0; i < 3; i++)
            {
                float cx = x + i * (colW + 30);
                g.DrawLine(penThick, cx, y, cx + colW, y);
                string lbl = i == 0 ? "Firma Entrega" : (i == 1 ? "Transporte / Control" : "Firma Recibe");
                g.DrawString(lbl, fTh, Brushes.Black, new RectangleF(cx, y + 6, colW, 24), sfCenter);
            }
        }
    }

    public static class RawPrinterHelper
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public class DOCINFOA
        {
            [MarshalAs(UnmanagedType.LPStr)] public string pDocName;
            [MarshalAs(UnmanagedType.LPStr)] public string pOutputFile;
            [MarshalAs(UnmanagedType.LPStr)] public string pDataType;
        }

        [DllImport("winspool.Drv", EntryPoint = "OpenPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool OpenPrinter(string szPrinter, out IntPtr hPrinter, IntPtr pd);
        [DllImport("winspool.Drv", EntryPoint = "ClosePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool ClosePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "StartDocPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool StartDocPrinter(IntPtr hPrinter, int level, [In, MarshalAs(UnmanagedType.LPStruct)] DOCINFOA di);
        [DllImport("winspool.Drv", EntryPoint = "EndDocPrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool EndDocPrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "StartPagePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool StartPagePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "EndPagePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool EndPagePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "WritePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);

        public static void SendEscPosCut(string printerName)
        {
            try
            {
                string lower = (printerName ?? "").ToLowerInvariant();
                if (lower.Contains("pdf") || lower.Contains("xps") || lower.Contains("onenote") || lower.Contains("fax"))
                    return;

                byte[] cmd = new byte[] { 0x1B, 0x64, 0x03, 0x1D, 0x56, 0x42, 0x00 };
                IntPtr hPrinter;
                if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero)) return;
                try
                {
                    var di = new DOCINFOA { pDocName = "ESC_POS_CUT", pDataType = "RAW" };
                    if (StartDocPrinter(hPrinter, 1, di))
                    {
                        if (StartPagePrinter(hPrinter))
                        {
                            IntPtr unmanaged = Marshal.AllocCoTaskMem(cmd.Length);
                            try
                            {
                                Marshal.Copy(cmd, 0, unmanaged, cmd.Length);
                                int written;
                                WritePrinter(hPrinter, unmanaged, cmd.Length, out written);
                            }
                            finally { Marshal.FreeCoTaskMem(unmanaged); }
                            EndPagePrinter(hPrinter);
                        }
                        EndDocPrinter(hPrinter);
                    }
                }
                finally { ClosePrinter(hPrinter); }
            }
            catch { }
        }
    }
}
