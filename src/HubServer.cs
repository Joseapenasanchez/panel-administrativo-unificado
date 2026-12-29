using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PanelAdministrativoUnificado
{
    public class InternalAuthUser
    {
        public string id { get; set; }
        public string username { get; set; }
        public string nombre_completo { get; set; }
        public string rol { get; set; }
        public List<string> modulos_permitidos { get; set; }
    }

    /// <summary>
    /// Servidor local del Hub de Inicio (puerto 48760).
    /// Gestiona la sesión del usuario interno para todos los módulos y la API /api/suite/*.
    /// </summary>
    public class HubServer
    {
        private readonly string _hubDir;
        private readonly string _authFilePath;
        private readonly SuiteConfig _config;
        private readonly Func<object> _getSuiteInfo;
        private readonly Action<string> _onOpenModule;
        private readonly Action _onShowWindow;
        private readonly Func<string> _onCheckMayoristasAlerts;
        private readonly Func<string> _onRunMayoristasBackup;
        private readonly Action _onOpenMayoristasBackups;
        private readonly Func<UpdateCheckResult> _onCheckUpdate;
        private readonly Func<object> _onGetUpdateStatus;
        private readonly Func<string> _onApplyUpdate;
        private readonly Action<InternalAuthUser> _onAuthChanged;

        private TcpListener _listener;
        private volatile bool _running;
        private InternalAuthUser _currentUser;
        private readonly object _authLock = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };

        public int Port { get { return _config.hubPort; } }
        public InternalAuthUser CurrentUser { get { lock (_authLock) { return _currentUser; } } }

        public static bool HasAlertEnabled(InternalAuthUser user, string alertKey)
        {
            if (user == null || string.IsNullOrWhiteSpace(user.username)) return false;
            string ak = (alertKey ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(ak)) return false;

            var list = user.modulos_permitidos ?? new List<string>();
            bool hasExplicit = false;
            bool hasKey = false;
            foreach (string raw in list)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string s = raw.Trim();
                if (string.Equals(s, "alert_cfg:1", StringComparison.OrdinalIgnoreCase)) hasExplicit = true;
                if (string.Equals(s, "alert:" + ak, StringComparison.OrdinalIgnoreCase)) hasKey = true;
            }
            if (hasExplicit) return hasKey;

            // Compatibilidad con usuarios previos sin configuración explícita de alertas
            if (string.Equals(user.rol, "admin", StringComparison.OrdinalIgnoreCase)) return true;
            if (ak == "sistema") return true;

            string requiredMod = null;
            if (ak == "cuentas_corrientes") requiredMod = "cuentas-mayoristas";
            else if (ak == "retiros_caja" || ak == "tesoreria_pagos") requiredMod = "tesoreria";
            else if (ak == "cajas_arqueos") requiredMod = "cajas";
            else if (ak == "interpases") requiredMod = "interpases";
            if (string.IsNullOrEmpty(requiredMod)) return true;

            foreach (string raw in list)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (string.Equals(raw, requiredMod, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, requiredMod + ":edit", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(raw, requiredMod + ":view", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public void UpdateCurrentUserPermissions(List<string> newPerms, string rol, string nombreCompleto)
        {
            InternalAuthUser updated = null;
            lock (_authLock)
            {
                if (_currentUser == null) return;
                _currentUser.modulos_permitidos = newPerms ?? new List<string>();
                if (!string.IsNullOrWhiteSpace(rol)) _currentUser.rol = rol;
                if (!string.IsNullOrWhiteSpace(nombreCompleto)) _currentUser.nombre_completo = nombreCompleto;
                updated = _currentUser;
                try
                {
                    if (File.Exists(_authFilePath))
                        File.WriteAllText(_authFilePath, _json.Serialize(_currentUser), Encoding.UTF8);
                }
                catch { }
            }
            if (_onAuthChanged != null && updated != null) _onAuthChanged(updated);
        }

        public HubServer(
            string hubDir,
            string appDataDir,
            SuiteConfig config,
            Func<object> getSuiteInfo,
            Action<string> onOpenModule,
            Action onShowWindow,
            Func<string> onCheckMayoristasAlerts,
            Func<string> onRunMayoristasBackup,
            Action onOpenMayoristasBackups,
            Func<UpdateCheckResult> onCheckUpdate,
            Func<object> onGetUpdateStatus,
            Func<string> onApplyUpdate,
            Action<InternalAuthUser> onAuthChanged)
        {
            _hubDir = Path.GetFullPath(hubDir);
            _authFilePath = Path.Combine(appDataDir, "internal_user.json");
            _config = config;
            _getSuiteInfo = getSuiteInfo;
            _onOpenModule = onOpenModule;
            _onShowWindow = onShowWindow;
            _onCheckMayoristasAlerts = onCheckMayoristasAlerts;
            _onRunMayoristasBackup = onRunMayoristasBackup;
            _onOpenMayoristasBackups = onOpenMayoristasBackups;
            _onCheckUpdate = onCheckUpdate;
            _onGetUpdateStatus = onGetUpdateStatus;
            _onApplyUpdate = onApplyUpdate;
            _onAuthChanged = onAuthChanged;

            LoadSavedAuth();
        }

        private void LoadSavedAuth()
        {
            try
            {
                if (File.Exists(_authFilePath))
                {
                    string raw = File.ReadAllText(_authFilePath, Encoding.UTF8);
                    var u = _json.Deserialize<InternalAuthUser>(raw);
                    if (u != null && !string.IsNullOrWhiteSpace(u.username))
                    {
                        _currentUser = u;
                    }
                }
            }
            catch { }
        }

        public void Logout()
        {
            lock (_authLock)
            {
                _currentUser = null;
                try { if (File.Exists(_authFilePath)) File.Delete(_authFilePath); } catch { }
            }
            if (_onAuthChanged != null) _onAuthChanged(null);
        }

        public void Start()
        {
            if (_running) return;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _config.hubPort);
                _listener.Start();
                _running = true;
                Thread t = new Thread(ServerLoop) { IsBackground = true };
                t.Start();
                SuiteLog.Write("HubServer listening on 127.0.0.1:" + _config.hubPort);
            }
            catch (Exception ex)
            {
                SuiteLog.Write("HubServer start error: " + ex.Message);
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private void ServerLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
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
                        string reqOrigin = "";
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon > 0)
                            {
                                string k = lines[i].Substring(0, colon).Trim();
                                string v = lines[i].Substring(colon + 1).Trim();
                                if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                                    int.TryParse(v, out contentLength);
                                else if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                                    reqOrigin = v;
                            }
                        }

                        string bodyText = "";
                        if (contentLength > 0 && contentLength < 2 * 1024 * 1024)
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
                            StaticModuleServer.SendResponse(ns, 204, "No Content", "text/plain", new byte[0], reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/auth-session")
                        {
                            InternalAuthUser u = CurrentUser;
                            SendJson(ns, 200, new { ok = true, loggedIn = u != null, user = u }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/auth-login" && method == "POST")
                        {
                            var payload = string.IsNullOrWhiteSpace(bodyText)
                                ? null
                                : _json.Deserialize<Dictionary<string, object>>(bodyText);
                            if (payload != null && payload.ContainsKey("user") && payload["user"] is Dictionary<string, object>)
                            {
                                var uDict = (Dictionary<string, object>)payload["user"];
                                var u = new InternalAuthUser
                                {
                                    id = uDict.ContainsKey("id") && uDict["id"] != null ? Convert.ToString(uDict["id"]) : "",
                                    username = uDict.ContainsKey("username") && uDict["username"] != null ? Convert.ToString(uDict["username"]) : "",
                                    nombre_completo = uDict.ContainsKey("nombre_completo") && uDict["nombre_completo"] != null ? Convert.ToString(uDict["nombre_completo"]) : "",
                                    rol = uDict.ContainsKey("rol") && uDict["rol"] != null ? Convert.ToString(uDict["rol"]) : "operador",
                                    modulos_permitidos = new List<string>()
                                };
                                if (uDict.ContainsKey("modulos_permitidos") && uDict["modulos_permitidos"] is IEnumerable)
                                {
                                    foreach (object item in (IEnumerable)uDict["modulos_permitidos"])
                                    {
                                        if (item != null) u.modulos_permitidos.Add(Convert.ToString(item));
                                    }
                                }
                                bool remember = payload.ContainsKey("remember") && payload["remember"] != null && Convert.ToBoolean(payload["remember"]);
                                lock (_authLock)
                                {
                                    _currentUser = u;
                                    try
                                    {
                                        if (remember) File.WriteAllText(_authFilePath, _json.Serialize(u), Encoding.UTF8);
                                        else if (File.Exists(_authFilePath)) File.Delete(_authFilePath);
                                    }
                                    catch { }
                                }
                                if (_onAuthChanged != null) _onAuthChanged(u);
                                SendJson(ns, 200, new { ok = true, user = u }, reqOrigin);
                                return;
                            }
                            SendJson(ns, 400, new { ok = false, error = "Datos inválidos" }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/auth-update-current" && method == "POST")
                        {
                            var payload = string.IsNullOrWhiteSpace(bodyText)
                                ? null
                                : _json.Deserialize<Dictionary<string, object>>(bodyText);
                            var cur = CurrentUser;
                            if (payload != null && cur != null)
                            {
                                string targetUser = payload.ContainsKey("username") && payload["username"] != null ? Convert.ToString(payload["username"]).Trim() : "";
                                if (string.IsNullOrEmpty(targetUser) || string.Equals(targetUser, cur.username, StringComparison.OrdinalIgnoreCase))
                                {
                                    var perms = new List<string>();
                                    if (payload.ContainsKey("modulos_permitidos") && payload["modulos_permitidos"] is IEnumerable)
                                    {
                                        foreach (object item in (IEnumerable)payload["modulos_permitidos"])
                                            if (item != null) perms.Add(Convert.ToString(item));
                                    }
                                    string nRol = payload.ContainsKey("rol") && payload["rol"] != null ? Convert.ToString(payload["rol"]) : cur.rol;
                                    string nNom = payload.ContainsKey("nombre_completo") && payload["nombre_completo"] != null ? Convert.ToString(payload["nombre_completo"]) : cur.nombre_completo;
                                    UpdateCurrentUserPermissions(perms, nRol, nNom);
                                }
                            }
                            SendJson(ns, 200, new { ok = true, user = CurrentUser }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/auth-logout" && method == "POST")
                        {
                            Logout();
                            SendJson(ns, 200, new { ok = true }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/show-window" && method == "POST")
                        {
                            if (_onShowWindow != null) _onShowWindow();
                            SendJson(ns, 200, new { ok = true }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/info")
                        {
                            object info = _getSuiteInfo != null ? _getSuiteInfo() : new { ok = true };
                            SendJson(ns, 200, info, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/open-module" && method == "POST")
                        {
                            var payload = string.IsNullOrWhiteSpace(bodyText)
                                ? null
                                : _json.Deserialize<Dictionary<string, object>>(bodyText);
                            string id = (payload != null && payload.ContainsKey("id") && payload["id"] != null)
                                ? Convert.ToString(payload["id"])
                                : "hub";
                            if (_onOpenModule != null) _onOpenModule(id);
                            SendJson(ns, 200, new { ok = true, module = id }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/check-alerts" && method == "POST")
                        {
                            string msg = _onCheckMayoristasAlerts != null ? _onCheckMayoristasAlerts() : "No disponible";
                            SendJson(ns, 200, new { ok = true, message = msg }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/run-backup" && method == "POST")
                        {
                            string msg = _onRunMayoristasBackup != null ? _onRunMayoristasBackup() : "No disponible";
                            SendJson(ns, 200, new { ok = true, message = msg }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/open-backups" && method == "POST")
                        {
                            if (_onOpenMayoristasBackups != null) _onOpenMayoristasBackups();
                            SendJson(ns, 200, new { ok = true }, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/update-status")
                        {
                            object st = _onGetUpdateStatus != null ? _onGetUpdateStatus() : new { ok = true, updateAvailable = false };
                            SendJson(ns, 200, st, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/check-update")
                        {
                            UpdateCheckResult u = _onCheckUpdate != null ? _onCheckUpdate() : new UpdateCheckResult { ok = false, message = "No configurado" };
                            SendJson(ns, 200, u, reqOrigin);
                            return;
                        }

                        if (path == "/api/suite/apply-update" && method == "POST")
                        {
                            string msg = _onApplyUpdate != null ? _onApplyUpdate() : "No disponible";
                            SendJson(ns, 200, new { ok = true, message = msg }, reqOrigin);
                            return;
                        }

                        // Archivos estáticos del Hub (incluyendo shared-suite.js)
                        if (path == "/" || string.IsNullOrEmpty(path)) path = "/index.html";
                        string rel = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                        string full = Path.GetFullPath(Path.Combine(_hubDir, rel));
                        if (!full.StartsWith(_hubDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                        {
                            full = Path.Combine(_hubDir, "index.html");
                        }
                        byte[] bytes = File.ReadAllBytes(full);
                        StaticModuleServer.SendResponse(ns, 200, "OK", StaticModuleServer.GetMimeType(full), bytes, reqOrigin);
                    }
                }
                catch { }
            }
        }

        private void SendJson(NetworkStream ns, int status, object payload, string reqOrigin = null)
        {
            byte[] data = Encoding.UTF8.GetBytes(_json.Serialize(payload));
            StaticModuleServer.SendResponse(ns, status, status == 200 ? "OK" : "Error", "application/json; charset=utf-8", data, reqOrigin);
        }
    }
}
