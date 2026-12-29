using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PanelAdministrativoUnificado
{
    public class MayoristasSessionData
    {
        public string access_token { get; set; }
        public string refresh_token { get; set; }
        public string user_id { get; set; }
        public string email { get; set; }
    }

    /// <summary>
    /// Servicio independiente del Módulo 2: Cuentas Corrientes de Mayoristas (IA Gemini).
    /// Base de datos propia e intacta: Supabase gdkaavwxjemjcrwgjnaf.
    /// Preserva la carpeta de sesión (%LOCALAPPDATA%\CuentasMayoristas) y respaldos (Documents\CuentasMayoristas\Backups).
    /// </summary>
    public class MayoristasService
    {
        private const string SUPABASE_URL = "https://gdkaavwxjemjcrwgjnaf.supabase.co";
        private const string SUPABASE_KEY = "sb_publishable_d9A9N-4Y-O7PjeIVoMNTvg_cUiA854l";
        private const string MAIN_SUPABASE_URL = "https://poapdyxqowccorwlenkn.supabase.co";
        private const string MAIN_SUPABASE_KEY = "sb_publishable_2A9eDD078ymrjiQTMUJkfw_UTHURcpA";

        private readonly int _port;
        private readonly string _webDir;
        private readonly string _backupDir;
        private readonly string _sessionFile;
        private readonly Action<string, string, ToolTipIcon> _notify;
        private readonly Action _onShowWindow;

        private TcpListener _server;
        private volatile bool _running = false;
        private MayoristasSessionData _currentSession;
        private readonly string _alertStateFile;
        private string _lastBackupDate = "";
        private readonly object _syncLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 50 * 1024 * 1024 };

        public int Port { get { return _port; } }
        public string BackupDir { get { return _backupDir; } }
        public string CurrentEmail { get { return _currentSession != null ? (_currentSession.email ?? "") : ""; } }
        public string LastBackupDate { get { return string.IsNullOrEmpty(_lastBackupDate) ? GetLatestBackupFolderName() : _lastBackupDate; } }

        public MayoristasService(string webDir, int port, Action<string, string, ToolTipIcon> notify, Action onShowWindow)
        {
            _webDir = Path.GetFullPath(webDir);
            _port = port;
            _notify = notify;
            _onShowWindow = onShowWindow;

            string appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CuentasMayoristas");
            try { Directory.CreateDirectory(appDataDir); } catch { appDataDir = Path.Combine(Path.GetTempPath(), "CuentasMayoristas"); try { Directory.CreateDirectory(appDataDir); } catch { } }
            _sessionFile = Path.Combine(appDataDir, "session.json");
            _alertStateFile = Path.Combine(appDataDir, "alert_state.json");

            _backupDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CuentasMayoristas", "Backups");
            try
            {
                Directory.CreateDirectory(_backupDir);
            }
            catch
            {
                _backupDir = Path.Combine(appDataDir, "Backups");
                try { Directory.CreateDirectory(_backupDir); } catch { }
            }
        }

        public void Start()
        {
            if (_running) return;
            LoadSession();
            StartHttpServer();

            Thread bgThread = new Thread(BackgroundMonitorLoop) { IsBackground = true };
            bgThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try { if (_server != null) _server.Stop(); } catch { }
        }

        public void OpenBackupFolder()
        {
            try { Process.Start("explorer.exe", _backupDir); } catch { }
        }

        private void StartHttpServer()
        {
            try
            {
                _server = new TcpListener(IPAddress.Loopback, _port);
                _server.Start();
                _running = true;

                Thread serverThread = new Thread(() =>
                {
                    while (_running)
                    {
                        try
                        {
                            TcpClient client = _server.AcceptTcpClient();
                            ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
                        }
                        catch
                        {
                            if (!_running) break;
                        }
                    }
                }) { IsBackground = true };
                serverThread.Start();
                SuiteLog.Write("MayoristasService listening on 127.0.0.1:" + _port);
            }
            catch (Exception ex)
            {
                SuiteLog.Write("MayoristasService StartHttpServer error: " + ex.Message);
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 15000;
                    using (NetworkStream ns = client.GetStream())
                    {
                        byte[] headerBuf = StaticModuleServer.ReadUntilDoubleCrlf(ns);
                        if (headerBuf == null || headerBuf.Length == 0) return;

                        string headerText = Encoding.UTF8.GetString(headerBuf);
                        string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0) return;

                        string[] reqLine = lines[0].Split(' ');
                        if (reqLine.Length < 2) return;
                        string method = reqLine[0].ToUpperInvariant();
                        string rawUrl = reqLine[1];
                        int qIdx = rawUrl.IndexOf('?');
                        string path = qIdx >= 0 ? rawUrl.Substring(0, qIdx) : rawUrl;
                        path = Uri.UnescapeDataString(path);

                        int contentLength = 0;
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon > 0)
                            {
                                string k = lines[i].Substring(0, colon).Trim();
                                string v = lines[i].Substring(colon + 1).Trim();
                                if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                                {
                                    int.TryParse(v, out contentLength);
                                }
                            }
                        }

                        string bodyText = "";
                        if (contentLength > 0 && contentLength < 5 * 1024 * 1024)
                        {
                            byte[] bodyBuf = new byte[contentLength];
                            int totalRead = 0;
                            while (totalRead < contentLength)
                            {
                                int r = ns.Read(bodyBuf, totalRead, contentLength - totalRead);
                                if (r <= 0) break;
                                totalRead += r;
                            }
                            bodyText = Encoding.UTF8.GetString(bodyBuf, 0, totalRead);
                        }

                        if (method == "OPTIONS")
                        {
                            StaticModuleServer.SendResponse(ns, 204, "No Content", "text/plain", new byte[0]);
                            return;
                        }

                        if (path == "/api/show-window" && method == "POST")
                        {
                            if (_onShowWindow != null) _onShowWindow();
                            SendJson(ns, 200, new { ok = true });
                            return;
                        }

                        if (path == "/api/status")
                        {
                            var payload = new
                            {
                                running = true,
                                desktop_app = true,
                                unified_suite = true,
                                email = CurrentEmail,
                                last_backup = LastBackupDate,
                                backup_dir = _backupDir
                            };
                            SendJson(ns, 200, payload);
                            return;
                        }

                        if (path == "/api/session" && method == "GET")
                        {
                            MayoristasSessionData valid = EnsureValidSharedSession(false);
                            if (valid != null && !string.IsNullOrEmpty(valid.access_token))
                                SendJson(ns, 200, valid);
                            else
                                SendJson(ns, 404, new { ok = false });
                            return;
                        }

                        if (path == "/api/shared-token" && method == "GET")
                        {
                            bool force = rawUrl.IndexOf("force=1", StringComparison.OrdinalIgnoreCase) >= 0;
                            MayoristasSessionData valid = EnsureValidSharedSession(force);
                            if (valid != null && !string.IsNullOrEmpty(valid.access_token))
                            {
                                SendJson(ns, 200, new
                                {
                                    ok = true,
                                    access_token = valid.access_token,
                                    refresh_token = valid.refresh_token,
                                    user_id = valid.user_id ?? "",
                                    email = valid.email ?? ""
                                });
                            }
                            else
                            {
                                SendJson(ns, 404, new { ok = false });
                            }
                            return;
                        }

                        if (path == "/api/clear-session" && method == "POST")
                        {
                            lock (_syncLock)
                            {
                                _currentSession = null;
                                try { if (File.Exists(_sessionFile)) File.Delete(_sessionFile); } catch { }
                            }
                            SendJson(ns, 200, new { ok = true });
                            return;
                        }

                        if (path == "/api/sync-session" && method == "POST")
                        {
                            MayoristasSessionData s = _json.Deserialize<MayoristasSessionData>(bodyText);
                            if (s != null && !string.IsNullOrEmpty(s.refresh_token))
                            {
                                SaveSession(s);
                            }
                            SendJson(ns, 200, new { ok = true });
                            return;
                        }

                        if (path == "/api/check-alerts-now" && method == "POST")
                        {
                            string msg = CheckAlerts(true);
                            SendJson(ns, 200, new { ok = true, message = msg });
                            return;
                        }

                        if (path == "/api/backup-now" && method == "POST")
                        {
                            string msg = RunBackup(true);
                            SendJson(ns, 200, new { ok = true, message = msg });
                            return;
                        }

                        string relPath = path.TrimStart('/');
                        if (string.IsNullOrEmpty(relPath)) relPath = "index.html";
                        relPath = relPath.Replace('/', Path.DirectorySeparatorChar);
                        string fullPath = Path.GetFullPath(Path.Combine(_webDir, relPath));

                        if (!fullPath.StartsWith(_webDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
                        {
                            StaticModuleServer.SendResponse(ns, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"));
                            return;
                        }

                        byte[] fileBytes = File.ReadAllBytes(fullPath);
                        StaticModuleServer.SendResponse(ns, 200, "OK", StaticModuleServer.GetMimeType(fullPath), fileBytes);
                    }
                }
                catch (Exception ex)
                {
                    SuiteLog.Write("MayoristasService HandleClient error: " + ex.Message);
                }
            }
        }

        private void SendJson(NetworkStream ns, int code, object obj)
        {
            byte[] data = Encoding.UTF8.GetBytes(_json.Serialize(obj));
            StaticModuleServer.SendResponse(ns, code, code == 200 ? "OK" : "Error", "application/json; charset=utf-8", data);
        }

        private static long ParseJwtExp(string jwt)
        {
            if (string.IsNullOrWhiteSpace(jwt)) return 0;
            try
            {
                string[] parts = jwt.Split('.');
                if (parts.Length < 2) return 0;
                string p = parts[1].Replace('-', '+').Replace('_', '/');
                switch (p.Length % 4)
                {
                    case 2: p += "=="; break;
                    case 3: p += "="; break;
                }
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(p));
                Match m = Regex.Match(json, "\"exp\"\\s*:\\s*(\\d+)");
                if (m.Success)
                {
                    long v;
                    if (long.TryParse(m.Groups[1].Value, out v)) return v;
                }
            }
            catch { }
            return 0;
        }

        private static long NowUnix()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        private MayoristasSessionData ReadCloudSharedSession()
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(MAIN_SUPABASE_URL + "/rest/v1/sistema_config?select=valor&clave=eq.mayoristas_shared_session");
                req.Method = "GET";
                req.Timeout = 7000;
                req.Headers["apikey"] = MAIN_SUPABASE_KEY;
                req.Headers["Authorization"] = "Bearer " + MAIN_SUPABASE_KEY;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var rows = _json.Deserialize<List<Dictionary<string, object>>>(sr.ReadToEnd());
                    if (rows != null && rows.Count > 0 && rows[0] != null && rows[0].ContainsKey("valor") && rows[0]["valor"] != null)
                    {
                        string valStr = Convert.ToString(rows[0]["valor"]);
                        if (!string.IsNullOrWhiteSpace(valStr))
                        {
                            return _json.Deserialize<MayoristasSessionData>(valStr);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private void WriteCloudSharedSession(MayoristasSessionData s)
        {
            if (s == null || string.IsNullOrEmpty(s.refresh_token)) return;
            try
            {
                var inner = new Dictionary<string, object>();
                inner["access_token"] = s.access_token ?? "";
                inner["refresh_token"] = s.refresh_token ?? "";
                inner["user_id"] = s.user_id ?? "";
                inner["email"] = s.email ?? "";
                inner["updated_at"] = DateTime.UtcNow.ToString("o");

                var row = new Dictionary<string, object>();
                row["clave"] = "mayoristas_shared_session";
                row["valor"] = _json.Serialize(inner);
                row["updated_at"] = DateTime.UtcNow.ToString("o");

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(MAIN_SUPABASE_URL + "/rest/v1/sistema_config?on_conflict=clave");
                req.Method = "POST";
                req.Timeout = 7000;
                req.ContentType = "application/json";
                req.Headers["apikey"] = MAIN_SUPABASE_KEY;
                req.Headers["Authorization"] = "Bearer " + MAIN_SUPABASE_KEY;
                req.Headers["Prefer"] = "resolution=merge-duplicates,return=minimal";
                byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(row));
                using (Stream st = req.GetRequestStream()) st.Write(body, 0, body.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse()) { }
            }
            catch { }
        }

        private void LoadSession()
        {
            lock (_syncLock)
            {
                MayoristasSessionData localSess = null;
                try
                {
                    if (File.Exists(_sessionFile))
                    {
                        localSess = _json.Deserialize<MayoristasSessionData>(File.ReadAllText(_sessionFile, Encoding.UTF8));
                    }
                }
                catch { localSess = null; }

                MayoristasSessionData cloudSess = ReadCloudSharedSession();
                if (cloudSess != null && !string.IsNullOrEmpty(cloudSess.refresh_token))
                {
                    long cloudExp = ParseJwtExp(cloudSess.access_token);
                    long localExp = localSess != null ? ParseJwtExp(localSess.access_token) : 0;
                    if (localSess == null || cloudExp >= localExp)
                    {
                        _currentSession = cloudSess;
                        try { File.WriteAllText(_sessionFile, _json.Serialize(_currentSession), Encoding.UTF8); } catch { }
                        return;
                    }
                }
                _currentSession = localSess;
            }
        }

        private void SaveSession(MayoristasSessionData s)
        {
            lock (_syncLock)
            {
                _currentSession = s;
                try { File.WriteAllText(_sessionFile, _json.Serialize(s), Encoding.UTF8); } catch { }
                WriteCloudSharedSession(s);
            }
        }

        private MayoristasSessionData EnsureValidSharedSession(bool forceRefresh)
        {
            lock (_syncLock)
            {
                long now = NowUnix();
                if (!forceRefresh && _currentSession != null && !string.IsNullOrEmpty(_currentSession.access_token) && ParseJwtExp(_currentSession.access_token) > now + 120)
                {
                    return _currentSession;
                }

                // Consultar si en sistema_config ya hay una sesión más fresca (refrescada por otra PC o POS)
                MayoristasSessionData cloudSess = ReadCloudSharedSession();
                if (cloudSess != null && !string.IsNullOrEmpty(cloudSess.refresh_token))
                {
                    long cloudExp = ParseJwtExp(cloudSess.access_token);
                    long curExp = _currentSession != null ? ParseJwtExp(_currentSession.access_token) : 0;
                    if (_currentSession == null || cloudExp >= curExp)
                    {
                        _currentSession = cloudSess;
                        try { File.WriteAllText(_sessionFile, _json.Serialize(_currentSession), Encoding.UTF8); } catch { }
                    }
                    if (!forceRefresh && ParseJwtExp(_currentSession.access_token) > now + 120)
                    {
                        return _currentSession;
                    }
                }

                RefreshSupabaseToken();
                return _currentSession;
            }
        }

        private bool AuthenticateWithServiceCredentials()
        {
            try
            {
                HttpWebRequest reqCfg = (HttpWebRequest)WebRequest.Create(MAIN_SUPABASE_URL + "/rest/v1/sistema_config?clave=eq.mayoristas_service_auth&select=valor&limit=1");
                reqCfg.Method = "GET";
                reqCfg.Timeout = 7000;
                reqCfg.Headers["apikey"] = MAIN_SUPABASE_KEY;
                reqCfg.Headers["Authorization"] = "Bearer " + MAIN_SUPABASE_KEY;
                string cfgRaw = "";
                using (HttpWebResponse resp = (HttpWebResponse)reqCfg.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    cfgRaw = sr.ReadToEnd();
                var rows = _json.Deserialize<List<Dictionary<string, object>>>(cfgRaw ?? "[]");
                if (rows == null || rows.Count == 0 || !rows[0].ContainsKey("valor") || rows[0]["valor"] == null) return false;
                var cfg = _json.Deserialize<Dictionary<string, object>>(Convert.ToString(rows[0]["valor"]));
                if (cfg == null) return false;
                string email = cfg.ContainsKey("e") && cfg["e"] != null ? Encoding.UTF8.GetString(Convert.FromBase64String(Convert.ToString(cfg["e"]))) : (cfg.ContainsKey("email") && cfg["email"] != null ? Convert.ToString(cfg["email"]) : "");
                string pass = cfg.ContainsKey("p") && cfg["p"] != null ? Encoding.UTF8.GetString(Convert.FromBase64String(Convert.ToString(cfg["p"]))) : (cfg.ContainsKey("password") && cfg["password"] != null ? Convert.ToString(cfg["password"]) : "");
                if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass)) return false;

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(SUPABASE_URL + "/auth/v1/token?grant_type=password");
                req.Method = "POST";
                req.Timeout = 8000;
                req.ContentType = "application/json";
                req.Headers["apikey"] = SUPABASE_KEY;
                byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(new { email = email, password = pass }));
                using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var data = _json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    if (data != null && data.ContainsKey("access_token") && data.ContainsKey("refresh_token"))
                    {
                        var ns = new MayoristasSessionData
                        {
                            access_token = Convert.ToString(data["access_token"]),
                            refresh_token = Convert.ToString(data["refresh_token"]),
                            email = email,
                            user_id = ""
                        };
                        if (data.ContainsKey("user") && data["user"] is Dictionary<string, object>)
                        {
                            var u = (Dictionary<string, object>)data["user"];
                            if (u.ContainsKey("id") && u["id"] != null) ns.user_id = Convert.ToString(u["id"]);
                            if (u.ContainsKey("email") && u["email"] != null) ns.email = Convert.ToString(u["email"]);
                        }
                        _currentSession = ns;
                        try { File.WriteAllText(_sessionFile, _json.Serialize(_currentSession), Encoding.UTF8); } catch { }
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private bool RefreshSupabaseToken()
        {
            lock (_syncLock)
            {
                long now = NowUnix();
                // 1. Refrescar SOLO el refresh_token local independiente de ESTA PC (nunca rotar el de otra PC)
                if (_currentSession != null && !string.IsNullOrEmpty(_currentSession.refresh_token))
                {
                    try
                    {
                        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(SUPABASE_URL + "/auth/v1/token?grant_type=refresh_token");
                        req.Method = "POST";
                        req.Timeout = 8000;
                        req.ContentType = "application/json";
                        req.Headers["apikey"] = SUPABASE_KEY;
                        byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(new { refresh_token = _currentSession.refresh_token }));
                        using (Stream s = req.GetRequestStream()) s.Write(body, 0, body.Length);

                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            var data = _json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                            if (data != null && data.ContainsKey("access_token") && data.ContainsKey("refresh_token"))
                            {
                                _currentSession.access_token = Convert.ToString(data["access_token"]);
                                _currentSession.refresh_token = Convert.ToString(data["refresh_token"]);
                                if (data.ContainsKey("user") && data["user"] is Dictionary<string, object>)
                                {
                                    var u = (Dictionary<string, object>)data["user"];
                                    if (u.ContainsKey("id") && u["id"] != null) _currentSession.user_id = Convert.ToString(u["id"]);
                                    if (u.ContainsKey("email") && u["email"] != null) _currentSession.email = Convert.ToString(u["email"]);
                                }
                                try { File.WriteAllText(_sessionFile, _json.Serialize(_currentSession), Encoding.UTF8); } catch { }
                                return true;
                            }
                        }
                    }
                    catch (Exception ex) { SuiteLog.Write("Mayoristas RefreshToken error: " + ex.Message); }
                }

                // 2. Obtener sesión propia independiente desde mayoristas_service_auth (sin colisión multi-PC)
                if (AuthenticateWithServiceCredentials()) return true;

                // 3. Fallback solo lectura si hay un access_token vigente en nube (sin rotar su refresh_token)
                MayoristasSessionData cloudSess = ReadCloudSharedSession();
                if (cloudSess != null && !string.IsNullOrEmpty(cloudSess.access_token) && ParseJwtExp(cloudSess.access_token) > now + 60)
                {
                    _currentSession = cloudSess;
                    return true;
                }
                return false;
            }
        }

        private string SupabaseGet(string relativeUrl)
        {
            if (_currentSession == null || string.IsNullOrEmpty(_currentSession.access_token)) return null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(SUPABASE_URL + relativeUrl);
                    req.Method = "GET";
                    req.Headers["apikey"] = SUPABASE_KEY;
                    req.Headers["Authorization"] = "Bearer " + _currentSession.access_token;
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        return sr.ReadToEnd();
                    }
                }
                catch (WebException wex)
                {
                    HttpWebResponse hr = wex.Response as HttpWebResponse;
                    if (attempt == 0 && hr != null && (hr.StatusCode == HttpStatusCode.Unauthorized || hr.StatusCode == HttpStatusCode.Forbidden))
                    {
                        if (RefreshSupabaseToken()) continue;
                    }
                    throw;
                }
            }
            return null;
        }

        private bool ShouldRunScheduledAlertSlot(out string todayKey, out string slotKey)
        {
            DateTime now = DateTime.Now;
            todayKey = now.ToString("yyyy-MM-dd");
            // Máximo 3 alertas automáticas por día: Mañana (00-12:59), Tarde (13-17:59), Noche (18-23:59)
            if (now.Hour < 13) slotKey = "MANANA";
            else if (now.Hour < 18) slotKey = "TARDE";
            else slotKey = "NOCHE";

            try
            {
                if (File.Exists(_alertStateFile))
                {
                    var st = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_alertStateFile, Encoding.UTF8));
                    if (st != null && st.ContainsKey("date") && Convert.ToString(st["date"]) == todayKey)
                    {
                        var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (st.ContainsKey("slots") && st["slots"] is System.Collections.IEnumerable && !(st["slots"] is string))
                        {
                            foreach (object s in (System.Collections.IEnumerable)st["slots"])
                                if (s != null) sent.Add(Convert.ToString(s));
                        }
                        if (sent.Count >= 3 || sent.Contains(slotKey)) return false;
                    }
                }
            }
            catch { }
            return true;
        }

        private void MarkScheduledAlertSlotSent(string todayKey, string slotKey)
        {
            try
            {
                var slots = new List<string>();
                if (File.Exists(_alertStateFile))
                {
                    var st = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_alertStateFile, Encoding.UTF8));
                    if (st != null && st.ContainsKey("date") && Convert.ToString(st["date"]) == todayKey
                        && st.ContainsKey("slots") && st["slots"] is System.Collections.IEnumerable && !(st["slots"] is string))
                    {
                        foreach (object s in (System.Collections.IEnumerable)st["slots"])
                        {
                            string sv = s != null ? Convert.ToString(s) : "";
                            if (!string.IsNullOrEmpty(sv) && !slots.Contains(sv)) slots.Add(sv);
                        }
                    }
                }
                if (!slots.Contains(slotKey)) slots.Add(slotKey);
                var next = new Dictionary<string, object> { { "date", todayKey }, { "slots", slots } };
                File.WriteAllText(_alertStateFile, _json.Serialize(next), Encoding.UTF8);
            }
            catch { }
        }

        private void BackgroundMonitorLoop()
        {
            Thread.Sleep(12000);
            while (_running)
            {
                try
                {
                    if (_currentSession != null)
                    {
                        string todayKey, slotKey;
                        if (ShouldRunScheduledAlertSlot(out todayKey, out slotKey))
                        {
                            CheckAlerts(false);
                            MarkScheduledAlertSlotSent(todayKey, slotKey);
                        }

                        string today = DateTime.Now.ToString("yyyy-MM-dd");
                        string todayFile = Path.Combine(_backupDir, today, "respaldo_bd.json");
                        if (!File.Exists(todayFile))
                        {
                            RunBackup(false);
                        }
                    }
                }
                catch (Exception ex) { SuiteLog.Write("Mayoristas MonitorLoop error: " + ex.Message); }

                for (int i = 0; i < 15 * 60 && _running; i++) Thread.Sleep(1000);
            }
        }

        public string CheckAlerts(bool notifyEvenIfOk)
        {
            if (_currentSession == null)
            {
                string m = "Iniciá sesión en Cuentas Mayoristas una vez para activar las alertas automáticas.";
                if (notifyEvenIfOk && _notify != null) _notify("Cuentas Mayoristas", m, ToolTipIcon.Warning);
                return m;
            }

            try
            {
                string clientsJson = SupabaseGet("/rest/v1/v_clientes_resumen?select=nombre,saldo_actual,limite_credito,excede_limite,en_mora,dias_sin_pagar&activo=eq.true");
                var clients = _json.Deserialize<List<Dictionary<string, object>>>(clientsJson ?? "[]");

                string limitChq = DateTime.Now.AddDays(3).ToString("yyyy-MM-dd");
                string chequesJson = SupabaseGet("/rest/v1/cheques?select=numero_cheque,banco,fecha_cobro,monto&estado=eq.en_cartera&fecha_cobro=lte." + limitChq);
                var cheques = _json.Deserialize<List<Dictionary<string, object>>>(chequesJson ?? "[]");

                List<string> lines = new List<string>();
                int excedidos = 0;
                int morosos = 0;

                foreach (var c in clients)
                {
                    bool exc = c.ContainsKey("excede_limite") && Convert.ToBoolean(c["excede_limite"]);
                    bool mora = c.ContainsKey("en_mora") && Convert.ToBoolean(c["en_mora"]);
                    string nombre = Convert.ToString(c["nombre"]);
                    decimal saldo = Convert.ToDecimal(c["saldo_actual"]);
                    if (exc)
                    {
                        excedidos++;
                        if (lines.Count < 3) lines.Add("• " + nombre + " excede límite ($" + saldo.ToString("N0") + ")");
                    }
                    else if (mora)
                    {
                        morosos++;
                        if (lines.Count < 3) lines.Add("• " + nombre + " en mora (" + c["dias_sin_pagar"] + " días)");
                    }
                }

                if (cheques.Count > 0)
                {
                    lines.Add("• " + cheques.Count + " cheque(s) vencen en los próximos 3 días");
                }

                if (excedidos > 0 || morosos > 0 || cheques.Count > 0)
                {
                    string msg = string.Join("\n", lines);
                    if (_notify != null) _notify("Alertas de Cuentas Mayoristas", msg, ToolTipIcon.Warning);
                    return "Alertas detectadas: " + excedidos + " excedido(s), " + morosos + " en mora, " + cheques.Count + " cheque(s) por cobrar.";
                }
                else
                {
                    string ok = "Todo al día: ningún cliente excede su límite ni tiene vencimientos pendientes.";
                    if (notifyEvenIfOk && _notify != null) _notify("Cuentas Mayoristas - Al día", ok, ToolTipIcon.Info);
                    return ok;
                }
            }
            catch (Exception ex)
            {
                return "Error al verificar alertas: " + ex.Message;
            }
        }

        private string GetLatestBackupFolderName()
        {
            try
            {
                string[] dirs = Directory.GetDirectories(_backupDir);
                Array.Sort(dirs);
                for (int i = dirs.Length - 1; i >= 0; i--)
                {
                    string name = Path.GetFileName(dirs[i]);
                    if (name.Length == 10 && name[4] == '-') return name;
                }
            }
            catch { }
            return "";
        }

        public string RunBackup(bool notifyUser)
        {
            if (_currentSession == null) return "Iniciá sesión en Cuentas Mayoristas primero para habilitar el respaldo automático.";

            try
            {
                string today = DateTime.Now.ToString("yyyy-MM-dd");
                string dayDir = Path.Combine(_backupDir, today);
                string photosDir = Path.Combine(_backupDir, "fotos");
                Directory.CreateDirectory(dayDir);
                Directory.CreateDirectory(photosDir);

                string cfg = SupabaseGet("/rest/v1/configuracion?select=*");
                string cli = SupabaseGet("/rest/v1/clientes?select=*");
                string mov = SupabaseGet("/rest/v1/movimientos?select=*");
                string items = SupabaseGet("/rest/v1/tique_items?select=*");
                string chq = SupabaseGet("/rest/v1/cheques?select=*");

                string combined = "{\n"
                    + "  \"backup_date\": \"" + DateTime.Now.ToString("o") + "\",\n"
                    + "  \"configuracion\": " + (cfg ?? "[]") + ",\n"
                    + "  \"clientes\": " + (cli ?? "[]") + ",\n"
                    + "  \"movimientos\": " + (mov ?? "[]") + ",\n"
                    + "  \"tique_items\": " + (items ?? "[]") + ",\n"
                    + "  \"cheques\": " + (chq ?? "[]") + "\n"
                    + "}";

                File.WriteAllText(Path.Combine(dayDir, "respaldo_bd.json"), combined, Encoding.UTF8);

                int downloadedPhotos = 0;
                var movList = _json.Deserialize<List<Dictionary<string, object>>>(mov ?? "[]");
                foreach (var m in movList)
                {
                    if (!m.ContainsKey("comprobante_path") || m["comprobante_path"] == null) continue;
                    string sp = Convert.ToString(m["comprobante_path"]);
                    if (string.IsNullOrWhiteSpace(sp)) continue;
                    string localFile = Path.Combine(photosDir, sp.Replace('/', '_').Replace('\\', '_'));
                    if (File.Exists(localFile)) continue;

                    try
                    {
                        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(SUPABASE_URL + "/storage/v1/object/authenticated/comprobantes/" + Uri.EscapeUriString(sp));
                        req.Headers["apikey"] = SUPABASE_KEY;
                        req.Headers["Authorization"] = "Bearer " + _currentSession.access_token;
                        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                        using (Stream input = resp.GetResponseStream())
                        using (FileStream fs = File.Create(localFile))
                        {
                            input.CopyTo(fs);
                            downloadedPhotos++;
                        }
                    }
                    catch { }
                }

                _lastBackupDate = today + " " + DateTime.Now.ToString("HH:mm");
                string msg = "Respaldo guardado en Backups\\" + today + " (" + downloadedPhotos + " fotos nuevas descargadas).";
                if (notifyUser && _notify != null) _notify("Respaldo Completado", msg, ToolTipIcon.Info);
                return msg;
            }
            catch (Exception ex)
            {
                string err = "Error en respaldo: " + ex.Message;
                if (notifyUser && _notify != null) _notify("Error en Respaldo", err, ToolTipIcon.Error);
                return err;
            }
        }
    }
}
