using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SistemaVentasPos
{
    public class SharedApiHttpServer
    {
        private readonly int _port;
        private readonly string _webRoot;
        private readonly SharedLocalDatabase _db;
        private readonly Action _onAllowExit;
        private readonly Func<Dictionary<string, object>> _onGetUpdateStatus;
        private readonly Func<Dictionary<string, object>> _onApplyUpdate;
        private readonly JavaScriptSerializer _json;
        private TcpListener _listener;
        private volatile bool _running = false;
        private Timer _arcaQueueTimer;
        private readonly object _arcaWorkerLock = new object();
        private readonly object _voidInFlightLock = new object();
        private readonly HashSet<string> _voidInFlightIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly UnifiedCloudSync _cloudSync;
        private readonly bool _enableCloudSync;

        public string BaseUrl { get { return "http://127.0.0.1:" + _port + "/"; } }
        public UnifiedCloudSync CloudSync { get { return _cloudSync; } }

        public SharedApiHttpServer(int port, string webRoot, SharedLocalDatabase db, Action onAllowExit = null, bool enableCloudSync = true,
            Func<Dictionary<string, object>> onGetUpdateStatus = null, Func<Dictionary<string, object>> onApplyUpdate = null)
        {
            _port = port;
            _webRoot = Path.GetFullPath(webRoot);
            _db = db;
            _onAllowExit = onAllowExit;
            _onGetUpdateStatus = onGetUpdateStatus;
            _onApplyUpdate = onApplyUpdate;
            _enableCloudSync = enableCloudSync;
            _cloudSync = enableCloudSync ? new UnifiedCloudSync(db) : null;
            _json = new JavaScriptSerializer { MaxJsonLength = 80 * 1024 * 1024, RecursionLimit = 100 };
        }

        public void Start()
        {
            if (_running) return;
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _running = true;
            Thread t = new Thread(AcceptLoop) { IsBackground = true };
            t.Start();
            _arcaQueueTimer = new Timer(_ => TryAutoProcessArcaQueue(), null, 5000, 10000);
            if (_cloudSync != null) _cloudSync.StartBackgroundSync(10000);
        }

        public void Stop()
        {
            _running = false;
            try { if (_cloudSync != null) _cloudSync.Stop(); } catch { }
            try { if (_arcaQueueTimer != null) { _arcaQueueTimer.Dispose(); _arcaQueueTimer = null; } } catch { }
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private void AcceptLoop()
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
                    client.ReceiveTimeout = 15000;
                    client.SendTimeout = 15000;
                    NetworkStream ns = client.GetStream();

                    string requestLine;
                    Dictionary<string, string> headers;
                    byte[] bodyBytes;
                    if (!ReadHttpRequest(ns, out requestLine, out headers, out bodyBytes)) return;

                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0].ToUpperInvariant();
                    string rawUrl = parts[1];
                    string path = rawUrl;
                    int qIdx = rawUrl.IndexOf('?');
                    if (qIdx >= 0) path = rawUrl.Substring(0, qIdx);

                    string reqOrigin = "";
                    if (headers.ContainsKey("Origin")) reqOrigin = headers["Origin"];

                    if (method == "OPTIONS")
                    {
                        WriteResponse(ns, "204 No Content", "text/plain", new byte[0], reqOrigin);
                        return;
                    }

                    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    {
                        string bodyStr = (bodyBytes != null && bodyBytes.Length > 0) ? Encoding.UTF8.GetString(bodyBytes) : "{}";
                        Dictionary<string, object> payload = null;
                        if (!string.IsNullOrWhiteSpace(bodyStr))
                        {
                            try { payload = _json.Deserialize<Dictionary<string, object>>(bodyStr); } catch { payload = new Dictionary<string, object>(); }
                        }
                        if (payload == null) payload = new Dictionary<string, object>();

                        object apiResp = DispatchApi(method, path.ToLowerInvariant(), payload);
                        byte[] respBytes = Encoding.UTF8.GetBytes(_json.Serialize(apiResp));
                        WriteResponse(ns, "200 OK", "application/json; charset=utf-8", respBytes, reqOrigin);
                        return;
                    }

                    ServeStaticFile(ns, path, reqOrigin);
                }
                catch { }
            }
        }

        private bool ReadHttpRequest(NetworkStream ns, out string requestLine, out Dictionary<string, string> headers, out byte[] body)
        {
            requestLine = null;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            body = new byte[0];

            List<byte> headerBuf = new List<byte>();
            int b;
            int state = 0;
            while ((b = ns.ReadByte()) != -1)
            {
                headerBuf.Add((byte)b);
                if (state == 0 && b == '\r') state = 1;
                else if (state == 1 && b == '\n') state = 2;
                else if (state == 2 && b == '\r') state = 3;
                else if (state == 3 && b == '\n') { state = 4; break; }
                else state = (b == '\r') ? 1 : 0;
                if (headerBuf.Count > 65536) return false;
            }
            if (headerBuf.Count == 0) return false;

            string headerText = Encoding.UTF8.GetString(headerBuf.ToArray());
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0])) return false;
            requestLine = lines[0];

            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrEmpty(lines[i])) break;
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                }
            }

            string clStr;
            if (headers.TryGetValue("Content-Length", out clStr))
            {
                int contentLength;
                if (int.TryParse(clStr, out contentLength) && contentLength > 0 && contentLength < 40 * 1024 * 1024)
                {
                    body = new byte[contentLength];
                    int readTotal = 0;
                    while (readTotal < contentLength)
                    {
                        int r = ns.Read(body, readTotal, contentLength - readTotal);
                        if (r <= 0) break;
                        readTotal += r;
                    }
                }
            }
            return true;
        }

        private void ServeStaticFile(NetworkStream ns, string urlPath, string reqOrigin)
        {
            string rel = Uri.UnescapeDataString(urlPath ?? "/").TrimStart('/');
            if (string.IsNullOrEmpty(rel)) rel = "index.html";
            rel = rel.Replace('/', Path.DirectorySeparatorChar);

            string full = Path.GetFullPath(Path.Combine(_webRoot, rel));
            if (!full.StartsWith(_webRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                byte[] nf = Encoding.UTF8.GetBytes("404 Not Found");
                WriteResponse(ns, "404 Not Found", "text/plain; charset=utf-8", nf, reqOrigin);
                return;
            }

            string ext = Path.GetExtension(full).ToLowerInvariant();
            string mime = "application/octet-stream";
            if (ext == ".html") mime = "text/html; charset=utf-8";
            else if (ext == ".js") mime = "application/javascript; charset=utf-8";
            else if (ext == ".css") mime = "text/css; charset=utf-8";
            else if (ext == ".json") mime = "application/json; charset=utf-8";
            else if (ext == ".svg") mime = "image/svg+xml";
            else if (ext == ".png") mime = "image/png";
            else if (ext == ".ico") mime = "image/x-icon";

            byte[] bytes = File.ReadAllBytes(full);
            WriteResponse(ns, "200 OK", mime, bytes, reqOrigin);
        }

        private static bool IsAllowedLocalOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return false;
            string o = origin.Trim();
            return o.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                || o.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o, "http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o, "http://localhost", StringComparison.OrdinalIgnoreCase);
        }

        private void WriteResponse(NetworkStream ns, string status, string contentType, byte[] body, string reqOrigin)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            if (IsAllowedLocalOrigin(reqOrigin))
            {
                sb.Append("Access-Control-Allow-Origin: ").Append(reqOrigin.Trim()).Append("\r\n");
                sb.Append("Vary: Origin\r\n");
            }
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(hdr, 0, hdr.Length);
            if (body.Length > 0) ns.Write(body, 0, body.Length);
            ns.Flush();
        }

        private string ReadInstalledAppVersion()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string posCfg = Path.Combine(baseDir, "pos-config.json");
                if (File.Exists(posCfg))
                {
                    var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(posCfg, Encoding.UTF8));
                    if (d != null && d.ContainsKey("version") && d["version"] != null) return Convert.ToString(d["version"]).Trim();
                }
                string modCfg = Path.Combine(baseDir, "modules.json");
                if (File.Exists(modCfg))
                {
                    var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(modCfg, Encoding.UTF8));
                    if (d != null && d.ContainsKey("version") && d["version"] != null) return Convert.ToString(d["version"]).Trim();
                }
            }
            catch { }
            return "4.0.2";
        }

        private static Dictionary<string, object> SanitizeSnapshotForClient(Dictionary<string, object> snap)
        {
            if (snap == null) return new Dictionary<string, object>();
            var copy = new Dictionary<string, object>();
            foreach (var kv in snap)
            {
                if (string.Equals(kv.Key, "offlineInternalUsers", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(kv.Key, "usuarios", StringComparison.OrdinalIgnoreCase) && kv.Value is IEnumerable && !(kv.Value is string))
                {
                    var safeUsers = new List<object>();
                    foreach (object uo in (IEnumerable)kv.Value)
                    {
                        var u = uo as Dictionary<string, object>;
                        if (u == null) continue;
                        safeUsers.Add(CloneWithoutPin(u));
                    }
                    copy[kv.Key] = safeUsers;
                }
                else
                {
                    copy[kv.Key] = kv.Value;
                }
            }
            return copy;
        }

        // ==================== API ROUTER ====================
        private object DispatchApi(string method, string path, Dictionary<string, object> body)
        {
            try
            {
                if (path == "/api/ping")
                {
                    var snap = _db.ReadDbSnapshot();
                    var arcaCfgPing = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                    var pcPing = _db.GetPcSettings();
                    string defSucPing = SharedLocalDatabase.Str(pcPing, "sucursalDefault", "");
                    bool arcaConfPing = SharedLocalDatabase.IsArcaConfigurada(snap, defSucPing, _db.AppDataDir);
                    var rsPing = SharedLocalDatabase.GetRazonSocialForSucursal(snap, defSucPing);
                    int pendArca = CountPendingArcaInSnapshot(snap);
                    int pcPvPing = SharedLocalDatabase.IntVal(pcPing, "puntoVentaFiscal");
                    var pvListPing = SharedLocalDatabase.GetPuntosVentaForSucursal(snap, defSucPing);
                    var r = new Dictionary<string, object>();
                    r["ok"] = true;
                    r["revision"] = snap.ContainsKey("revision") ? snap["revision"] : 1;
                    r["updatedAt"] = snap.ContainsKey("updatedAt") ? snap["updatedAt"] : "";
                    r["appVersion"] = ReadInstalledAppVersion();
                    r["arcaConfigurada"] = arcaConfPing;
                    r["arcaOnline"] = arcaConfPing && IsArcaOnline(rsPing ?? arcaCfgPing);
                    r["arcaColaPendientes"] = pendArca;
                    r["razonSocialActiva"] = rsPing;
                    r["puntosVentaSucursal"] = pvListPing;
                    r["puntoVentaActivo"] = SharedLocalDatabase.GetPuntoVentaForSucursal(snap, defSucPing, pcPvPing);
                    r["cloudOnline"] = _cloudSync == null || _cloudSync.IsCloudOnline;
                    r["cloudHydrated"] = _cloudSync == null || _cloudSync.HasCompletedInitialCloudPull;
                    r["colaNubePendienteCount"] = SharedLocalDatabase.GetObjList(snap, "colaNubePendiente").Count;
                    return r;
                }

                if (path == "/api/bootstrap")
                {
                    var snap = _db.ReadDbSnapshot();
                    var arcaCfgBoot = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                    var pcBoot = _db.GetPcSettings();
                    string defSucBoot = SharedLocalDatabase.Str(pcBoot, "sucursalDefault", "");
                    bool arcaConfBoot = SharedLocalDatabase.IsArcaConfigurada(snap, defSucBoot, _db.AppDataDir);
                    var rsBoot = SharedLocalDatabase.GetRazonSocialForSucursal(snap, defSucBoot);
                    int pcPvBoot = SharedLocalDatabase.IntVal(pcBoot, "puntoVentaFiscal");
                    var pvListBoot = SharedLocalDatabase.GetPuntosVentaForSucursal(snap, defSucBoot);
                    var r = new Dictionary<string, object>();
                    r["ok"] = true;
                    r["appVersion"] = ReadInstalledAppVersion();
                    r["db"] = SanitizeSnapshotForClient(snap);
                    r["pcSettings"] = pcBoot;
                    r["printers"] = ThermalPrinterEngine.GetInstalledPrinters();
                    r["arcaConfigurada"] = arcaConfBoot;
                    r["arcaOnline"] = arcaConfBoot && IsArcaOnline(rsBoot ?? arcaCfgBoot);
                    r["arcaColaPendientes"] = CountPendingArcaInSnapshot(snap);
                    r["razonSocialActiva"] = rsBoot;
                    r["puntosVentaSucursal"] = pvListBoot;
                    r["puntoVentaActivo"] = SharedLocalDatabase.GetPuntoVentaForSucursal(snap, defSucBoot, pcPvBoot);
                    r["cloudOnline"] = _cloudSync == null || _cloudSync.IsCloudOnline;
                    r["cloudHydrated"] = _cloudSync == null || _cloudSync.HasCompletedInitialCloudPull;
                    r["colaNubePendienteCount"] = SharedLocalDatabase.GetObjList(snap, "colaNubePendiente").Count;
                    return r;
                }

                if (path == "/api/pc-settings")
                {
                    var saved = _db.SavePcSettings(body);
                    var r = new Dictionary<string, object>();
                    r["ok"] = true;
                    r["pcSettings"] = saved;
                    return r;
                }

                if (path == "/api/pc-assign-branch") return ApiAssignBranchToPc(body);
                if (path == "/api/admin/arquear-caja") return ApiArquearCajaAdmin(body);

                if (path == "/api/auth/login") return ApiLogin(body);
                if (path == "/api/auth/verify-supervisor") return ApiVerifySupervisor(body);
                if (path == "/api/auditoria/evento") return ApiLogAuditEvent(body);
                if (path == "/api/host/allow-exit") return ApiAllowHostExit(body);

                if (path == "/api/update/status")
                {
                    if (_onGetUpdateStatus != null) return _onGetUpdateStatus();
                    return new Dictionary<string, object> { { "ok", true }, { "updateAvailable", false }, { "currentVersion", ReadInstalledAppVersion() } };
                }
                if (path == "/api/update/apply")
                {
                    if (_onApplyUpdate != null) return _onApplyUpdate();
                    return ErrorResp("Actualizador no disponible en este entorno.");
                }

                if (path == "/api/caja/abrir") return ApiAbrirCaja(body);
                if (path == "/api/caja/estado") return ApiEstadoCaja(body);
                if (path == "/api/caja/movimiento") return ApiMovimientoCaja(body);
                if (path == "/api/caja/cerrar") return ApiCerrarCaja(body);

                if (path == "/api/ventas/crear") return ApiCrearVenta(body);
                if (path == "/api/ventas/cambiar-pago") return ApiCambiarPagoVenta(body);
                if (path == "/api/ventas/anular") return ApiAnularVenta(body);

                if (path == "/api/articulos/siguiente-codigo")
                {
                    var snap = _db.ReadDbSnapshot();
                    string rubroQ = SharedLocalDatabase.Str(body, "rubro", "ALMACEN");
                    string prefQ = SharedLocalDatabase.GetSectorPrefix(rubroQ);
                    int minPlu, maxPlu;
                    SharedLocalDatabase.GetBalanzaRangeForSector(rubroQ, out minPlu, out maxPlu);
                    bool defBalanza = (prefQ != "A");
                    bool defPesable = (prefQ == "C" || prefQ == "F" || prefQ == "V");
                    var rSig = new Dictionary<string, object>();
                    rSig["ok"] = true;
                    rSig["prefijo"] = prefQ;
                    rSig["codigoInterno"] = SharedLocalDatabase.NextArticleCodeForSector(snap, rubroQ);
                    rSig["codigoBalanza"] = SharedLocalDatabase.NextBalanzaCodeForSector(snap, rubroQ);
                    rSig["rangoBalanza"] = minPlu + " - " + maxPlu;
                    rSig["defaultTipoCodigo"] = defBalanza ? "BALANZA" : "ENVASE";
                    rSig["defaultPesable"] = defPesable;
                    return rSig;
                }
                if (path == "/api/articulos/guardar") return ApiGuardarArticulo(body);
                if (path == "/api/articulos/precio-sucursal") return ApiCambiarPrecioSucursal(body);
                if (path == "/api/articulos/ajuste-masivo") return ApiAjusteMasivoPrecios(body);
                if (path == "/api/articulos/aumento-masivo") return ApiAjusteMasivoPrecios(body);
                if (path == "/api/articulos/importar-masivo") return ApiImportarArticulosMasivo(body);
                if (path == "/api/articulos/marcar-etiquetas-impresas") return ApiMarcarEtiquetasImpresas(body);

                if (path == "/api/promociones/guardar") return ApiGuardarPromocion(body);
                if (path == "/api/promociones/eliminar") return ApiEliminarPromocion(body);

                if (path == "/api/arca/estado-conexion") return ApiSetEstadoConexionArca(body);
                if (path == "/api/arca/procesar-cola") return ProcessPendingArcaQueue();
                if (path == "/api/arca/probar-conexion") return ApiProbarConexionArca(body);

                if (path == "/api/clientes/guardar") return ApiGuardarCliente(body);
                if (path == "/api/clientes/pago-ctacte") return ApiPagoCtaCte(body);

                if (path == "/api/compras/guardar") return ApiGuardarCompra(body);
                if (path == "/api/proveedores/guardar") return ApiGuardarProveedor(body);

                if (path == "/api/interpases/crear") return ApiCrearInterpase(body);
                if (path == "/api/interpases/recibir") return ApiRecibirInterpase(body);
                if (path == "/api/interpases/completar-produccion") return ApiCompletarProduccionInterpase(body);
                if (path == "/api/interpases/editar") return ApiEditarInterpase(body);
                if (path == "/api/interpases/anular") return ApiAnularInterpase(body);

                if (path == "/api/tesoreria/confirmar-retiro") return ApiConfirmarRetiroTesoreria(body);
                if (path == "/api/tesoreria/movimiento") return ApiMovimientoTesoreriaCentral(body);

                if (path == "/api/rrhh/empleado") return ApiGuardarEmpleado(body);
                if (path == "/api/rrhh/novedad") return ApiGuardarNovedadRrhh(body);
                if (path == "/api/rrhh/novedad-pos") return ApiGuardarNovedadPos(body);
                if (path == "/api/rrhh/banco-horas") return ApiGuardarBancoHorasPos(body);

                if (path == "/api/usuarios/guardar") return ApiGuardarUsuario(body);
                if (path == "/api/usuarios/regenerar-llavero") return ApiRegenerarLlavero(body);
                if (path == "/api/sucursales/guardar") return ApiGuardarSucursal(body);
                if (path == "/api/arca/guardar") return ApiGuardarArca(body);
                if (path == "/api/arca/razon-social/guardar") return ApiGuardarRazonSocial(body);
                if (path == "/api/arca/razon-social/eliminar") return ApiEliminarRazonSocial(body);

                if (path == "/api/print") return ApiPrintTicket(body);
                if (path == "/api/cloud/sync-now")
                {
                    bool ok = _cloudSync != null && _cloudSync.PullAllFromUnifiedCloud(true);
                    var rSync = new Dictionary<string, object>();
                    rSync["ok"] = true;
                    rSync["synced"] = ok;
                    rSync["db"] = SanitizeSnapshotForClient(_db.ReadDbSnapshot());
                    return rSync;
                }
                if (path == "/api/demo/reset") return _db.ResetDemoTransactions(SharedLocalDatabase.Bool(body, "keepPrices", true));

                return ErrorResp("Ruta API no encontrada: " + path);
            }
            catch (Exception ex)
            {
                return ErrorResp(ex.Message);
            }
        }

        private static Dictionary<string, object> ErrorResp(string msg)
        {
            var d = new Dictionary<string, object>();
            d["ok"] = false;
            d["error"] = msg;
            return d;
        }

        // ==================== AUTH & SUPERVISOR KEYCHAIN ====================
        private Dictionary<string, object> ApiLogin(Dictionary<string, object> body)
        {
            string userIdOrName = SharedLocalDatabase.Str(body, "user", "").Trim();
            string pinOrSecret = SharedLocalDatabase.Str(body, "secret", "").Trim();
            var snap = _db.ReadDbSnapshot();
            var users = SharedLocalDatabase.GetObjList(snap, "usuarios");

            if (!string.IsNullOrEmpty(userIdOrName) && !string.IsNullOrEmpty(pinOrSecret))
            {
                foreach (object o in users)
                {
                    var u = o as Dictionary<string, object>;
                    if (u == null || !SharedLocalDatabase.Bool(u, "activo", true)) continue;

                    string uid = SharedLocalDatabase.Str(u, "id", "");
                    string uname = SharedLocalDatabase.Str(u, "username", "");
                    string pin = SharedLocalDatabase.Str(u, "pin", "");

                    bool matchUser = string.Equals(uid, userIdOrName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(uname, userIdOrName, StringComparison.OrdinalIgnoreCase);

                    if (matchUser && !string.IsNullOrEmpty(pin) && pin == pinOrSecret)
                    {
                        var safeUser = CloneWithoutPin(u);
                        var r = new Dictionary<string, object>();
                        r["ok"] = true;
                        r["user"] = safeUser;
                        return r;
                    }
                }
            }

            // Autenticación unificada contra sistema_usuarios del Panel Administrativo Unificado (con caché segura offline)
            if (!string.IsNullOrEmpty(userIdOrName) && !string.IsNullOrEmpty(pinOrSecret))
            {
                if (_cloudSync != null)
                {
                    var cloudUser = _cloudSync.TryAuthenticateInternalUser(userIdOrName, pinOrSecret);
                    if (cloudUser != null)
                    {
                        CacheOfflineInternalUser(userIdOrName, pinOrSecret, cloudUser);
                        var rCloud = new Dictionary<string, object>();
                        rCloud["ok"] = true;
                        rCloud["user"] = cloudUser;
                        return rCloud;
                    }
                }

                // Fallback 100% offline: validar contra hash SHA-256 cacheado del último login online en esta PC
                var offlineUser = TryVerifyOfflineInternalUser(snap, userIdOrName, pinOrSecret);
                if (offlineUser != null)
                {
                    var rOff = new Dictionary<string, object>();
                    rOff["ok"] = true;
                    rOff["offlineLogin"] = true;
                    rOff["user"] = offlineUser;
                    return rOff;
                }
            }

            return ErrorResp("Usuario, PIN o clave incorrectos.");
        }

        private void CacheOfflineInternalUser(string username, string secret, Dictionary<string, object> userObj)
        {
            try
            {
                string key = (username ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(key) || userObj == null) return;
                string hash = SharedLocalDatabase.HashSecretSha256(key, secret);
                _db.Mutate(db =>
                {
                    var cache = SharedLocalDatabase.GetDict(db, "offlineInternalUsers");
                    var rec = new Dictionary<string, object>();
                    rec["hash"] = hash;
                    rec["user"] = userObj;
                    rec["cachedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    cache[key] = rec;
                    return null;
                });
            }
            catch { }
        }

        private static Dictionary<string, object> TryVerifyOfflineInternalUser(Dictionary<string, object> snap, string username, string secret)
        {
            try
            {
                if (snap == null || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(secret)) return null;
                var cache = SharedLocalDatabase.GetDict(snap, "offlineInternalUsers");
                string key = username.Trim().ToLowerInvariant();
                if (!cache.ContainsKey(key)) return null;
                var rec = cache[key] as Dictionary<string, object>;
                if (rec == null) return null;
                string expected = SharedLocalDatabase.Str(rec, "hash", "");
                string actual = SharedLocalDatabase.HashSecretSha256(key, secret);
                if (!string.IsNullOrEmpty(expected) && string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                {
                    return rec.ContainsKey("user") ? rec["user"] as Dictionary<string, object> : null;
                }
            }
            catch { }
            return null;
        }

        private Dictionary<string, object> ApiVerifySupervisor(Dictionary<string, object> body)
        {
            string secret = SharedLocalDatabase.Str(body, "secret", "").Trim();
            string motivo = SharedLocalDatabase.Str(body, "motivo", "Autorización en Caja");
            string cajero = SharedLocalDatabase.Str(body, "cajero", "Cajero");
            string sucursal = SharedLocalDatabase.Str(body, "sucursalNombre", "");

            if (string.IsNullOrEmpty(secret)) return ErrorResp("Ingrese clave o PIN de supervisor.");

            return _db.Mutate(db =>
            {
                var users = SharedLocalDatabase.GetObjList(db, "usuarios");
                foreach (object o in users)
                {
                    var u = o as Dictionary<string, object>;
                    if (u == null || !SharedLocalDatabase.Bool(u, "activo", true)) continue;
                    string rol = SharedLocalDatabase.Str(u, "rol", "").ToUpperInvariant();
                    if (rol != "ADMIN" && rol != "SUPERVISOR") continue;

                    string pin = SharedLocalDatabase.Str(u, "pin", "");

                    if (!string.IsNullOrEmpty(pin) && pin == secret)
                    {
                        string supNom = SharedLocalDatabase.Str(u, "nombre", "");
                        SharedLocalDatabase.AddAudit(
                            db,
                            supNom,
                            "AUTORIZACION_SUPERVISOR",
                            "POS Caja",
                            string.Format("[PIN] Autorizó: {0} (Solicitó: {1} · {2})", motivo, cajero, sucursal),
                            null);

                        var supInfo = CloneWithoutPin(u);
                        supInfo["metodo"] = "CLAVE_PIN";
                        var r = new Dictionary<string, object>();
                        r["ok"] = true;
                        r["supervisor"] = supInfo;
                        return r;
                    }
                }

                // Permitir también usuario:clave o clave de admin del Panel Unificado
                if (_cloudSync != null)
                {
                    string tryUser = SharedLocalDatabase.Str(body, "username", "admin");
                    string tryPass = secret;
                    int colonIdx = secret.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        tryUser = secret.Substring(0, colonIdx).Trim();
                        tryPass = secret.Substring(colonIdx + 1);
                    }
                    var cu = _cloudSync.TryAuthenticateInternalUser(tryUser, tryPass);
                    if (cu != null)
                    {
                        string supNom = SharedLocalDatabase.Str(cu, "nombre", tryUser);
                        SharedLocalDatabase.AddAudit(db, supNom, "AUTORIZACION_SUPERVISOR", "POS Caja",
                            string.Format("[USUARIO UNIFICADO] Autorizó: {0} (Solicitó: {1} · {2})", motivo, cajero, sucursal), null);
                        cu["metodo"] = "CLAVE_SISTEMA";
                        var rc = new Dictionary<string, object>();
                        rc["ok"] = true;
                        rc["supervisor"] = cu;
                        return rc;
                    }
                }

                SharedLocalDatabase.AddAudit(db, cajero, "AUTORIZACION_RECHAZADA", "POS Caja", "Clave o PIN inválido para: " + motivo, null);
                return ErrorResp("Clave o PIN inválido (o sin permisos de Supervisor).");
            });
        }

        private static Dictionary<string, object> CloneWithoutPin(Dictionary<string, object> u)
        {
            var c = new Dictionary<string, object>();
            foreach (var kv in u)
            {
                if (kv.Key == "pin" || kv.Key == "llaveroCodigo") continue;
                c[kv.Key] = kv.Value;
            }
            return c;
        }

        private static string BuildPuestoKey(string sucId, string cajaNumero)
        {
            string s = string.IsNullOrWhiteSpace(sucId) ? "SUC-01" : sucId.Trim().ToUpperInvariant();
            string c = string.IsNullOrWhiteSpace(cajaNumero) ? "CAJA-01" : cajaNumero.Trim().ToUpperInvariant().Replace(" ", "-");
            return s + "__" + c;
        }

        private static Dictionary<string, object> ResolveOpenCaja(Dictionary<string, object> cajas, string sucId, string cajaNumero)
        {
            string pKey = BuildPuestoKey(sucId, cajaNumero);
            if (cajas.ContainsKey(pKey) && cajas[pKey] is Dictionary<string, object>)
                return (Dictionary<string, object>)cajas[pKey];
            if (cajas.ContainsKey(sucId) && cajas[sucId] is Dictionary<string, object>)
                return (Dictionary<string, object>)cajas[sucId];
            return null;
        }

        // Asignación de Sucursal y N° de Caja a esta PC (Exclusivo Administrador)
        private Dictionary<string, object> ApiAssignBranchToPc(Dictionary<string, object> body)
        {
            string secret = SharedLocalDatabase.Str(body, "adminSecret", "").Trim();
            string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01").Trim();
            string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01").Trim();
            if (string.IsNullOrEmpty(cajaNumero)) cajaNumero = "Caja 01";

            var snap = _db.ReadDbSnapshot();
            Dictionary<string, object> adminUser = null;
            foreach (object o in SharedLocalDatabase.GetObjList(snap, "usuarios"))
            {
                var u = o as Dictionary<string, object>;
                if (u == null || !SharedLocalDatabase.Bool(u, "activo", true)) continue;
                if (SharedLocalDatabase.Str(u, "rol", "").ToUpperInvariant() != "ADMIN") continue;
                string pin = SharedLocalDatabase.Str(u, "pin", "");
                if (!string.IsNullOrEmpty(pin) && pin == secret)
                {
                    adminUser = u;
                    break;
                }
            }
            if (adminUser == null)
            {
                string admUser = SharedLocalDatabase.Str(body, "adminUsername", "admin");
                string admPass = secret;
                int cIdx = secret.IndexOf(':');
                if (cIdx > 0) { admUser = secret.Substring(0, cIdx).Trim(); admPass = secret.Substring(cIdx + 1); }
                if (_cloudSync != null)
                {
                    var cu = _cloudSync.TryAuthenticateInternalUser(admUser, admPass);
                    if (cu != null && SharedLocalDatabase.Str(cu, "rol", "") == "ADMIN")
                    {
                        CacheOfflineInternalUser(admUser, admPass, cu);
                        adminUser = cu;
                    }
                }
                if (adminUser == null)
                {
                    var offAdm = TryVerifyOfflineInternalUser(snap, admUser, admPass);
                    if (offAdm != null && SharedLocalDatabase.Str(offAdm, "rol", "") == "ADMIN") adminUser = offAdm;
                }
            }
            if (adminUser == null)
                return ErrorResp("Se requiere clave o PIN de ADMINISTRADOR del sistema para cambiar la sucursal asignada a esta PC.");

            string targetSucName = GetSucursalName(snap, sucId);
            if (SharedLocalDatabase.IsCentroReceptorName(targetSucName))
                return ErrorResp(targetSucName + " es un centro receptor/producción y no puede asignarse como punto de venta al público.");

            int pvFiscalSel = SharedLocalDatabase.IntVal(body, "puntoVentaFiscal");
            var availPvs = SharedLocalDatabase.GetPuntosVentaForSucursal(snap, sucId);
            if (pvFiscalSel <= 0 && availPvs.Count > 0) pvFiscalSel = availPvs[0];

            var patch = new Dictionary<string, object>();
            patch["sucursalDefault"] = sucId;
            patch["cajaNumero"] = cajaNumero;
            patch["puntoVentaFiscal"] = pvFiscalSel;
            patch["puestoAsignadoPorAdmin"] = true;
            var saved = _db.SavePcSettings(patch);

            _db.Mutate(db =>
            {
                string pvInfo = pvFiscalSel > 0 ? (" · PV Fiscal " + pvFiscalSel.ToString("D4")) : "";
                SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(adminUser, "nombre", "Admin"), "ASIGNACION_PUESTO_PC", "Configuración PC",
                    string.Format("Asignó esta terminal a {0} ({1}{2})", GetSucursalName(db, sucId), cajaNumero, pvInfo), null);
                return null;
            });

            var r = new Dictionary<string, object>();
            r["ok"] = true;
            r["pcSettings"] = saved;
            return r;
        }

        // Arqueo y corrección administrativa de una caja cerrada (Arqueadora)
        private Dictionary<string, object> ApiArquearCajaAdmin(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string cierreId = SharedLocalDatabase.Str(body, "cierreId", "");
                var cierre = FindById(SharedLocalDatabase.GetObjList(db, "cierresCaja"), cierreId);
                if (cierre == null) return ErrorResp("Cierre de caja no encontrado.");

                // Preservar valores declarados originalmente por el cajero si aún no estaban guardados
                if (!cierre.ContainsKey("efectivoDeclaradoCajero"))
                    cierre["efectivoDeclaradoCajero"] = SharedLocalDatabase.Num(cierre, "efectivoContado");
                if (!cierre.ContainsKey("tarjetaDeclaradaCajero"))
                    cierre["tarjetaDeclaradaCajero"] = SharedLocalDatabase.Num(cierre, "tarjetaContada");
                if (!cierre.ContainsKey("diferenciaOriginalCajero"))
                    cierre["diferenciaOriginalCajero"] = SharedLocalDatabase.Num(cierre, "diferencia");

                double fondoIni = SharedLocalDatabase.Num(cierre, "fondoInicial");
                double efvoSist = SharedLocalDatabase.Num(cierre, "efectivoEsperado");
                double tarjSist = SharedLocalDatabase.Num(cierre, "tarjetaEsperada");
                double transfSist = SharedLocalDatabase.Num(cierre, "transferenciaEsperada");
                double ctaCteSist = SharedLocalDatabase.Num(cierre, "ventasCtaCte");
                double cobrosEfvo = SharedLocalDatabase.Num(cierre, "cobrosCtaCteEfectivo");
                double totRetiros = SharedLocalDatabase.Num(cierre, "totalRetiros");
                double egrEfvo = SharedLocalDatabase.Num(cierre, "egresosEfectivo");
                double totMostrador = SharedLocalDatabase.Num(cierre, "totalVentasMostrador");
                double totIngresosCaja = SharedLocalDatabase.Num(cierre, "totalIngresosCaja");

                double nuevoEfvo = SharedLocalDatabase.Num(body, "efectivoArqueado");
                double nuevaTarj = SharedLocalDatabase.Num(body, "tarjetaArqueada");
                double nuevaTransf = body.ContainsKey("transferenciaArqueada")
                    ? SharedLocalDatabase.Num(body, "transferenciaArqueada")
                    : transfSist;

                double difEfvo = Math.Round(nuevoEfvo - efvoSist, 2);
                double difTarj = Math.Round(nuevaTarj - tarjSist, 2);
                double difTransf = Math.Round(nuevaTransf - transfSist, 2);

                double totalJustificado = Math.Round(
                    (nuevoEfvo - fondoIni - cobrosEfvo - totIngresosCaja) + nuevaTarj + nuevaTransf + ctaCteSist + totRetiros + egrEfvo, 2);
                double difFinal = Math.Round(totalJustificado - totMostrador, 2);

                string resultado = "CONTROLADA";
                if (difFinal > 0.01) resultado = "A_FAVOR";
                else if (difFinal < -0.01) resultado = "EN_CONTRA";

                string arqueadora = SharedLocalDatabase.Str(body, "arqueadoPor", "Arqueadora / Administración");
                string notas = SharedLocalDatabase.Str(body, "notasArqueo", "");

                cierre["efectivoContado"] = nuevoEfvo;
                cierre["diferenciaEfectivo"] = difEfvo;
                cierre["tarjetaContada"] = nuevaTarj;
                cierre["diferenciaTarjeta"] = difTarj;
                cierre["transferenciaContada"] = nuevaTransf;
                cierre["diferenciaTransferencia"] = difTransf;
                cierre["totalJustificado"] = totalJustificado;
                cierre["montoNetoCaja"] = Math.Round(totMostrador + totIngresosCaja - ctaCteSist - egrEfvo - totRetiros, 2);
                if (!cierre.ContainsKey("totalVentasBruto"))
                    cierre["totalVentasBruto"] = Math.Round(totMostrador + SharedLocalDatabase.Num(cierre, "totalVentasDelivery") + SharedLocalDatabase.Num(cierre, "totalAnuladosMonto"), 2);
                cierre["diferencia"] = difFinal;
                cierre["estadoArqueo"] = "ARQUEADA";
                cierre["resultadoArqueo"] = resultado;
                cierre["arqueadoPor"] = arqueadora;
                cierre["fechaHoraArqueo"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                cierre["notasArqueo"] = notas;

                SharedLocalDatabase.AddAudit(db, arqueadora, "CAJA_ARQUEADA", "Control de Cajas",
                    string.Format("Cierre #{0} ({1} · {2}) -> {3} (Dif. Final: $ {4:N2} · Efvo: $ {5:N2} · Tarj: $ {6:N2}) {7}",
                    cierre["numero"], cierre["sucursalNombre"], SharedLocalDatabase.Str(cierre, "cajaNumero", "Caja 01"),
                    resultado, difFinal, nuevoEfvo, nuevaTarj, string.IsNullOrEmpty(notas) ? "" : "· Obs: " + notas), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["cierre"] = cierre;
                if (_cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(false, true, true, false, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("AUDITORIA_SISTEMA", new Dictionary<string, object>
                    {
                        { "usuario", arqueadora }, { "accion", "ARQUEO_CAJA" },
                        { "entidad", "Cierre #" + cierre["numero"] },
                        { "detalle", string.Format("{0} -> {1} (Dif: $ {2:N2})", cierre["sucursalNombre"], resultado, difFinal) }
                    });
                }
                return r;
            });
        }

        // ==================== CAJA / TURNO ====================
        private static double CalcEfectivoDisponibleTurno(Dictionary<string, object> db, Dictionary<string, object> caja)
        {
            if (caja == null) return 0;
            string turnoId = SharedLocalDatabase.Str(caja, "turnoId", "");
            string sucId = SharedLocalDatabase.Str(caja, "sucursalId", "");
            double efvo = SharedLocalDatabase.Num(caja, "fondoInicial");

            foreach (object vo in SharedLocalDatabase.GetObjList(db, "ventas"))
            {
                var v = vo as Dictionary<string, object>;
                if (v == null) continue;
                if (SharedLocalDatabase.Str(v, "estado", "ACTIVA").ToUpperInvariant() != "ACTIVA") continue;
                if (!string.IsNullOrEmpty(turnoId) && SharedLocalDatabase.Str(v, "turnoId", "") != turnoId) continue;
                if (string.IsNullOrEmpty(turnoId) && SharedLocalDatabase.Str(v, "sucursalId", "") != sucId) continue;
                double totV = SharedLocalDatabase.Num(v, "total");
                double vuelto = SharedLocalDatabase.Num(v, "vuelto");
                if (v.ContainsKey("pagos") && v["pagos"] is IEnumerable && !(v["pagos"] is string))
                {
                    double efvoV = 0;
                    foreach (object po in (IEnumerable)v["pagos"])
                    {
                        var pd = po as Dictionary<string, object>;
                        if (pd == null) continue;
                        if (SharedLocalDatabase.Str(pd, "metodo", "").ToUpperInvariant() == "EFECTIVO")
                            efvoV += SharedLocalDatabase.Num(pd, "monto");
                    }
                    efvo += Math.Max(0, efvoV - vuelto);
                }
                else if (SharedLocalDatabase.Str(v, "metodoPagoResumen", "").ToUpperInvariant().Contains("EFECTIVO"))
                {
                    efvo += totV;
                }
            }

            foreach (object mo in SharedLocalDatabase.GetObjList(db, "movimientosCajaSucursal"))
            {
                var m = mo as Dictionary<string, object>;
                if (m == null) continue;
                if (!string.IsNullOrEmpty(turnoId) && SharedLocalDatabase.Str(m, "turnoId", "") != turnoId) continue;
                if (string.IsNullOrEmpty(turnoId) && SharedLocalDatabase.Str(m, "sucursalId", "") != sucId) continue;
                if (!SharedLocalDatabase.Bool(m, "afectaEfectivo", true)) continue;
                string grp = SharedLocalDatabase.Str(m, "grupo", "").ToUpperInvariant();
                string tp = SharedLocalDatabase.Str(m, "tipo", "").ToUpperInvariant();
                double amt = SharedLocalDatabase.Num(m, "monto");
                if (grp == "INGRESO" || tp == "INGRESO_CAJA" || (tp == "COBRO_CTACTE" && SharedLocalDatabase.Str(m, "metodo", "").ToUpperInvariant() == "EFECTIVO"))
                    efvo += amt;
                else if (grp == "EGRESO" || grp == "RETIRO" || tp == "RETIRO_TESORERIA" || tp == "GASTO_SUCURSAL" || tp == "ADELANTO_EMPLEADO" || tp == "PAGO_COMPRA_LOCAL")
                    efvo -= amt;
            }
            return Math.Round(Math.Max(0, efvo), 2);
        }

        private static double? GetExpectedSaldoInicialForPuesto(Dictionary<string, object> db, string pKey)
        {
            var ultMap = SharedLocalDatabase.GetDict(db, "ultimoSaldoDejadoPorPuesto");
            if (ultMap.ContainsKey(pKey) && ultMap[pKey] != null)
                return SharedLocalDatabase.Num(ultMap, pKey);

            foreach (object co in SharedLocalDatabase.GetObjList(db, "cierresCaja"))
            {
                var c = co as Dictionary<string, object>;
                if (c == null) continue;
                if (string.Equals(SharedLocalDatabase.Str(c, "puestoKey", ""), pKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (c.ContainsKey("saldoDejadoEnCaja") && c["saldoDejadoEnCaja"] != null)
                        return SharedLocalDatabase.Num(c, "saldoDejadoEnCaja");
                    return null;
                }
            }
            return null;
        }

        private Dictionary<string, object> ApiEstadoCaja(Dictionary<string, object> body)
        {
            var snap = _db.ReadDbSnapshot();
            string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
            string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
            string pKey = BuildPuestoKey(sucId, cajaNumero);
            var caja = ResolveOpenCaja(SharedLocalDatabase.GetDict(snap, "cajasAbiertas"), sucId, cajaNumero);
            double? saldoEsperado = _cloudSync != null ? _cloudSync.FetchUltimoSaldoDejado(pKey) : null;
            if (!saldoEsperado.HasValue) saldoEsperado = GetExpectedSaldoInicialForPuesto(snap, pKey);
            var r = new Dictionary<string, object>();
            r["ok"] = true;
            r["abierta"] = (caja != null);
            r["caja"] = caja;
            r["efectivoDisponible"] = caja != null ? CalcEfectivoDisponibleTurno(snap, caja) : 0.0;
            r["saldoAnteriorDejado"] = saldoEsperado.HasValue ? (object)saldoEsperado.Value : null;
            return r;
        }

        private Dictionary<string, object> ApiAbrirCaja(Dictionary<string, object> body)
        {
            string sucIdPre = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
            string cajaNumPre = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
            string pKeyPre = BuildPuestoKey(sucIdPre, cajaNumPre);
            string cajeroIdPre = SharedLocalDatabase.Str(body, "cajeroId", "").Trim();
            string cajeroNomPre = SharedLocalDatabase.Str(body, "cajeroNombre", "Cajero").Trim();
            double fondoPre = SharedLocalDatabase.Num(body, "fondoInicial");

            // Verificar en vivo contra Supabase antes de abrir (evita doble apertura en red)
            if (_cloudSync != null)
            {
                var liveOpen = _cloudSync.FetchOpenTurnosLive();
                foreach (var t in liveOpen)
                {
                    string pk = SharedLocalDatabase.Str(t, "puesto_key", "");
                    string tCid = SharedLocalDatabase.Str(t, "cajero_id", "");
                    string tCnom = SharedLocalDatabase.Str(t, "cajero_nombre", "");
                    string tSucNom = SharedLocalDatabase.Str(t, "sucursal_nombre", SharedLocalDatabase.Str(t, "sucursal_id", ""));
                    string tCajaNum = SharedLocalDatabase.Str(t, "caja_numero", "Caja 01");
                    if (string.Equals(pk, pKeyPre, StringComparison.OrdinalIgnoreCase))
                    {
                        return ErrorResp("Esta caja ya tiene un turno abierto por " + tCnom + ". Debe cerrarla primero.");
                    }
                    bool sameCashier = (!string.IsNullOrEmpty(cajeroIdPre) && !string.IsNullOrEmpty(tCid) && string.Equals(cajeroIdPre, tCid, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(cajeroNomPre) && string.Equals(UnifiedCloudSync.NormalizeKey(cajeroNomPre), UnifiedCloudSync.NormalizeKey(tCnom), StringComparison.OrdinalIgnoreCase));
                    if (sameCashier)
                    {
                        return ErrorResp("El cajero " + cajeroNomPre + " ya tiene una caja abierta en " + tSucNom + " — " + tCajaNum + ". Debe cerrar ese turno antes de abrir otro punto de venta.");
                    }
                }

                double? cloudSaldo = _cloudSync.FetchUltimoSaldoDejado(pKeyPre);
                if (cloudSaldo.HasValue && Math.Abs(fondoPre - cloudSaldo.Value) > 0.01)
                {
                    return ErrorResp(string.Format("El fondo inicial ($ {0:N2}) debe coincidir con el saldo dejado en caja en el cierre anterior ($ {1:N2}).", fondoPre, cloudSaldo.Value));
                }
            }

            var resp = _db.Mutate(db =>
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                string pKey = BuildPuestoKey(sucId, cajaNumero);
                string sucNom = GetSucursalName(db, sucId);
                string cajeroId = SharedLocalDatabase.Str(body, "cajeroId", "").Trim();
                string cajeroNombre = SharedLocalDatabase.Str(body, "cajeroNombre", "Cajero").Trim();
                double fondoInicial = SharedLocalDatabase.Num(body, "fondoInicial");
                if (fondoInicial < 0) return ErrorResp("El fondo inicial no puede ser negativo.");

                var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                // Verificar localmente que la caja no esté abierta ni el cajero tenga otra abierta
                foreach (var kv in cajas)
                {
                    var ca = kv.Value as Dictionary<string, object>;
                    if (ca == null) continue;
                    string existPk = SharedLocalDatabase.Str(ca, "puestoKey", kv.Key);
                    string existCid = SharedLocalDatabase.Str(ca, "cajeroId", "");
                    string existCnom = SharedLocalDatabase.Str(ca, "cajeroNombre", "");
                    if (string.Equals(existPk, pKey, StringComparison.OrdinalIgnoreCase))
                        return ErrorResp("Esta caja ya tiene un turno abierto por " + existCnom + ". Debe cerrarla primero.");
                    bool sameCashier = (!string.IsNullOrEmpty(cajeroId) && !string.IsNullOrEmpty(existCid) && string.Equals(cajeroId, existCid, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(cajeroNombre) && string.Equals(UnifiedCloudSync.NormalizeKey(cajeroNombre), UnifiedCloudSync.NormalizeKey(existCnom), StringComparison.OrdinalIgnoreCase));
                    if (sameCashier)
                        return ErrorResp("El cajero " + cajeroNombre + " ya tiene una caja abierta en " + SharedLocalDatabase.Str(ca, "sucursalNombre", "") + " — " + SharedLocalDatabase.Str(ca, "cajaNumero", "Caja 01") + ". Debe cerrar ese turno primero.");
                }

                double? localExpected = GetExpectedSaldoInicialForPuesto(db, pKey);
                if (localExpected.HasValue && Math.Abs(fondoInicial - localExpected.Value) > 0.01)
                {
                    return ErrorResp(string.Format("El fondo inicial ($ {0:N2}) debe coincidir con el saldo dejado en caja en el cierre anterior ($ {1:N2}).", fondoInicial, localExpected.Value));
                }

                string turnoId = "TURNO-" + pKey + "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                var caja = new Dictionary<string, object>();
                caja["turnoId"] = turnoId;
                caja["puestoKey"] = pKey;
                caja["cajaNumero"] = cajaNumero;
                caja["sucursalId"] = sucId;
                caja["sucursalNombre"] = sucNom;
                caja["cajeroId"] = cajeroId;
                caja["cajeroNombre"] = cajeroNombre;
                caja["fechaApertura"] = DateTime.Now.ToString("yyyy-MM-dd");
                caja["horaApertura"] = DateTime.Now.ToString("HH:mm");
                caja["fondoInicial"] = fondoInicial;
                caja["observaciones"] = SharedLocalDatabase.Str(body, "observaciones", "");

                cajas[pKey] = caja;
                if (cajas.ContainsKey(sucId)) cajas.Remove(sucId);

                SharedLocalDatabase.AddAudit(db, cajeroNombre, "APERTURA_CAJA", "POS Caja",
                    string.Format("{0} ({1}) · Fondo inicial: $ {2:N2}", sucNom, cajaNumero, fondoInicial), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["caja"] = caja;
                return r;
            });
            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.PushPosStateAsync(true, false, true, false, false);
            }
            return resp;
        }

        private Dictionary<string, object> ApiMovimientoCaja(Dictionary<string, object> body)
        {
            Dictionary<string, object> cloudActionPayload = null;
            string cloudActionType = null;

            var resp = _db.Mutate(db =>
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                string sucNom = GetSucursalName(db, sucId);
                var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                var cajaActiva = ResolveOpenCaja(cajas, sucId, cajaNumero);
                if (cajaActiva == null)
                    return ErrorResp("CAJA_CERRADA: Debe abrir la caja antes de registrar gastos, adelantos o retiros.");
                string turnoId = SharedLocalDatabase.Str(cajaActiva, "turnoId", "SIN-TURNO");

                string tipo = SharedLocalDatabase.Str(body, "tipo", "GASTO_SUCURSAL").ToUpperInvariant();
                double monto = SharedLocalDatabase.Num(body, "monto");
                if (monto <= 0) return ErrorResp("El monto debe ser mayor a cero.");

                // Validar efectivo disponible real antes de permitir cualquier gasto, adelanto o retiro
                if (tipo != "INGRESO_CAJA" && tipo != "MERCADERIA_EMPLEADO")
                {
                    double efvoDisp = CalcEfectivoDisponibleTurno(db, cajaActiva);
                    if (monto > efvoDisp + 0.009)
                    {
                        return ErrorResp(string.Format("Efectivo insuficiente en caja. Disponible actual: $ {0:N2} (intentó retirar/gastar $ {1:N2}).", efvoDisp, monto));
                    }
                }

                string today = DateTime.Now.ToString("yyyy-MM-dd");
                string hora = DateTime.Now.ToString("HH:mm");
                string cajaTitular = SharedLocalDatabase.Str(cajaActiva, "cajeroNombre", "").Trim();
                string cajero = SharedLocalDatabase.Str(body, "cajero", string.IsNullOrEmpty(cajaTitular) ? "Cajero" : cajaTitular).Trim();
                bool otroCajero = !string.IsNullOrEmpty(cajaTitular)
                    && !string.Equals(UnifiedCloudSync.NormalizeKey(cajero), UnifiedCloudSync.NormalizeKey(cajaTitular), StringComparison.OrdinalIgnoreCase);
                string registroCajero = otroCajero ? ("Caja de " + cajaTitular + " · Realizado por " + cajero) : cajero;
                string concepto = SharedLocalDatabase.Str(body, "concepto", "");
                string responsable = SharedLocalDatabase.Str(body, "responsable", cajero);

                var movs = SharedLocalDatabase.GetObjList(db, "movimientosCajaSucursal");
                var mov = new Dictionary<string, object>();
                mov["turnoId"] = turnoId;
                mov["sucursalId"] = sucId;
                mov["sucursalNombre"] = sucNom;
                mov["fecha"] = today;
                mov["hora"] = hora;
                mov["tipo"] = tipo;
                mov["cajero"] = cajero;
                mov["realizadoPor"] = cajero;
                mov["cajaTitular"] = string.IsNullOrEmpty(cajaTitular) ? cajero : cajaTitular;
                mov["operadoPorOtroCajero"] = otroCajero;
                mov["registroCajero"] = registroCajero;
                mov["responsable"] = responsable;
                mov["concepto"] = concepto;
                mov["monto"] = monto;

                if (otroCajero)
                {
                    SharedLocalDatabase.AddAudit(db, cajero, "MOVIMIENTO_EN_CAJA_AJENA", "POS Caja",
                        string.Format("{0} · {1} ($ {2:N2}) · {3}", sucNom, tipo, monto, registroCajero), null);
                }

                string uniqTag = Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
                if (tipo == "INGRESO_CAJA")
                {
                    int nro = SharedLocalDatabase.NextSeq(db, "ingreso", 101);
                    mov["id"] = "ING-" + nro + "-" + uniqTag;
                    mov["numero"] = nro;
                    mov["grupo"] = "INGRESO";
                    mov["categoria"] = SharedLocalDatabase.Str(body, "categoria", "Refuerzo / Ingreso de Efectivo");
                    mov["afectaEfectivo"] = true;
                    if (string.IsNullOrWhiteSpace(concepto)) mov["concepto"] = "Ingreso de efectivo a caja";

                    SharedLocalDatabase.AddAudit(db, cajero, "INGRESO_CAJA", "POS Caja",
                        string.Format("{0} · Ingreso #{1}: {2} ($ {3:N2}) · Resp: {4}", sucNom, nro, mov["concepto"], monto, responsable), null);
                }
                else if (tipo == "RETIRO_TESORERIA")
                {
                    int nro = SharedLocalDatabase.NextSeq(db, "retiro", 301);
                    string retId = "RET-" + nro + "-" + uniqTag;
                    mov["id"] = retId;
                    mov["numero"] = nro;
                    mov["grupo"] = "RETIRO";
                    mov["afectaEfectivo"] = true;
                    mov["estadoTesoreria"] = "PENDIENTE";
                    mov["montoOriginal"] = monto;
                    mov["montoConfirmado"] = null;
                    mov["modificadoPorTesoreria"] = false;

                    // Enlazar como PENDIENTE POR RECIBIR en Tesorería Central (no suma hasta confirmación real)
                    var pend = SharedLocalDatabase.GetObjList(db, "tesoreriaRetirosPendientes");
                    var tp = new Dictionary<string, object>();
                    tp["id"] = "TP-" + nro + "-" + uniqTag;
                    tp["retiroSucursalId"] = retId;
                    tp["turnoId"] = turnoId;
                    tp["numero"] = nro;
                    tp["sucursalId"] = sucId;
                    tp["sucursalNombre"] = sucNom;
                    tp["cajaNumero"] = cajaNumero;
                    tp["cajero"] = otroCajero ? registroCajero : cajero;
                    tp["realizadoPor"] = cajero;
                    tp["cajaTitular"] = string.IsNullOrEmpty(cajaTitular) ? cajero : cajaTitular;
                    tp["operadoPorOtroCajero"] = otroCajero;
                    tp["fecha"] = today;
                    tp["hora"] = hora;
                    tp["montoDeclarado"] = monto;
                    tp["monto"] = monto;
                    tp["montoConfirmado"] = null;
                    tp["modificadoPorTesoreria"] = false;
                    tp["responsable"] = responsable;
                    tp["concepto"] = string.IsNullOrWhiteSpace(concepto) ? "Retiro de efectivo de sucursal" : concepto;
                    tp["estado"] = "PENDIENTE";
                    pend.Insert(0, tp);

                    SharedLocalDatabase.AddAudit(db, cajero, "RETIRO_CAJA", "Tesorería / POS",
                        string.Format("Retiro #{0} en {1} por $ {2:N2} enviado a Tesorería (pendiente de recepción)", nro, sucNom, monto), null);

                    cloudActionType = "RETIRO_TESORERIA";
                    cloudActionPayload = new Dictionary<string, object>
                    {
                        { "retiroSucursalId", retId }, { "turnoId", turnoId }, { "numero", nro },
                        { "fecha", today }, { "hora", hora }, { "monto", monto },
                        { "motivo", "Retiro de Caja Sobre #" + nro + (string.IsNullOrWhiteSpace(concepto) ? "" : " — " + concepto) },
                        { "sucursalId", sucId }, { "sucursalNombre", sucNom }, { "cajaNumero", cajaNumero },
                        { "cajero", otroCajero ? registroCajero : cajero }, { "responsable", responsable }
                    };
                }
                else if (tipo == "ADELANTO_EMPLEADO" || tipo == "MERCADERIA_EMPLEADO")
                {
                    int nro = SharedLocalDatabase.NextSeq(db, "egreso", 501);
                    string empId = SharedLocalDatabase.Str(body, "empleadoId", "");
                    string empNombre = GetEmpleadoName(db, empId);
                    bool esMerc = (tipo == "MERCADERIA_EMPLEADO");

                    if (esMerc)
                    {
                        var mercItems = body.ContainsKey("itemsMercaderia") ? body["itemsMercaderia"] as IEnumerable : null;
                        int mercCount = 0;
                        if (mercItems != null)
                        {
                            foreach (object mo in mercItems)
                            {
                                var md = mo as Dictionary<string, object>;
                                if (md == null) continue;
                                mercCount++;
                                double mPu = SharedLocalDatabase.Num(md, "precioUnitario");
                                double mSub = SharedLocalDatabase.Num(md, "subtotal");
                                if (mPu <= 0 || mSub <= 0)
                                    return ErrorResp("No puede salir mercadería en $0 (" + SharedLocalDatabase.Str(md, "nombre", "artículo") + "). Cargue el precio antes de registrar.");
                            }
                        }
                        if (mercCount == 0) return ErrorResp("Agregue al menos un artículo con precio mayor a $0.");
                    }

                    mov["id"] = "EGR-" + nro + "-" + uniqTag;
                    mov["numero"] = nro;
                    mov["grupo"] = "EGRESO";
                    mov["empleadoId"] = empId;
                    mov["empleadoNombre"] = empNombre;
                    mov["afectaEfectivo"] = !esMerc; // Mercadería no saca billetes físicos del cajón, adelanto sí
                    if (body.ContainsKey("itemsMercaderia")) mov["itemsMercaderia"] = body["itemsMercaderia"];
                    mov["concepto"] = (esMerc ? "Retiro Mercadería: " : "Adelanto Efectivo: ") + empNombre + (string.IsNullOrWhiteSpace(concepto) ? "" : " (" + concepto + ")");

                    // Enlazar automáticamente con Personal y RRHH (rrhhNovedades)
                    var novs = SharedLocalDatabase.GetObjList(db, "rrhhNovedades");
                    var nov = new Dictionary<string, object>();
                    nov["id"] = "NOV-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                    nov["empleadoId"] = empId;
                    nov["empleadoNombre"] = empNombre;
                    nov["sucursalId"] = sucId;
                    nov["sucursalNombre"] = sucNom;
                    nov["fecha"] = today;
                    nov["hora"] = hora;
                    nov["periodo"] = DateTime.Now.ToString("yyyy-MM");
                    nov["tipo"] = esMerc ? "mercaderia" : "adelanto";
                    nov["signo"] = "resta";
                    nov["monto"] = monto;
                    nov["descripcion"] = mov["concepto"];
                    nov["origenCajaId"] = mov["id"];
                    nov["cajero"] = cajero;
                    if (body.ContainsKey("itemsMercaderia")) nov["items"] = body["itemsMercaderia"];
                    nov["estado"] = "pendiente";
                    novs.Insert(0, nov);

                    SharedLocalDatabase.AddAudit(db, cajero, esMerc ? "MERCADERIA_EMPLEADO" : "ADELANTO_EMPLEADO", "RRHH / POS",
                        string.Format("{0} · {1} · $ {2:N2} sincronizado con RRHH", sucNom, empNombre, monto), null);

                    cloudActionType = "RRHH_NOVEDAD";
                    cloudActionPayload = new Dictionary<string, object>
                    {
                        { "empleadoId", empId }, { "fecha", today },
                        { "tipo", esMerc ? "mercaderia" : "adelanto" }, { "monto", monto },
                        { "descripcion", "[" + sucNom + "] " + Convert.ToString(mov["concepto"]) }
                    };
                }
                else
                {
                    int nro = SharedLocalDatabase.NextSeq(db, "egreso", 501);
                    mov["id"] = "EGR-" + nro + "-" + uniqTag;
                    mov["numero"] = nro;
                    mov["grupo"] = "EGRESO";
                    mov["categoria"] = SharedLocalDatabase.Str(body, "categoria", "Gasto Operativo");
                    mov["afectaEfectivo"] = true;

                    SharedLocalDatabase.AddAudit(db, cajero, "GASTO_DIARIO", "POS Caja",
                        string.Format("{0} · {1}: {2} ($ {3:N2})", sucNom, mov["categoria"], concepto, monto), null);
                }

                movs.Insert(0, mov);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["movimiento"] = mov;
                return r;
            });

            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.PushPosStateAsync(true, false, true, false, false);
                if (!string.IsNullOrEmpty(cloudActionType) && cloudActionPayload != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction(cloudActionType, cloudActionPayload);
                }
            }
            return resp;
        }

        private Dictionary<string, object> ApiLogAuditEvent(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string usuario = SharedLocalDatabase.Str(body, "usuario", "Cajero");
                string accion = SharedLocalDatabase.Str(body, "accion", "EVENTO_CAJA");
                string modulo = SharedLocalDatabase.Str(body, "modulo", "POS Caja");
                string detalle = SharedLocalDatabase.Str(body, "detalle", "");
                SharedLocalDatabase.AddAudit(db, usuario, accion, modulo, detalle, null);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                return r;
            });
        }

        private Dictionary<string, object> ApiAllowHostExit(Dictionary<string, object> body)
        {
            string usuario = SharedLocalDatabase.Str(body, "usuario", "Operador");
            string detalle = SharedLocalDatabase.Str(body, "detalle", "Salida del Punto de Venta");
            _db.Mutate(db =>
            {
                SharedLocalDatabase.AddAudit(db, usuario, "SALIDA_SISTEMA_POS", "POS Caja", detalle, null);
                return null;
            });
            if (_onAllowExit != null)
            {
                ThreadPool.QueueUserWorkItem(_ => { Thread.Sleep(80); _onAllowExit(); });
            }
            var r = new Dictionary<string, object>();
            r["ok"] = true;
            return r;
        }

        private Dictionary<string, object> ApiCerrarCaja(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                int enPausa = SharedLocalDatabase.IntVal(body, "ticketsEnPausa");
                int sinCobrar = SharedLocalDatabase.IntVal(body, "itemsSinCobrar");
                if (enPausa > 0)
                    return ErrorResp("No se puede cerrar la caja: hay " + enPausa + " ticket(s) en pausa. Debe cobrarlos o anularlos primero.");
                if (sinCobrar > 0)
                    return ErrorResp("No se puede cerrar la caja: hay artículos cargados sin cobrar en la pantalla de venta.");

                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                string pKey = BuildPuestoKey(sucId, cajaNumero);
                var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                var caja = ResolveOpenCaja(cajas, sucId, cajaNumero);
                if (caja == null)
                    return ErrorResp("No hay una caja abierta en este puesto.");
                string turnoId = SharedLocalDatabase.Str(caja, "turnoId", "");
                int nroCierre = SharedLocalDatabase.NextSeq(db, "cierre", 10);

                double fondoIni = SharedLocalDatabase.Num(caja, "fondoInicial");
                double efvoSist = SharedLocalDatabase.Num(body, "efectivoEsperado");
                double saldoDejado = body.ContainsKey("saldoDejadoEnCaja") ? SharedLocalDatabase.Num(body, "saldoDejadoEnCaja") : 0.0;
                bool hasSobre = body.ContainsKey("efectivoRendidoSobre") && body["efectivoRendidoSobre"] != null;
                double efvoSobre = hasSobre ? SharedLocalDatabase.Num(body, "efectivoRendidoSobre") : Math.Round(Math.Max(0, SharedLocalDatabase.Num(body, "efectivoContado") - saldoDejado), 2);
                double efvoRend = hasSobre ? Math.Round(efvoSobre + saldoDejado, 2) : SharedLocalDatabase.Num(body, "efectivoContado");
                double efvoEsperadoSobre = Math.Round(efvoSist - fondoIni, 2);
                double difEfvo = Math.Round(efvoRend - efvoSist, 2);

                double tarjSist = SharedLocalDatabase.Num(body, "tarjetaEsperada");
                double tarjRend = SharedLocalDatabase.Num(body, "tarjetaContada");
                double difTarj = Math.Round(tarjRend - tarjSist, 2);

                double transfSist = SharedLocalDatabase.Num(body, "transferenciaEsperada");
                double ctaCteSist = SharedLocalDatabase.Num(body, "ventasCtaCte");
                double cobrosCtaEfvo = SharedLocalDatabase.Num(body, "cobrosCtaCteEfectivo");

                double totMostrador = SharedLocalDatabase.Num(body, "totalVentasMostrador");
                double totDelivery = SharedLocalDatabase.Num(body, "totalVentasDelivery");
                double totAnulados = SharedLocalDatabase.Num(body, "totalAnuladosMonto");
                double totBruto = Math.Round(totMostrador + totDelivery + totAnulados, 2);
                double totRetiros = SharedLocalDatabase.Num(body, "totalRetiros");
                double totEgresos = SharedLocalDatabase.Num(body, "totalEgresos");
                double egrEfvo = SharedLocalDatabase.Num(body, "egresosEfectivo");
                double totIngresosCaja = SharedLocalDatabase.Num(body, "totalIngresosCaja");

                // Prohibido cerrar la caja en cero sin movimientos ni rendición (el fondo fijo dejado por sí solo no cuenta como ingreso)
                if (totMostrador <= 0.009 && totDelivery <= 0.009 && totRetiros <= 0.009 && totEgresos <= 0.009 && totIngresosCaja <= 0.009
                    && efvoSobre <= 0.009 && tarjRend <= 0.009 && transfSist <= 0.009 && ctaCteSist <= 0.009)
                {
                    return ErrorResp("No se puede cerrar la caja en cero sin ventas, movimientos ni rendición.");
                }
                if (saldoDejado < -0.009)
                    return ErrorResp("El fondo / saldo dejado en caja no puede ser negativo.");
                if (efvoSobre < -0.009)
                    return ErrorResp("El efectivo a rendir no puede ser negativo.");
                if (!hasSobre && saldoDejado > efvoRend + 0.01)
                    return ErrorResp(string.Format("El saldo dejado en caja ($ {0:N2}) no puede superar el efectivo físico contado ($ {1:N2}).", saldoDejado, efvoRend));

                double montoNetoCaja = Math.Round(totMostrador + totIngresosCaja - ctaCteSist - egrEfvo - totRetiros, 2);

                // Balance Global contra Ventas (el fondo inicial/dejado NO suma como ingreso; efvoRend - fondoIni = efectivo neto generado en el turno):
                double totalJustificado = Math.Round(
                    (efvoRend - fondoIni - cobrosCtaEfvo - totIngresosCaja) + tarjRend + transfSist + ctaCteSist + totRetiros + egrEfvo, 2);
                double difGlobal = Math.Round(totalJustificado - totMostrador, 2);

                string cajaTitularCierre = SharedLocalDatabase.Str(caja, "cajeroNombre", "").Trim();
                string cerradoPorCierre = SharedLocalDatabase.Str(body, "cajero", cajaTitularCierre).Trim();
                if (string.IsNullOrEmpty(cajaTitularCierre)) cajaTitularCierre = cerradoPorCierre;
                bool cierrePorOtro = !string.IsNullOrEmpty(cajaTitularCierre)
                    && !string.IsNullOrEmpty(cerradoPorCierre)
                    && !string.Equals(UnifiedCloudSync.NormalizeKey(cajaTitularCierre), UnifiedCloudSync.NormalizeKey(cerradoPorCierre), StringComparison.OrdinalIgnoreCase);
                string registroCajeroCierre = cierrePorOtro
                    ? ("Caja de " + cajaTitularCierre + " · Cerrado por " + cerradoPorCierre)
                    : cajaTitularCierre;

                var cierre = new Dictionary<string, object>();
                cierre["id"] = "CIE-" + nroCierre + "-" + Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant();
                cierre["numero"] = nroCierre;
                cierre["turnoId"] = turnoId;
                cierre["puestoKey"] = SharedLocalDatabase.Str(caja, "puestoKey", pKey);
                cierre["cajaNumero"] = SharedLocalDatabase.Str(caja, "cajaNumero", cajaNumero);
                cierre["sucursalId"] = sucId;
                cierre["sucursalNombre"] = SharedLocalDatabase.Str(caja, "sucursalNombre", sucId);
                cierre["cajero"] = cajaTitularCierre;
                cierre["cajeroTitular"] = cajaTitularCierre;
                cierre["cerradoPor"] = cerradoPorCierre;
                cierre["operadoPorOtroCajero"] = cierrePorOtro;
                cierre["registroCajero"] = registroCajeroCierre;
                cierre["fechaApertura"] = SharedLocalDatabase.Str(caja, "fechaApertura", "");
                cierre["horaApertura"] = SharedLocalDatabase.Str(caja, "horaApertura", "");
                cierre["fechaCierre"] = DateTime.Now.ToString("yyyy-MM-dd");
                cierre["horaCierre"] = DateTime.Now.ToString("HH:mm");
                cierre["fondoInicial"] = fondoIni;

                cierre["efectivoEsperado"] = efvoSist;
                cierre["efectivoEsperadoSobre"] = efvoEsperadoSobre;
                cierre["efectivoContado"] = efvoRend;
                cierre["efectivoRendidoSobre"] = efvoSobre;
                cierre["efectivoDeclaradoCajero"] = efvoRend;
                cierre["diferenciaEfectivo"] = difEfvo;

                cierre["tarjetaEsperada"] = tarjSist;
                cierre["tarjetaContada"] = tarjRend;
                cierre["tarjetaDeclaradaCajero"] = tarjRend;
                cierre["diferenciaTarjeta"] = difTarj;

                cierre["transferenciaEsperada"] = transfSist;
                cierre["transferenciaContada"] = transfSist;
                cierre["ventasCtaCte"] = ctaCteSist;
                cierre["cobrosCtaCteEfectivo"] = cobrosCtaEfvo;

                cierre["totalVentasBruto"] = totBruto;
                cierre["totalVentasMostrador"] = totMostrador;
                cierre["montoNetoCaja"] = montoNetoCaja;
                cierre["totalJustificado"] = totalJustificado;
                cierre["diferencia"] = difGlobal;
                cierre["diferenciaOriginalCajero"] = difGlobal;
                cierre["estadoArqueo"] = "PENDIENTE_REVISION";
                cierre["resultadoArqueo"] = "PENDIENTE";

                cierre["totalVentasDelivery"] = totDelivery;
                cierre["totalIngresosCaja"] = totIngresosCaja;
                cierre["saldoDejadoEnCaja"] = saldoDejado;
                cierre["efectivoRetiradoCierre"] = efvoSobre;
                cierre["totalRetiros"] = totRetiros;
                cierre["totalEgresos"] = totEgresos;
                cierre["egresosEfectivo"] = egrEfvo;
                cierre["totalAnuladosCount"] = SharedLocalDatabase.IntVal(body, "totalAnuladosCount");
                cierre["totalAnuladosMonto"] = totAnulados;
                cierre["observaciones"] = SharedLocalDatabase.Str(body, "observaciones", "");
                if (body.ContainsKey("resumenDetalle")) cierre["resumenDetalle"] = body["resumenDetalle"];

                // Guardar último saldo dejado para validar la próxima apertura de este puesto
                var ultMap = SharedLocalDatabase.GetDict(db, "ultimoSaldoDejadoPorPuesto");
                ultMap[SharedLocalDatabase.Str(caja, "puestoKey", pKey)] = saldoDejado;

                var cierres = SharedLocalDatabase.GetObjList(db, "cierresCaja");
                cierres.Insert(0, cierre);
                if (cajas.ContainsKey(pKey)) cajas.Remove(pKey);
                if (cajas.ContainsKey(sucId)) cajas.Remove(sucId);

                SharedLocalDatabase.AddAudit(db, cerradoPorCierre, cierrePorOtro ? "CIERRE_CAJA_AJENA" : "CIERRE_CAJA", "POS Caja",
                    string.Format("Cierre #{0} ({1} · {2}) · Ventas: $ {3:N2} · Sobre Efvo: $ {4:N2} · Fondo Dejado: $ {5:N2} · DIF. CAJA: $ {6:N2}",
                    nroCierre, cierre["sucursalNombre"], registroCajeroCierre, totMostrador, efvoSobre, saldoDejado, difGlobal), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["cierre"] = cierre;
                if (_cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(true, true, true, false, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("SET_ULTIMO_SALDO_CAJA", new Dictionary<string, object>
                    {
                        { "puestoKey", SharedLocalDatabase.Str(caja, "puestoKey", pKey) },
                        { "saldoDejado", saldoDejado }
                    });
                    _cloudSync.EnqueueOrExecuteCloudAction("AUDITORIA_SISTEMA", new Dictionary<string, object>
                    {
                        { "usuario", SharedLocalDatabase.Str(cierre, "cajero", "Cajero") },
                        { "accion", "CIERRE_CAJA" },
                        { "entidad", "Cierre #" + nroCierre + " (" + cierre["sucursalNombre"] + ")" },
                        { "detalle", string.Format("Ventas: $ {0:N2} · Efvo: $ {1:N2} · Deja: $ {2:N2} · Dif: $ {3:N2}", totMostrador, efvoRend, saldoDejado, difGlobal) }
                    });
                }
                return r;
            });
        }

        // ==================== VENTAS, PRESUPUESTOS, ARCA & DELIVERY ====================
        private Dictionary<string, object> ApiCrearVenta(Dictionary<string, object> body)
        {
            Dictionary<string, object> ctaCteCloudPayload = null;
            var resp = _db.Mutate(db =>
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                string sucNom = GetSucursalName(db, sucId);
                int pv = GetSucursalPv(db, sucId);
                var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                var caja = ResolveOpenCaja(cajas, sucId, cajaNumero);
                if (caja == null)
                    return ErrorResp("CAJA_CERRADA: Debe abrir la caja con el fondo inicial antes de cobrar o emitir comprobantes.");
                string turnoId = SharedLocalDatabase.Str(caja, "turnoId", "SIN-TURNO");

                string tipoComp = SharedLocalDatabase.Str(body, "tipoComprobante", "PRESUPUESTO").ToUpperInvariant();
                bool esDelivery = SharedLocalDatabase.Bool(body, "esDelivery", false);
                double total = SharedLocalDatabase.Num(body, "total");
                if (total <= 0) return ErrorResp("El total del comprobante debe ser mayor a cero.");

                var ventaItemsIn = body.ContainsKey("items") ? body["items"] as IEnumerable : null;
                int validItemsCnt = 0;
                if (ventaItemsIn != null)
                {
                    foreach (object vio in ventaItemsIn)
                    {
                        var vid = vio as Dictionary<string, object>;
                        if (vid == null) continue;
                        validItemsCnt++;
                        double vQty = SharedLocalDatabase.Num3(vid, "cantidad");
                        double vPu = SharedLocalDatabase.Num(vid, "precioUnitario");
                        double vSub = SharedLocalDatabase.Num(vid, "subtotal");
                        if (vQty <= 0 || vPu <= 0 || vSub <= 0)
                        {
                            return ErrorResp("No puede salir mercadería en $0 (" + SharedLocalDatabase.Str(vid, "nombre", "artículo") + "). Asigne un precio antes de vender.");
                        }
                    }
                }
                if (validItemsCnt == 0) return ErrorResp("El comprobante debe incluir al menos un artículo con precio mayor a $0.");

                string cliId = SharedLocalDatabase.Str(body, "clienteId", "CLI-CF");
                if (esDelivery && (string.IsNullOrEmpty(cliId) || string.Equals(cliId, "CLI-CF", StringComparison.OrdinalIgnoreCase)))
                {
                    return ErrorResp("Las ventas del módulo Delivery van obligatoriamente a Cuenta Corriente. Seleccione un cliente (no Consumidor Final).");
                }
                var cliObj = FindById(SharedLocalDatabase.GetObjList(db, "clientes"), cliId);
                string cliNom = cliObj != null ? SharedLocalDatabase.Str(cliObj, "nombre", "Consumidor Final") : SharedLocalDatabase.Str(body, "clienteNombre", "Consumidor Final");
                string cliCuit = cliObj != null ? SharedLocalDatabase.Str(cliObj, "cuitDni", "") : "";
                string cliIva = cliObj != null ? SharedLocalDatabase.Str(cliObj, "condicionIva", "Consumidor Final") : "Consumidor Final";

                int startSeq = sucId == "SUC-02" ? 2000 : (sucId == "SUC-03" ? 3000 : 1002);
                int nroCorto = SharedLocalDatabase.NextSeq(db, "ticket_" + sucId, startSeq);
                string numeroFormateado = string.Format("{0:D4}-{1:D8}", pv, nroCorto);

                Dictionary<string, object> arcaData = null;
                string arcaEstado = "NO_APLICA";
                string arcaLetraPendiente = "";
                string numeroProvisorio = "";

                var arcaGlobal = SharedLocalDatabase.GetDict(db, "arcaConfig");
                var rsActiva = SharedLocalDatabase.GetRazonSocialForSucursal(db, sucId);
                var emisorCfg = rsActiva ?? arcaGlobal;
                var pcCfgNow = _db.GetPcSettings();
                int pcPv = SharedLocalDatabase.IntVal(body, "puntoVentaFiscal");
                if (pcPv <= 0) pcPv = SharedLocalDatabase.IntVal(pcCfgNow, "puntoVentaFiscal");
                int pvFiscalReal = SharedLocalDatabase.GetPuntoVentaForSucursal(db, sucId, pcPv);
                if (pvFiscalReal > 0) pv = pvFiscalReal;

                var ivaBreakdown = ArcaWsClient.ComputeItemsIvaBreakdown(ventaItemsIn, total);

                if (tipoComp == "FACTURA_ARCA" || tipoComp == "FACTURA_A" || tipoComp == "FACTURA_B" || tipoComp == "FACTURA_C")
                {
                    if (!SharedLocalDatabase.IsArcaConfigurada(db, sucId, _db.AppDataDir))
                    {
                        return ErrorResp("La facturación fiscal ARCA aún no está configurada legalmente (falta razón social asignada, certificado, clave privada o punto de venta fiscal para esta sucursal). Emita el comprobante como Presupuesto.");
                    }
                    string letra = (cliIva.IndexOf("Inscripto", StringComparison.OrdinalIgnoreCase) >= 0) ? "A" : "B";
                    if (SharedLocalDatabase.Str(emisorCfg, "condicionIva", "").IndexOf("Monotributo", StringComparison.OrdinalIgnoreCase) >= 0)
                        letra = "C";

                    if (IsArcaOnline(emisorCfg))
                    {
                        var caeRes = ArcaWsClient.SolicitarCaeReal(_db.AppDataDir, emisorCfg, pv, letra, cliCuit, cliIva, total, ivaBreakdown);
                        if (caeRes.ok)
                        {
                            tipoComp = "FACTURA_" + letra;
                            nroCorto = caeRes.nroFiscal;
                            numeroFormateado = string.Format("{0:D4}-{1:D8}", pv, caeRes.nroFiscal);
                            arcaData = BuildArcaFiscalDataFromRealCae(emisorCfg, caeRes);
                            arcaEstado = "AUTORIZADA";
                        }
                        else if (caeRes.networkError)
                        {
                            // Sin internet o ARCA no responde: emite sin número fiscal y queda en cola para emisión automática
                            tipoComp = "CONTINGENCIA_ARCA";
                            arcaEstado = "PENDIENTE_COLA";
                            arcaLetraPendiente = letra;
                            numeroProvisorio = "";
                            numeroFormateado = "PENDIENTE SIN CONEXION";

                            SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(body, "cajero", "Cajero"), "ARCA_CONTINGENCIA_COLA", "POS / ARCA",
                                string.Format("Sin conexión con ARCA: comprobante en cola ($ {0:N2}) para Factura {1} PV {2:D4}",
                                total, letra, pv), null);
                        }
                        else
                        {
                            return ErrorResp("ARCA rechazó el comprobante: " + (caeRes.error ?? "Verifique certificado, CUIT y punto de venta."));
                        }
                    }
                    else
                    {
                        // Contingencia Offline / ARCA sin conexión: imprime SIN número de factura y con aviso legal en cola
                        tipoComp = "CONTINGENCIA_ARCA";
                        arcaEstado = "PENDIENTE_COLA";
                        arcaLetraPendiente = letra;
                        numeroProvisorio = "";
                        numeroFormateado = "PENDIENTE SIN CONEXION";

                        SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(body, "cajero", "Cajero"), "ARCA_CONTINGENCIA_COLA", "POS / ARCA",
                            string.Format("Sin conexión con ARCA: comprobante en cola ($ {0:N2}) para Factura {1} PV {2:D4}",
                            total, letra, pv), null);
                    }
                }

                // Procesar pagos e impacto en Cuenta Corriente
                // Regla obligatoria: TODO comprobante del módulo Delivery va sí o sí a Cuenta Corriente
                var pagosIn = body.ContainsKey("pagos") ? body["pagos"] as IEnumerable : null;
                var pagosList = new List<object>();
                double montoCtaCte = 0;
                List<string> metodosNombres = new List<string>();
                if (esDelivery)
                {
                    var delP = new Dictionary<string, object>();
                    delP["metodo"] = "CUENTA_CORRIENTE";
                    delP["monto"] = total;
                    pagosList.Add(delP);
                    metodosNombres.Add("CUENTA_CORRIENTE");
                    montoCtaCte = total;
                }
                else if (pagosIn != null)
                {
                    foreach (object po in pagosIn)
                    {
                        var pd = po as Dictionary<string, object>;
                        if (pd == null) continue;
                        string m = SharedLocalDatabase.Str(pd, "metodo", "EFECTIVO").ToUpperInvariant();
                        double mp = SharedLocalDatabase.Num(pd, "monto");
                        if (mp <= 0) continue;
                        var cleanP = new Dictionary<string, object>();
                        cleanP["metodo"] = m;
                        cleanP["monto"] = mp;
                        pagosList.Add(cleanP);
                        if (!metodosNombres.Contains(m)) metodosNombres.Add(m);
                        if (m == "CUENTA_CORRIENTE") montoCtaCte += mp;
                    }
                }
                if (pagosList.Count == 0)
                {
                    var defP = new Dictionary<string, object>();
                    defP["metodo"] = "EFECTIVO";
                    defP["monto"] = total;
                    pagosList.Add(defP);
                    metodosNombres.Add("EFECTIVO");
                }

                if (montoCtaCte > 0 && cliObj != null && cliId != "CLI-CF")
                {
                    cliObj["saldoActual"] = Math.Round(SharedLocalDatabase.Num(cliObj, "saldoActual") + montoCtaCte, 2);
                    string dominantSector = "Carne";
                    try
                    {
                        var secTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        IEnumerable rawItems = body.ContainsKey("items") ? body["items"] as IEnumerable : null;
                        if (rawItems != null)
                        {
                            foreach (object io in rawItems)
                            {
                                var id = io as Dictionary<string, object>;
                                if (id == null) continue;
                                string sRaw = SharedLocalDatabase.Str(id, "sector", SharedLocalDatabase.Str(id, "rubro", "Carne"));
                                string sNorm = SharedLocalDatabase.NormalizeSectorLabel(sRaw);
                                if (string.IsNullOrWhiteSpace(sNorm)) sNorm = "Carne";
                                double sub = SharedLocalDatabase.Num(id, "subtotal");
                                if (sub <= 0) sub = SharedLocalDatabase.Num(id, "cantidad") * SharedLocalDatabase.Num(id, "precioUnitario");
                                if (sub <= 0) continue;
                                secTotals[sNorm] = (secTotals.ContainsKey(sNorm) ? secTotals[sNorm] : 0.0) + sub;
                            }
                        }
                        double bestAmt = -1;
                        foreach (var kv in secTotals)
                        {
                            if (kv.Value > bestAmt)
                            {
                                bestAmt = kv.Value;
                                dominantSector = kv.Key;
                            }
                        }
                    }
                    catch { dominantSector = "Carne"; }
                    string vtaIdPre = "VTA-" + DateTime.Now.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
                    ctaCteCloudPayload = new Dictionary<string, object>
                    {
                        { "ventaId", vtaIdPre },
                        { "clienteId", ResolveMayoristaClientId(cliObj, cliId) },
                        { "clienteNombre", cliNom },
                        { "sucursalNombre", sucNom },
                        { "sector", dominantSector },
                        { "fecha", DateTime.Now.ToString("yyyy-MM-dd") },
                        { "monto", montoCtaCte },
                        { "numero", numeroFormateado },
                        { "items", body.ContainsKey("items") ? body["items"] : new List<object>() }
                    };
                }

                string vtaCajaTitular = SharedLocalDatabase.Str(caja, "cajeroNombre", "").Trim();
                string vtaCajero = SharedLocalDatabase.Str(body, "cajero", string.IsNullOrEmpty(vtaCajaTitular) ? "Cajero" : vtaCajaTitular).Trim();
                bool vtaOtroCajero = !string.IsNullOrEmpty(vtaCajaTitular)
                    && !string.Equals(UnifiedCloudSync.NormalizeKey(vtaCajero), UnifiedCloudSync.NormalizeKey(vtaCajaTitular), StringComparison.OrdinalIgnoreCase);

                var vta = new Dictionary<string, object>();
                vta["id"] = (ctaCteCloudPayload != null && ctaCteCloudPayload.ContainsKey("ventaId"))
                    ? Convert.ToString(ctaCteCloudPayload["ventaId"])
                    : ("VTA-" + DateTime.Now.ToString("yyyyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant());
                vta["numero"] = numeroFormateado;
                vta["nroCorto"] = nroCorto;
                vta["turnoId"] = turnoId;
                vta["cajaNumero"] = SharedLocalDatabase.Str(caja, "cajaNumero", cajaNumero);
                vta["sucursalId"] = sucId;
                vta["sucursalNombre"] = sucNom;
                vta["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                vta["hora"] = DateTime.Now.ToString("HH:mm");
                vta["cajero"] = vtaCajero;
                vta["cajaTitular"] = string.IsNullOrEmpty(vtaCajaTitular) ? vtaCajero : vtaCajaTitular;
                vta["operadoPorOtroCajero"] = vtaOtroCajero;
                vta["tipoComprobante"] = tipoComp;
                vta["esDelivery"] = esDelivery;
                vta["direccionEntrega"] = SharedLocalDatabase.Str(body, "direccionEntrega", cliObj != null ? SharedLocalDatabase.Str(cliObj, "direccion", "") : "");
                vta["repartidor"] = SharedLocalDatabase.Str(body, "repartidor", "");
                vta["clienteId"] = cliId;
                vta["clienteNombre"] = cliNom;
                vta["clienteCuit"] = cliCuit;
                vta["clienteCondicionIva"] = cliIva;
                vta["subtotal"] = SharedLocalDatabase.Num(body, "subtotal");
                vta["descuentoPct"] = SharedLocalDatabase.Num(body, "descuentoPct");
                vta["descuentoMonto"] = SharedLocalDatabase.Num(body, "descuentoMonto");
                vta["descuentoAutorizadoPor"] = SharedLocalDatabase.Str(body, "descuentoAutorizadoPor", "");
                vta["total"] = total;
                vta["pagaCon"] = SharedLocalDatabase.Num(body, "pagaCon");
                vta["vuelto"] = SharedLocalDatabase.Num(body, "vuelto");
                vta["pagos"] = pagosList;
                vta["metodoPagoResumen"] = metodosNombres.Count > 1 ? "MIXTO (" + string.Join(" + ", metodosNombres.ToArray()) + ")" : metodosNombres[0];
                vta["items"] = body.ContainsKey("items") ? body["items"] : new List<object>();
                vta["estado"] = "ACTIVA";
                vta["arcaEstado"] = arcaEstado;
                vta["emisorRazonSocial"] = SharedLocalDatabase.Str(emisorCfg, "razonSocial", "CARNES MIGNANI S.R.L.");
                vta["emisorCuit"] = SharedLocalDatabase.Str(emisorCfg, "cuit", "");
                vta["emisorCondicionIva"] = SharedLocalDatabase.Str(emisorCfg, "condicionIva", "IVA Responsable Inscripto");
                vta["emisorIngresosBrutos"] = SharedLocalDatabase.Str(emisorCfg, "ingresosBrutos", "");
                vta["emisorInicioActividades"] = SharedLocalDatabase.Str(emisorCfg, "inicioActividades", "");
                vta["emisorDomicilioFiscal"] = SharedLocalDatabase.Str(emisorCfg, "domicilioFiscal", "");
                vta["emisorPuntoVenta"] = pv;
                vta["ivaBreakdown"] = ivaBreakdown;
                if (!string.IsNullOrEmpty(arcaLetraPendiente)) vta["arcaLetraPendiente"] = arcaLetraPendiente;
                if (!string.IsNullOrEmpty(numeroProvisorio)) vta["numeroProvisorio"] = numeroProvisorio;
                if (arcaData != null) vta["arca"] = arcaData;

                var ventas = SharedLocalDatabase.GetObjList(db, "ventas");
                ventas.Insert(0, vta);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["venta"] = vta;
                return r;
            });

            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.PushPosStateAsync(true, false, true, false, false);
                if (ctaCteCloudPayload != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("CTACTE_TIQUE", ctaCteCloudPayload);
                }
            }
            return resp;
        }

        // Cambiar método de pago SIN pedir autorización de supervisor (regla explícita del usuario)
        private Dictionary<string, object> ApiCambiarPagoVenta(Dictionary<string, object> body)
        {
            string ctacteCloudAction = null;
            Dictionary<string, object> ctacteCloudPayload = null;
            string ctacteReversalAction = null;
            Dictionary<string, object> ctacteReversalPayload = null;

            var resp = _db.Mutate(db =>
            {
                string ventaId = SharedLocalDatabase.Str(body, "ventaId", "");
                var vta = FindById(SharedLocalDatabase.GetObjList(db, "ventas"), ventaId);
                if (vta == null) return ErrorResp("Ticket no encontrado.");
                if (SharedLocalDatabase.Str(vta, "estado", "ACTIVA") != "ACTIVA")
                    return ErrorResp("Solo se puede cambiar el medio de pago de un ticket activo.");
                if (SharedLocalDatabase.Bool(vta, "esDelivery", false))
                    return ErrorResp("Los comprobantes de Delivery van obligatoriamente en Cuenta Corriente y no pueden cambiar de medio de pago.");

                double total = SharedLocalDatabase.Num(vta, "total");
                var clientes = SharedLocalDatabase.GetObjList(db, "clientes");
                string prevCliId = SharedLocalDatabase.Str(vta, "clienteId", "CLI-CF");
                var prevCliObj = FindById(clientes, prevCliId);
                double prevCtaCte = SumMetodoInVenta(vta, "CUENTA_CORRIENTE");

                string reqCliId = SharedLocalDatabase.Str(body, "clienteId", "").Trim();
                string cliId = !string.IsNullOrEmpty(reqCliId) ? reqCliId : prevCliId;
                var cliObj = FindById(clientes, cliId);

                var pagosIn = body.ContainsKey("pagos") ? body["pagos"] as IEnumerable : null;
                var nuevosPagos = new List<object>();
                List<string> metodos = new List<string>();
                double newCtaCte = 0;

                if (pagosIn != null)
                {
                    foreach (object po in pagosIn)
                    {
                        var pd = po as Dictionary<string, object>;
                        if (pd == null) continue;
                        string m = SharedLocalDatabase.Str(pd, "metodo", "EFECTIVO").ToUpperInvariant();
                        double mp = SharedLocalDatabase.Num(pd, "monto");
                        if (mp <= 0) continue;
                        var cp = new Dictionary<string, object>();
                        cp["metodo"] = m;
                        cp["monto"] = mp;
                        nuevosPagos.Add(cp);
                        if (!metodos.Contains(m)) metodos.Add(m);
                        if (m == "CUENTA_CORRIENTE") newCtaCte += mp;
                    }
                }
                if (nuevosPagos.Count == 0) return ErrorResp("Debe indicar al menos un medio de pago válido.");
                if (newCtaCte > 0 && (string.IsNullOrEmpty(cliId) || cliId == "CLI-CF" || cliObj == null))
                    return ErrorResp("Para pasar a Cuenta Corriente debe seleccionar un cliente válido (no Consumidor Final).");

                // Actualizar cliente del ticket si se seleccionó uno para Cuenta Corriente
                if (cliObj != null && !string.Equals(cliId, prevCliId, StringComparison.OrdinalIgnoreCase))
                {
                    vta["clienteId"] = cliId;
                    vta["clienteNombre"] = SharedLocalDatabase.Str(cliObj, "nombre", "Cliente");
                    vta["clienteCuit"] = SharedLocalDatabase.Str(cliObj, "cuitDni", "");
                    vta["clienteCondicionIva"] = SharedLocalDatabase.Str(cliObj, "condicionIva", "Consumidor Final");
                }

                string anteriorResumen = SharedLocalDatabase.Str(vta, "metodoPagoResumen", "");
                string nuevoResumen = metodos.Count > 1 ? "MIXTO (" + string.Join(" + ", metodos.ToArray()) + ")" : metodos[0];
                string sucNom = SharedLocalDatabase.Str(vta, "sucursalNombre", "");
                string vtaFecha = SharedLocalDatabase.Str(vta, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                string vtaNum = SharedLocalDatabase.Str(vta, "numero", "");

                // Calcular sector dominante de los ítems del ticket
                string dominantSector = "Carne";
                try
                {
                    var secTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    IEnumerable rawItems = vta.ContainsKey("items") ? vta["items"] as IEnumerable : null;
                    if (rawItems != null)
                    {
                        foreach (object io in rawItems)
                        {
                            var id = io as Dictionary<string, object>;
                            if (id == null) continue;
                            string sNorm = SharedLocalDatabase.NormalizeSectorLabel(SharedLocalDatabase.Str(id, "sector", SharedLocalDatabase.Str(id, "rubro", "Carne")));
                            if (string.IsNullOrWhiteSpace(sNorm)) sNorm = "Carne";
                            double sub = SharedLocalDatabase.Num(id, "subtotal");
                            if (sub <= 0) sub = SharedLocalDatabase.Num(id, "cantidad") * SharedLocalDatabase.Num(id, "precioUnitario");
                            if (sub <= 0) continue;
                            secTotals[sNorm] = (secTotals.ContainsKey(sNorm) ? secTotals[sNorm] : 0.0) + sub;
                        }
                    }
                    double bestAmt = -1;
                    foreach (var kv in secTotals) { if (kv.Value > bestAmt) { bestAmt = kv.Value; dominantSector = kv.Key; } }
                }
                catch { dominantSector = "Carne"; }

                bool sameClient = string.Equals(prevCliId, cliId, StringComparison.OrdinalIgnoreCase);
                if (sameClient)
                {
                    double delta = Math.Round(newCtaCte - prevCtaCte, 2);
                    if (cliObj != null && cliId != "CLI-CF")
                    {
                        if (Math.Abs(delta) > 0.01)
                        {
                            cliObj["saldoActual"] = Math.Max(0, Math.Round(SharedLocalDatabase.Num(cliObj, "saldoActual") + delta, 2));
                            if (delta > 0.01)
                            {
                                ctacteCloudAction = "CTACTE_TIQUE";
                                ctacteCloudPayload = new Dictionary<string, object>
                                {
                                    { "ventaId", ventaId },
                                    { "clienteId", ResolveMayoristaClientId(cliObj, cliId) },
                                    { "clienteNombre", SharedLocalDatabase.Str(cliObj, "nombre", "") },
                                    { "sucursalNombre", sucNom },
                                    { "sector", dominantSector },
                                    { "fecha", vtaFecha },
                                    { "monto", newCtaCte },
                                    { "numero", vtaNum },
                                    { "items", vta.ContainsKey("items") ? vta["items"] : new List<object>() }
                                };
                            }
                            else if (delta < -0.01)
                            {
                                ctacteReversalAction = "CTACTE_ANULAR_TIQUE";
                                ctacteReversalPayload = new Dictionary<string, object>
                                {
                                    { "ventaId", ventaId },
                                    { "clienteId", ResolveMayoristaClientId(cliObj, cliId) },
                                    { "clienteNombre", SharedLocalDatabase.Str(cliObj, "nombre", "") },
                                    { "sucursalNombre", sucNom },
                                    { "fecha", DateTime.Now.ToString("yyyy-MM-dd") },
                                    { "monto", Math.Abs(delta) },
                                    { "numero", vtaNum },
                                    { "notaCreditoNumero", "" },
                                    { "motivo", "Cambio medio de pago (" + anteriorResumen + " -> " + nuevoResumen + ")" }
                                };
                            }
                        }
                        else if (newCtaCte > 0.01)
                        {
                            // El ticket ya figuraba en Cuenta Corriente: asegurar de forma idempotente que exista en Cuentas Corrientes nube (sin duplicar ni volver a sumar saldo local)
                            ctacteCloudAction = "CTACTE_TIQUE";
                            ctacteCloudPayload = new Dictionary<string, object>
                            {
                                { "ventaId", ventaId },
                                { "clienteId", ResolveMayoristaClientId(cliObj, cliId) },
                                { "clienteNombre", SharedLocalDatabase.Str(cliObj, "nombre", "") },
                                { "sucursalNombre", sucNom },
                                { "sector", dominantSector },
                                { "fecha", vtaFecha },
                                { "monto", newCtaCte },
                                { "numero", vtaNum },
                                { "items", vta.ContainsKey("items") ? vta["items"] : new List<object>() }
                            };
                        }
                    }
                }
                else
                {
                    // Cambió de cliente (ej. Consumidor Final -> Cliente Cta. Cte., o de Cliente A -> Cliente B)
                    if (prevCtaCte > 0.01 && prevCliObj != null && prevCliId != "CLI-CF")
                    {
                        prevCliObj["saldoActual"] = Math.Max(0, Math.Round(SharedLocalDatabase.Num(prevCliObj, "saldoActual") - prevCtaCte, 2));
                        ctacteReversalAction = "CTACTE_ANULAR_TIQUE";
                        ctacteReversalPayload = new Dictionary<string, object>
                        {
                            { "ventaId", ventaId },
                            { "clienteId", ResolveMayoristaClientId(prevCliObj, prevCliId) },
                            { "clienteNombre", SharedLocalDatabase.Str(prevCliObj, "nombre", "") },
                            { "sucursalNombre", sucNom },
                            { "fecha", DateTime.Now.ToString("yyyy-MM-dd") },
                            { "monto", prevCtaCte },
                            { "numero", vtaNum },
                            { "notaCreditoNumero", "" },
                            { "motivo", "Reasignación de pago / cliente (" + anteriorResumen + " -> " + nuevoResumen + ")" }
                        };
                    }
                    if (newCtaCte > 0.01 && cliObj != null && cliId != "CLI-CF")
                    {
                        cliObj["saldoActual"] = Math.Round(SharedLocalDatabase.Num(cliObj, "saldoActual") + newCtaCte, 2);
                        ctacteCloudAction = "CTACTE_TIQUE";
                        ctacteCloudPayload = new Dictionary<string, object>
                        {
                            { "ventaId", ventaId },
                            { "clienteId", ResolveMayoristaClientId(cliObj, cliId) },
                            { "clienteNombre", SharedLocalDatabase.Str(cliObj, "nombre", "") },
                            { "sucursalNombre", sucNom },
                            { "sector", dominantSector },
                            { "fecha", vtaFecha },
                            { "monto", newCtaCte },
                            { "numero", vtaNum },
                            { "items", vta.ContainsKey("items") ? vta["items"] : new List<object>() }
                        };
                    }
                }

                vta["pagos"] = nuevosPagos;
                vta["metodoPagoResumen"] = nuevoResumen;

                string actor = SharedLocalDatabase.Str(body, "usuario", "Cajero");
                SharedLocalDatabase.AddAudit(db, actor, "CAMBIO_MEDIO_PAGO", "POS Caja",
                    string.Format("Ticket {0} ({1}): {2} -> {3} ($ {4:N2})", vtaNum, SharedLocalDatabase.Str(vta, "clienteNombre", ""), anteriorResumen, nuevoResumen, total), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["venta"] = vta;
                return r;
            });

            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.PushPosStateAsync(false, false, true, false, false);
                bool ctacteOk = true;
                bool ctacteAttempted = false;
                if (ctacteReversalAction != null && ctacteReversalPayload != null)
                {
                    ctacteAttempted = true;
                    ctacteOk = _cloudSync.ExecuteCloudActionNowOrEnqueue(ctacteReversalAction, ctacteReversalPayload) && ctacteOk;
                }
                if (ctacteCloudAction != null && ctacteCloudPayload != null)
                {
                    ctacteAttempted = true;
                    ctacteOk = _cloudSync.ExecuteCloudActionNowOrEnqueue(ctacteCloudAction, ctacteCloudPayload) && ctacteOk;
                }
                if (ctacteAttempted)
                {
                    resp["ctacteSynced"] = ctacteOk;
                    if (!ctacteOk) resp["ctacteWarning"] = "El pago se cambió localmente, pero no hubo conexión con Cuentas Corrientes. Quedó en cola para sincronizar automáticamente.";
                }
            }
            return resp;
        }

        private static string ResolveMayoristaClientId(Dictionary<string, object> cliObj, string fallbackCliId)
        {
            string mid = cliObj != null ? SharedLocalDatabase.Str(cliObj, "mayoristaId", "").Trim() : "";
            if (!string.IsNullOrEmpty(mid)) return mid;
            string cid = cliObj != null ? SharedLocalDatabase.Str(cliObj, "id", "").Trim() : "";
            if (!string.IsNullOrEmpty(cid)) return cid;
            return (fallbackCliId ?? "").Trim();
        }

        // Anular ticket o emitir Nota de Crédito (SÍ exige supervisor)
        private Dictionary<string, object> ApiAnularVenta(Dictionary<string, object> body)
        {
            string reqVentaId = SharedLocalDatabase.Str(body, "ventaId", "").Trim();
            if (string.IsNullOrEmpty(reqVentaId)) return ErrorResp("Falta el identificador del ticket a anular.");

            // Candado estricto por ventaId para evitar doble Nota de Crédito por doble clic o reintento concurrente
            lock (_voidInFlightLock)
            {
                if (_voidInFlightIds.Contains(reqVentaId))
                    return ErrorResp("Ya se está procesando la anulación / Nota de Crédito de este comprobante. Espere un instante.");
                _voidInFlightIds.Add(reqVentaId);
            }

            try
            {
                return _db.Mutate(db =>
                {
                    string ventaId = reqVentaId;
                    string autorizadoPor = SharedLocalDatabase.Str(body, "autorizadoPor", "");
                    string metodoAut = SharedLocalDatabase.Str(body, "metodoAutorizacion", "SUPERVISOR");
                    string motivo = SharedLocalDatabase.Str(body, "motivo", "Anulación / Devolución");

                    if (string.IsNullOrWhiteSpace(autorizadoPor))
                        return ErrorResp("Se requiere autorización de Supervisor (clave o llavero) para anular o emitir Nota de Crédito.");

                    var ventas = SharedLocalDatabase.GetObjList(db, "ventas");
                    var vta = FindById(ventas, ventaId);
                    if (vta == null) return ErrorResp("Ticket no encontrado.");
                    if (SharedLocalDatabase.Str(vta, "estado", "ACTIVA") != "ACTIVA"
                        || (vta.ContainsKey("notaCredito") && vta["notaCredito"] != null)
                        || string.Equals(SharedLocalDatabase.Str(vta, "arcaNcEstado", ""), "PENDIENTE_COLA", StringComparison.OrdinalIgnoreCase))
                        return ErrorResp("Este comprobante ya fue anulado o tiene una Nota de Crédito emitida/en cola.");

                    string tipoOrig = SharedLocalDatabase.Str(vta, "tipoComprobante", "PRESUPUESTO");
                    bool eraFiscal = tipoOrig.StartsWith("FACTURA_");
                    bool eraContingencia = string.Equals(tipoOrig, "CONTINGENCIA_ARCA", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(SharedLocalDatabase.Str(vta, "arcaEstado", ""), "PENDIENTE_COLA", StringComparison.OrdinalIgnoreCase);
                    Dictionary<string, object> notaCredito = null;
                    bool ncEnColaOffline = false;

                    if (eraFiscal)
                    {
                        string sucId = SharedLocalDatabase.Str(vta, "sucursalId", "SUC-01");
                        var rsNc = SharedLocalDatabase.GetRazonSocialForSucursal(db, sucId) ?? SharedLocalDatabase.GetDict(db, "arcaConfig");
                        int pv = SharedLocalDatabase.IntVal(vta, "emisorPuntoVenta");
                        if (pv <= 0) pv = SharedLocalDatabase.GetPuntoVentaForSucursal(db, sucId);
                        if (pv <= 0) pv = GetSucursalPv(db, sucId);
                        string letra = tipoOrig.Replace("FACTURA_", "");
                        int origNro = SharedLocalDatabase.IntVal(vta, "nroCorto");
                        double totVta = SharedLocalDatabase.Num(vta, "total");
                        var ivaBd = vta.ContainsKey("ivaBreakdown") && vta["ivaBreakdown"] is Dictionary<string, object>
                            ? (Dictionary<string, object>)vta["ivaBreakdown"]
                            : ArcaWsClient.ComputeItemsIvaBreakdown(vta.ContainsKey("items") ? vta["items"] as IEnumerable : null, totVta);

                        bool onlineArca = IsArcaOnline(rsNc);
                        ArcaWsClient.ArcaCaeResponse ncRes = null;
                        if (onlineArca)
                        {
                            ncRes = ArcaWsClient.SolicitarNotaCreditoReal(
                                _db.AppDataDir, rsNc, pv, letra, pv, origNro,
                                SharedLocalDatabase.Str(vta, "clienteCuit", ""),
                                SharedLocalDatabase.Str(vta, "clienteCondicionIva", "Consumidor Final"),
                                totVta, ivaBd);
                        }

                        if (!onlineArca || (ncRes != null && !ncRes.ok && ncRes.networkError))
                        {
                            // Sin internet o sin conexión con ARCA: encolar UNA sola Nota de Crédito y bloquear el ticket inmediatamente
                            ncEnColaOffline = true;
                            vta["arcaNcEstado"] = "PENDIENTE_COLA";
                            vta["ncPendiente"] = true;
                            vta["arcaNcUltimoError"] = ncRes != null ? (ncRes.error ?? "Sin conexión con ARCA") : "Sin conexión con ARCA";
                        }
                        else if (ncRes == null || !ncRes.ok)
                        {
                            return ErrorResp("ARCA rechazó la Nota de Crédito electrónica: " + (ncRes != null && !string.IsNullOrEmpty(ncRes.error) ? ncRes.error : "Verifique conexión y certificado."));
                        }
                        else
                        {
                            string numNc = string.Format("{0:D4}-{1:D8}", pv, ncRes.nroFiscal);
                            string codNc = letra == "A" ? "003" : (letra == "C" ? "013" : "008");
                            notaCredito = new Dictionary<string, object>();
                            notaCredito["numero"] = numNc;
                            notaCredito["nroFiscal"] = ncRes.nroFiscal;
                            notaCredito["puntoVenta"] = pv;
                            notaCredito["letra"] = letra;
                            notaCredito["cbteTipo"] = ncRes.cbteTipo;
                            notaCredito["cbteTipoCodigo"] = codNc;
                            notaCredito["tipo"] = "NOTA_CREDITO_" + letra;
                            notaCredito["comprobanteAsociado"] = SharedLocalDatabase.Str(vta, "numero", "");
                            notaCredito["comprobanteAsociadoTipo"] = tipoOrig;
                            notaCredito["total"] = totVta;
                            notaCredito["ivaBreakdown"] = ivaBd;
                            notaCredito["cae"] = ncRes.cae;
                            notaCredito["vtoCae"] = ncRes.vtoCae;
                            notaCredito["qrUrl"] = ncRes.qrUrl;
                            notaCredito["modo"] = SharedLocalDatabase.Str(rsNc, "modo", "HOMOLOGACION");
                            notaCredito["fechaHora"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                            vta["notaCredito"] = notaCredito;
                            vta["arcaNcEstado"] = "EMITIDA";
                            vta["ncPendiente"] = false;
                        }
                    }

                    // Revertir saldo Cuenta Corriente una única vez
                    double ctaCteMonto = SumMetodoInVenta(vta, "CUENTA_CORRIENTE");
                    string cliId = SharedLocalDatabase.Str(vta, "clienteId", "CLI-CF");
                    if (ctaCteMonto > 0 && cliId != "CLI-CF")
                    {
                        var cliObj = FindById(SharedLocalDatabase.GetObjList(db, "clientes"), cliId);
                        if (cliObj != null)
                        {
                            cliObj["saldoActual"] = Math.Max(0, Math.Round(SharedLocalDatabase.Num(cliObj, "saldoActual") - ctaCteMonto, 2));
                        }
                    }

                    vta["estado"] = "ANULADA";
                    vta["anuladaHora"] = DateTime.Now.ToString("HH:mm");
                    vta["anuladaPor"] = autorizadoPor;
                    vta["anuladaMotivo"] = motivo;

                    if (eraContingencia)
                    {
                        var colaArca = SharedLocalDatabase.GetObjList(db, "arcaColaPendientes");
                        string vid = SharedLocalDatabase.Str(vta, "id", "");
                        for (int ci = colaArca.Count - 1; ci >= 0; ci--)
                        {
                            var cd = colaArca[ci] as Dictionary<string, object>;
                            if (cd != null && string.Equals(SharedLocalDatabase.Str(cd, "ventaId", ""), vid, StringComparison.OrdinalIgnoreCase))
                                colaArca.RemoveAt(ci);
                        }
                        vta["arcaEstado"] = "ANULADA_SIN_EMITIR";
                    }

                    SharedLocalDatabase.AddAudit(db, autorizadoPor, eraFiscal ? (ncEnColaOffline ? "NOTA_CREDITO_EN_COLA" : "NOTA_DE_CREDITO_ARCA") : "ANULACION_TICKET", "POS Caja",
                        string.Format("[{0}] Ticket {1}{2} ($ {3:N2}) · Motivo: {4}",
                            metodoAut, vta["numero"],
                            notaCredito != null ? (" -> NC " + notaCredito["numero"]) : (ncEnColaOffline ? " -> NC EN COLA OFFLINE" : ""),
                            SharedLocalDatabase.Num(vta, "total"), motivo), null);

                    if (_cloudSync != null)
                    {
                        _cloudSync.PushPosStateAsync(true, false, true, false, false);
                        _cloudSync.EnqueueOrExecuteCloudAction("AUDITORIA_SISTEMA", new Dictionary<string, object>
                        {
                            { "usuario", autorizadoPor },
                            { "accion", eraFiscal ? (ncEnColaOffline ? "NOTA_CREDITO_EN_COLA" : "NOTA_DE_CREDITO_ARCA") : "ANULACION_TICKET" },
                            { "entidad", "Ticket " + SharedLocalDatabase.Str(vta, "numero", "") + (notaCredito != null ? (" -> NC " + notaCredito["numero"]) : "") },
                            { "detalle", "Motivo: " + motivo }
                        });
                        if (ctaCteMonto > 0 && cliId != "CLI-CF")
                        {
                            var cliForRev = FindById(SharedLocalDatabase.GetObjList(db, "clientes"), cliId);
                            _cloudSync.EnqueueOrExecuteCloudAction("CTACTE_ANULAR_TIQUE", new Dictionary<string, object>
                            {
                                { "ventaId", SharedLocalDatabase.Str(vta, "id", "") },
                                { "clienteId", ResolveMayoristaClientId(cliForRev, cliId) },
                                { "clienteNombre", cliForRev != null ? SharedLocalDatabase.Str(cliForRev, "nombre", "") : SharedLocalDatabase.Str(vta, "clienteNombre", "") },
                                { "sucursalNombre", SharedLocalDatabase.Str(vta, "sucursalNombre", "") },
                                { "fecha", DateTime.Now.ToString("yyyy-MM-dd") },
                                { "monto", ctaCteMonto },
                                { "numero", SharedLocalDatabase.Str(vta, "numero", "") },
                                { "notaCreditoNumero", notaCredito != null ? SharedLocalDatabase.Str(notaCredito, "numero", "") : "" },
                                { "motivo", motivo }
                            });
                        }
                    }

                    var r = new Dictionary<string, object>();
                    r["ok"] = true;
                    r["venta"] = vta;
                    r["ncEnCola"] = ncEnColaOffline;
                    if (notaCredito != null) r["notaCredito"] = notaCredito;
                    return r;
                });
            }
            finally
            {
                lock (_voidInFlightLock)
                {
                    _voidInFlightIds.Remove(reqVentaId);
                }
            }
        }

        private static double SumMetodoInVenta(Dictionary<string, object> vta, string targetMetodo)
        {
            double sum = 0;
            if (!vta.ContainsKey("pagos") || vta["pagos"] == null) return 0;
            IEnumerable en = vta["pagos"] as IEnumerable;
            if (en == null) return 0;
            foreach (object o in en)
            {
                var p = o as Dictionary<string, object>;
                if (p != null && SharedLocalDatabase.Str(p, "metodo", "").ToUpperInvariant() == targetMetodo)
                    sum += SharedLocalDatabase.Num(p, "monto");
            }
            return sum;
        }

        private static string GenerateHomologacionCae(int pv, int nro)
        {
            long seed = 74518000000000L + (pv * 10000000L) + nro + (DateTime.Now.DayOfYear * 10000L);
            return seed.ToString();
        }

        // ==================== ARTÍCULOS Y PRECIOS POR SUCURSAL ====================
        private Dictionary<string, object> ApiGuardarArticulo(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var articulos = SharedLocalDatabase.GetObjList(db, "articulos");
                string ciOriginal = SharedLocalDatabase.Str(body, "codigoInternoOriginal", "").Trim().ToUpperInvariant();
                string ci = SharedLocalDatabase.Str(body, "codigoInterno", "").Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(ci) && !string.IsNullOrEmpty(ciOriginal)) ci = ciOriginal;
                string nombre = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                if (string.IsNullOrEmpty(nombre)) return ErrorResp("El nombre del artículo es obligatorio.");

                string rubro = SharedLocalDatabase.Str(body, "rubro", "ALMACEN").Trim().ToUpperInvariant();

                // Buscar artículo existente (por codigoInternoOriginal primero si se está editando)
                Dictionary<string, object> existing = null;
                string lookupCode = !string.IsNullOrEmpty(ciOriginal) ? ciOriginal : ci;
                if (!string.IsNullOrEmpty(lookupCode))
                {
                    foreach (object o in articulos)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d != null && string.Equals(SharedLocalDatabase.Str(d, "codigoInterno", ""), lookupCode, StringComparison.OrdinalIgnoreCase))
                        {
                            existing = d;
                            break;
                        }
                    }
                }

                string oldCodeToCleanup = "";
                bool codigoReasignado = false;
                if (existing != null)
                {
                    string oldCi = SharedLocalDatabase.Str(existing, "codigoInterno", "").Trim().ToUpperInvariant();
                    string oldRubro = SharedLocalDatabase.Str(existing, "rubro", "ALMACEN").Trim().ToUpperInvariant();
                    string oldPref = SharedLocalDatabase.GetSectorPrefix(oldRubro);
                    string newPref = SharedLocalDatabase.GetSectorPrefix(rubro);
                    if (!string.Equals(oldPref, newPref, StringComparison.OrdinalIgnoreCase))
                    {
                        // Cambio de sector: reasignar código correlativo libre del nuevo sector y liberar el hueco anterior
                        string newCi = SharedLocalDatabase.NextArticleCodeForSector(db, rubro);
                        existing["codigoInterno"] = newCi;
                        oldCodeToCleanup = oldCi;
                        ci = newCi;
                        codigoReasignado = true;

                        // Actualizar promociones que apuntaban al código interno anterior
                        foreach (object po in SharedLocalDatabase.GetObjList(db, "promociones"))
                        {
                            var pd = po as Dictionary<string, object>;
                            if (pd != null && string.Equals(SharedLocalDatabase.Str(pd, "codigoInterno", ""), oldCi, StringComparison.OrdinalIgnoreCase))
                                pd["codigoInterno"] = newCi;
                        }
                    }
                    else
                    {
                        ci = oldCi;
                    }
                }
                else if (string.IsNullOrEmpty(ci))
                {
                    ci = SharedLocalDatabase.NextArticleCodeForSector(db, rubro);
                }

                // Validar que el código de barras NO esté repetido en otro artículo
                string tipoCodigoArt = SharedLocalDatabase.Str(body, "tipoCodigo", "").Trim().ToUpperInvariant();
                string cbInput = SharedLocalDatabase.Str(body, "codigoBarras", "").Trim();
                if (string.IsNullOrEmpty(cbInput) && tipoCodigoArt == "BALANZA")
                {
                    cbInput = SharedLocalDatabase.NextBalanzaCodeForSector(db, rubro);
                }
                if (!string.IsNullOrEmpty(cbInput))
                {
                    foreach (object o in articulos)
                    {
                        var other = o as Dictionary<string, object>;
                        if (other == null) continue;
                        string otherCi = SharedLocalDatabase.Str(other, "codigoInterno", "");
                        if (string.Equals(otherCi, ci, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(oldCodeToCleanup) && string.Equals(otherCi, oldCodeToCleanup, StringComparison.OrdinalIgnoreCase)) continue;
                        string otherCb = SharedLocalDatabase.Str(other, "codigoBarras", "").Trim();
                        if (!string.IsNullOrEmpty(otherCb) && string.Equals(otherCb, cbInput, StringComparison.OrdinalIgnoreCase))
                        {
                            return ErrorResp("El código de barras " + cbInput + " ya está asignado a \"" + SharedLocalDatabase.Str(other, "nombre", otherCi) + "\" (" + otherCi + "). No se pueden repetir códigos de barra.");
                        }
                    }
                }

                string sucOrigenId = SharedLocalDatabase.Str(body, "sucursalOrigenId", "").Trim();
                double precioInicial = SharedLocalDatabase.Num(body, "precioInicial");
                string nowIso = DateTime.UtcNow.ToString("o");

                bool isNew = (existing == null);
                if (isNew)
                {
                    existing = new Dictionary<string, object>();
                    existing["codigoInterno"] = ci;
                    existing["creadoEnPos"] = true;
                    existing["preciosSucursal"] = new Dictionary<string, object>();
                    existing["preciosUpdatedAt"] = new Dictionary<string, object>();
                    // Inicializar todas las sucursales de venta en $0 hasta que cada una cargue su precio
                    foreach (object so in SharedLocalDatabase.GetObjList(db, "sucursales"))
                    {
                        var sd = so as Dictionary<string, object>;
                        if (sd == null) continue;
                        if (SharedLocalDatabase.Bool(sd, "esProduccion", false) || SharedLocalDatabase.Bool(sd, "esCentroReceptor", false)) continue;
                        string sid = SharedLocalDatabase.Str(sd, "id", "");
                        if (!string.IsNullOrEmpty(sid))
                        {
                            ((Dictionary<string, object>)existing["preciosSucursal"])[sid] = 0.0;
                        }
                    }
                    articulos.Insert(0, existing);
                }
                existing["precioModificado"] = true;

                existing["codigoBarras"] = isNew ? cbInput : SharedLocalDatabase.Str(body, "codigoBarras", SharedLocalDatabase.Str(existing, "codigoBarras", "")).Trim();
                existing["nombre"] = nombre.ToUpperInvariant();
                existing["rubro"] = rubro;
                existing["sector"] = SharedLocalDatabase.NormalizeSectorLabel(rubro);
                existing["esPesable"] = SharedLocalDatabase.Bool(body, "esPesable", false);
                double ivaIn = SharedLocalDatabase.Num(body, "iva");
                existing["iva"] = (Math.Abs(ivaIn - 10.5) < 0.2) ? 10.5 : 21.0;
                existing["unidad"] = SharedLocalDatabase.Bool(body, "esPesable", false) ? "KG" : "UN";
                // Si viene desde una sucursal (POS), precioBase queda en 0 para que las otras sucursales arranquen en $0
                if (!string.IsNullOrEmpty(sucOrigenId) && isNew)
                    existing["precioBase"] = 0.0;
                else if (body.ContainsKey("precioBase"))
                    existing["precioBase"] = SharedLocalDatabase.Num(body, "precioBase");
                existing["activo"] = SharedLocalDatabase.Bool(body, "activo", true);

                var preciosMap = SharedLocalDatabase.GetDict(existing, "preciosSucursal");
                var updatedAtMap = SharedLocalDatabase.GetDict(existing, "preciosUpdatedAt");
                string actor = SharedLocalDatabase.Str(body, "usuario", "Administración");

                if (isNew && !string.IsNullOrEmpty(sucOrigenId))
                {
                    double pOrig = precioInicial > 0 ? Math.Round(precioInicial, 2) : 0.0;
                    preciosMap[sucOrigenId] = pOrig;
                    updatedAtMap[sucOrigenId] = nowIso;
                }

                if (body.ContainsKey("preciosSucursal") && body["preciosSucursal"] is Dictionary<string, object>)
                {
                    var incomingP = (Dictionary<string, object>)body["preciosSucursal"];
                    foreach (var kv in incomingP)
                    {
                        double oldP = SharedLocalDatabase.Num(preciosMap, kv.Key);
                        double newP = Math.Round(Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture), 2);
                        if (newP < 0) newP = 0;
                        if (Math.Abs(oldP - newP) > 0.01)
                        {
                            if (!isNew)
                            {
                                existing["pendienteEtiqueta"] = true;
                                existing["ultimoCambioPrecio"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                                LogHistorialPrecio(db, ci, nombre, kv.Key, oldP, newP, actor, string.IsNullOrEmpty(sucOrigenId) ? "Panel Administrativo" : "Sucursal");
                            }
                            updatedAtMap[kv.Key] = nowIso;
                        }
                        preciosMap[kv.Key] = newP;
                    }
                }

                string auditDet = codigoReasignado
                    ? string.Format("{0} -> {1} — {2} (Cambio de sector a {3})", oldCodeToCleanup, ci, nombre, existing["sector"])
                    : string.Format("{0} — {1} (Sector {2}, IVA {3}%, {4})", ci, nombre, existing["sector"], existing["iva"], existing["unidad"]);
                SharedLocalDatabase.AddAudit(db, actor, isNew ? "ALTA_ARTICULO" : "EDICION_ARTICULO", "Artículos", auditDet, null);

                if (_cloudSync != null)
                {
                    if (codigoReasignado && !string.IsNullOrEmpty(oldCodeToCleanup))
                    {
                        _cloudSync.EnqueueOrExecuteCloudAction("ARTICULO_RENOMBRAR_CODIGO", new Dictionary<string, object>
                        {
                            { "oldCodigoInterno", oldCodeToCleanup },
                            { "newCodigoInterno", ci }
                        });
                    }
                    _cloudSync.PushPosStateAsync(false, false, false, true, false);
                }
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["articulo"] = existing;
                r["codigoReasignado"] = codigoReasignado;
                if (codigoReasignado) r["codigoAnterior"] = oldCodeToCleanup;
                return r;
            });
        }

        private Dictionary<string, object> ApiCambiarPrecioSucursal(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string ci = SharedLocalDatabase.Str(body, "codigoInterno", "").Trim().ToUpperInvariant();
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                double nuevoPrecio = SharedLocalDatabase.Num(body, "nuevoPrecio");
                string actor = SharedLocalDatabase.Str(body, "usuario", "Sucursal");
                string origen = SharedLocalDatabase.Str(body, "origen", "Sucursal");

                if (nuevoPrecio < 0) return ErrorResp("El precio no puede ser negativo.");

                var articulos = SharedLocalDatabase.GetObjList(db, "articulos");
                foreach (object o in articulos)
                {
                    var art = o as Dictionary<string, object>;
                    if (art == null) continue;
                    if (string.Equals(SharedLocalDatabase.Str(art, "codigoInterno", ""), ci, StringComparison.OrdinalIgnoreCase))
                    {
                        var precios = SharedLocalDatabase.GetDict(art, "preciosSucursal");
                        var updatedAtMap = SharedLocalDatabase.GetDict(art, "preciosUpdatedAt");
                        double anterior = SharedLocalDatabase.Num(precios, sucId);
                        precios[sucId] = nuevoPrecio;
                        updatedAtMap[sucId] = DateTime.UtcNow.ToString("o");
                        art["precioModificado"] = true;
                        art["pendienteEtiqueta"] = true;
                        art["ultimoCambioPrecio"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                        art["ultimoCambioSucursal"] = sucId;
                        string nom = SharedLocalDatabase.Str(art, "nombre", ci);

                        LogHistorialPrecio(db, ci, nom, sucId, anterior, nuevoPrecio, actor, origen);
                        SharedLocalDatabase.AddAudit(db, actor, "CAMBIO_PRECIO_SUCURSAL", "Artículos / Precios",
                            string.Format("[{0}] {1} ({2}): $ {3:N2} -> $ {4:N2}", sucId, nom, ci, anterior, nuevoPrecio), null);

                        if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, true, false);
                        var r = new Dictionary<string, object>();
                        r["ok"] = true;
                        r["articulo"] = art;
                        return r;
                    }
                }
                return ErrorResp("Artículo no encontrado: " + ci);
            });
        }

        private Dictionary<string, object> ApiAjusteMasivoPrecios(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "TODAS");
                string copiarDe = SharedLocalDatabase.Str(body, "copiarDesdeSucursal", "");
                string rubroFiltro = SharedLocalDatabase.Str(body, "rubro", "TODOS").ToUpperInvariant();
                double pct = SharedLocalDatabase.Num(body, "porcentaje");
                string actor = SharedLocalDatabase.Str(body, "usuario", "Administración");

                var articulos = SharedLocalDatabase.GetObjList(db, "articulos");
                var sucs = SharedLocalDatabase.GetObjList(db, "sucursales");
                int afectados = 0;

                foreach (object o in articulos)
                {
                    var art = o as Dictionary<string, object>;
                    if (art == null) continue;
                    string rArt = SharedLocalDatabase.Str(art, "rubro", "").ToUpperInvariant();
                    if (rubroFiltro != "TODOS" && rArt != rubroFiltro) continue;

                    var precios = SharedLocalDatabase.GetDict(art, "preciosSucursal");
                    if (!string.IsNullOrEmpty(copiarDe) && sucId != "TODAS")
                    {
                        double pOrig = SharedLocalDatabase.Num(precios, copiarDe);
                        if (pOrig > 0)
                        {
                            double factor = 1.0 + (pct / 100.0);
                            precios[sucId] = Math.Round((pOrig * factor) / 10.0) * 10.0;
                            afectados++;
                        }
                    }
                    else
                    {
                        double factor = 1.0 + (pct / 100.0);
                        if (sucId == "TODAS")
                        {
                            art["precioBase"] = Math.Round((SharedLocalDatabase.Num(art, "precioBase") * factor) / 10.0) * 10.0;
                            foreach (object so in sucs)
                            {
                                var sd = so as Dictionary<string, object>;
                                if (sd == null) continue;
                                string sid = SharedLocalDatabase.Str(sd, "id", "");
                                double curP = SharedLocalDatabase.Num(precios, sid);
                                if (curP > 0) precios[sid] = Math.Round((curP * factor) / 10.0) * 10.0;
                            }
                        }
                        else
                        {
                            double curP = SharedLocalDatabase.Num(precios, sucId);
                            if (curP <= 0) curP = SharedLocalDatabase.Num(art, "precioBase");
                            precios[sucId] = Math.Round((curP * factor) / 10.0) * 10.0;
                        }
                        afectados++;
                        art["precioModificado"] = true;
                        art["pendienteEtiqueta"] = true;
                        art["ultimoCambioPrecio"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                    }
                }

                SharedLocalDatabase.AddAudit(db, actor, "AJUSTE_MASIVO_PRECIOS", "Artículos",
                    string.Format("Sucursal: {0} · Rubro: {1} · Variación: {2}% · Artículos: {3}", sucId, rubroFiltro, pct, afectados), null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, true, false);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["afectados"] = afectados;
                return r;
            });
        }

        private static void LogHistorialPrecio(Dictionary<string, object> db, string ci, string nom, string sucId, double ant, double nuevo, string actor, string origen)
        {
            var hist = SharedLocalDatabase.GetObjList(db, "historialPrecios");
            var h = new Dictionary<string, object>();
            h["fechaHora"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            h["codigoInterno"] = ci;
            h["nombre"] = nom;
            h["sucursalId"] = sucId;
            h["precioAnterior"] = ant;
            h["precioNuevo"] = nuevo;
            h["usuario"] = actor;
            h["origen"] = origen;
            hist.Insert(0, h);
            if (hist.Count > 300) hist.RemoveRange(300, hist.Count - 300);
        }

        private Dictionary<string, object> ApiMarcarEtiquetasImpresas(Dictionary<string, object> body)
        {
            var codList = new List<object>();
            var resp = _db.Mutate(db =>
            {
                var codigos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (body != null && body.ContainsKey("codigos") && body["codigos"] is IEnumerable && !(body["codigos"] is string))
                {
                    foreach (object c in (IEnumerable)body["codigos"])
                    {
                        string cs = c != null ? Convert.ToString(c).Trim() : "";
                        if (!string.IsNullOrEmpty(cs) && codigos.Add(cs)) codList.Add(cs);
                    }
                }
                foreach (object o in SharedLocalDatabase.GetObjList(db, "articulos"))
                {
                    var art = o as Dictionary<string, object>;
                    if (art == null) continue;
                    string ci = SharedLocalDatabase.Str(art, "codigoInterno", "");
                    if (codigos.Count == 0 || codigos.Contains(ci))
                    {
                        art["pendienteEtiqueta"] = false;
                    }
                }
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                return r;
            });
            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.EnqueueOrExecuteCloudAction("MARCAR_ETIQUETAS_IMPRESAS", new Dictionary<string, object>
                {
                    { "codigos", codList }
                });
            }
            return resp;
        }

        private Dictionary<string, object> ApiImportarArticulosMasivo(Dictionary<string, object> body)
        {
            var resp = _db.Mutate(db =>
            {
                if (body == null || !body.ContainsKey("items") || !(body["items"] is IEnumerable))
                    return ErrorResp("No se recibieron artículos para importar.");

                string sucDefault = SharedLocalDatabase.Str(body, "sucursalId", "").Trim();
                string actor = SharedLocalDatabase.Str(body, "usuario", "Administración");
                bool reemplazarCatalogo = SharedLocalDatabase.Bool(body, "reemplazarCatalogo", false);
                var articulos = SharedLocalDatabase.GetObjList(db, "articulos");
                if (reemplazarCatalogo)
                {
                    articulos.Clear();
                }
                var byCode = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                var byBarcode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (object ao in articulos)
                {
                    var ad = ao as Dictionary<string, object>;
                    if (ad == null) continue;
                    string ci = SharedLocalDatabase.Str(ad, "codigoInterno", "").Trim();
                    string cb = SharedLocalDatabase.Str(ad, "codigoBarras", "").Trim();
                    if (!string.IsNullOrEmpty(ci) && !byCode.ContainsKey(ci)) byCode[ci] = ad;
                    if (!string.IsNullOrEmpty(cb) && !byBarcode.ContainsKey(cb)) byBarcode[cb] = ci;
                }

                int creados = 0, actualizados = 0, sinCambios = 0, omitidos = 0;
                var errores = new List<object>();
                string nowIso = DateTime.UtcNow.ToString("o");

                foreach (object io in (IEnumerable)body["items"])
                {
                    var it = io as Dictionary<string, object>;
                    if (it == null) continue;
                    string ci = SharedLocalDatabase.Str(it, "codigoInterno", "").Trim().ToUpperInvariant();
                    string cb = SharedLocalDatabase.Str(it, "codigoBarras", "").Trim();
                    string nom = SharedLocalDatabase.Str(it, "nombre", "").Trim().ToUpperInvariant();
                    string tipoCod = SharedLocalDatabase.Str(it, "tipoCodigo", "").Trim().ToUpperInvariant();
                    string sector = SharedLocalDatabase.NormalizeSectorLabel(SharedLocalDatabase.Str(it, "sector", SharedLocalDatabase.Str(it, "rubro", "Almacén")));
                    string rubro = sector.ToUpperInvariant().Replace("É", "E").Replace("Í", "I").Replace("Á", "A");
                    if (rubro.Contains("VERD")) rubro = "VERDULERIA";
                    else if (rubro.Contains("PAN")) rubro = "PANADERIA";
                    else if (rubro.Contains("CARN")) rubro = "CARNE";
                    else if (rubro.Contains("FIAMB")) rubro = "FIAMBRE";
                    else rubro = "ALMACEN";

                    if (string.IsNullOrEmpty(ci) && string.IsNullOrEmpty(nom)) { omitidos++; continue; }

                    Dictionary<string, object> target = (!string.IsNullOrEmpty(ci) && byCode.ContainsKey(ci)) ? byCode[ci] : null;
                    bool isNew = (target == null);

                    if (isNew && string.IsNullOrEmpty(cb) && (tipoCod == "BALANZA" || (string.IsNullOrEmpty(tipoCod) && rubro != "ALMACEN")))
                    {
                        cb = SharedLocalDatabase.NextBalanzaCodeForSector(db, rubro);
                    }

                    // Validar código de barras único
                    if (!string.IsNullOrEmpty(cb) && byBarcode.ContainsKey(cb))
                    {
                        string owner = byBarcode[cb];
                        if (isNew || !string.Equals(owner, ci, StringComparison.OrdinalIgnoreCase))
                        {
                            errores.Add("Barras duplicado " + cb + " en " + (string.IsNullOrEmpty(ci) ? nom : ci) + " (ya usado por " + owner + ")");
                            omitidos++;
                            continue;
                        }
                    }

                    bool hasMultiSuc = it.ContainsKey("preciosSucursal") && it["preciosSucursal"] is Dictionary<string, object>;
                    bool rowChanged = false;

                    if (isNew)
                    {
                        if (string.IsNullOrEmpty(ci)) ci = SharedLocalDatabase.NextArticleCodeForSector(db, rubro);
                        if (string.IsNullOrEmpty(nom)) { omitidos++; continue; }
                        target = new Dictionary<string, object>();
                        target["codigoInterno"] = ci;
                        target["nombre"] = nom;
                        target["codigoBarras"] = cb;
                        target["rubro"] = rubro;
                        target["sector"] = sector;
                        target["esPesable"] = SharedLocalDatabase.Bool(it, "esPesable", rubro == "CARNE" || rubro == "FIAMBRE" || rubro == "VERDULERIA");
                        target["iva"] = SharedLocalDatabase.Num(it, "iva") > 0 ? SharedLocalDatabase.Num(it, "iva") : 21.0;
                        target["precioBase"] = (!hasMultiSuc && !string.IsNullOrEmpty(sucDefault)) ? 0.0 : SharedLocalDatabase.Num(it, "precioBase");
                        var initPs = new Dictionary<string, object>();
                        if (!hasMultiSuc && !string.IsNullOrEmpty(sucDefault))
                        {
                            foreach (object so in SharedLocalDatabase.GetObjList(db, "sucursales"))
                            {
                                var sd = so as Dictionary<string, object>;
                                if (sd == null) continue;
                                if (SharedLocalDatabase.Bool(sd, "esProduccion", false) || SharedLocalDatabase.Bool(sd, "esCentroReceptor", false)) continue;
                                string sid = SharedLocalDatabase.Str(sd, "id", "");
                                if (!string.IsNullOrEmpty(sid)) initPs[sid] = 0.0;
                            }
                        }
                        target["preciosSucursal"] = initPs;
                        target["preciosUpdatedAt"] = new Dictionary<string, object>();
                        target["creadoEnPos"] = true;
                        target["activo"] = true;
                        articulos.Insert(0, target);
                        byCode[ci] = target;
                        if (!string.IsNullOrEmpty(cb)) byBarcode[cb] = ci;
                        rowChanged = true;
                        creados++;
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(nom) && !string.Equals(SharedLocalDatabase.Str(target, "nombre", ""), nom, StringComparison.Ordinal))
                        {
                            target["nombre"] = nom;
                            rowChanged = true;
                        }
                        if (!string.IsNullOrEmpty(cb) && !string.Equals(SharedLocalDatabase.Str(target, "codigoBarras", "").Trim(), cb, StringComparison.Ordinal))
                        {
                            string oldCb = SharedLocalDatabase.Str(target, "codigoBarras", "").Trim();
                            if (!string.IsNullOrEmpty(oldCb) && byBarcode.ContainsKey(oldCb)) byBarcode.Remove(oldCb);
                            target["codigoBarras"] = cb;
                            byBarcode[cb] = ci;
                            rowChanged = true;
                        }
                        if (it.ContainsKey("esPesable"))
                        {
                            bool newPes = SharedLocalDatabase.Bool(it, "esPesable", SharedLocalDatabase.Bool(target, "esPesable", false));
                            if (newPes != SharedLocalDatabase.Bool(target, "esPesable", false))
                            {
                                target["esPesable"] = newPes;
                                rowChanged = true;
                            }
                        }
                        if (it.ContainsKey("iva") && SharedLocalDatabase.Num(it, "iva") > 0)
                        {
                            double newIva = SharedLocalDatabase.Num(it, "iva");
                            if (Math.Abs(newIva - SharedLocalDatabase.Num(target, "iva")) > 0.01)
                            {
                                target["iva"] = newIva;
                                rowChanged = true;
                            }
                        }
                        if (it.ContainsKey("precioBase") && SharedLocalDatabase.Num(it, "precioBase") >= 0)
                        {
                            double npb = SharedLocalDatabase.Num(it, "precioBase");
                            if (Math.Abs(npb - SharedLocalDatabase.Num(target, "precioBase")) > 0.01)
                            {
                                target["precioBase"] = npb;
                                rowChanged = true;
                            }
                        }
                    }

                    var ps = SharedLocalDatabase.GetDict(target, "preciosSucursal");
                    var ts = SharedLocalDatabase.GetDict(target, "preciosUpdatedAt");

                    if (hasMultiSuc)
                    {
                        var incP = (Dictionary<string, object>)it["preciosSucursal"];
                        foreach (var kv in incP)
                        {
                            double np = SharedLocalDatabase.Num(incP, kv.Key);
                            double op = SharedLocalDatabase.Num(ps, kv.Key);
                            if (np >= 0 && Math.Abs(np - op) > 0.01)
                            {
                                ps[kv.Key] = Math.Round(np, 2);
                                ts[kv.Key] = nowIso;
                                if (!isNew) target["pendienteEtiqueta"] = true;
                                LogHistorialPrecio(db, ci, SharedLocalDatabase.Str(target, "nombre", nom), kv.Key, op, np, actor, "Importación Masiva");
                                rowChanged = true;
                            }
                        }
                    }
                    else if (it.ContainsKey("precio") && !string.IsNullOrEmpty(sucDefault))
                    {
                        double np = SharedLocalDatabase.Num(it, "precio");
                        double op = SharedLocalDatabase.Num(ps, sucDefault);
                        if (np >= 0 && Math.Abs(np - op) > 0.01)
                        {
                            ps[sucDefault] = Math.Round(np, 2);
                            ts[sucDefault] = nowIso;
                            if (!isNew) target["pendienteEtiqueta"] = true;
                            LogHistorialPrecio(db, ci, SharedLocalDatabase.Str(target, "nombre", nom), sucDefault, op, np, actor, "Importación Masiva");
                            rowChanged = true;
                        }
                    }

                    if (rowChanged)
                    {
                        target["precioModificado"] = true;
                        if (!isNew) actualizados++;
                    }
                    else if (!isNew)
                    {
                        sinCambios++;
                    }
                }

                SharedLocalDatabase.AddAudit(db, actor, "IMPORTACION_MASIVA_ARTICULOS", "Artículos",
                    string.Format("Importación masiva{4}: {0} creado(s), {1} actualizado(s), {2} sin cambios, {3} omitido(s)", creados, actualizados, sinCambios, omitidos, reemplazarCatalogo ? " (reemplazo total de catálogo)" : ""), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["creados"] = creados;
                r["actualizados"] = actualizados;
                r["sinCambios"] = sinCambios;
                r["omitidos"] = omitidos;
                r["reemplazarCatalogo"] = reemplazarCatalogo;
                r["errores"] = errores;
                return r;
            });
            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                if (SharedLocalDatabase.Bool(resp, "reemplazarCatalogo", false))
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("CATALOGO_REEMPLAZAR_TOTAL", new Dictionary<string, object>());
                }
                else
                {
                    _cloudSync.PushPosStateAsync(false, false, false, true, false);
                }
            }
            return resp;
        }

        // ==================== PROMOCIONES AUTOMÁTICAS Y PRECIOS POR CANTIDAD ====================
        private Dictionary<string, object> ApiGuardarPromocion(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string tipoPromo = SharedLocalDatabase.Str(body, "tipoPromo", "PRECIO_POR_CANTIDAD").ToUpperInvariant();
                var promos = SharedLocalDatabase.GetObjList(db, "promociones");
                string id = SharedLocalDatabase.Str(body, "id", "").Trim();
                Dictionary<string, object> promo = !string.IsNullOrEmpty(id) ? FindById(promos, id) : null;
                bool isNew = (promo == null);
                string actor = SharedLocalDatabase.Str(body, "autorizadoPor", "Supervisor");
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "TODAS").Trim().ToUpperInvariant();

                if (tipoPromo == "COMBO")
                {
                    double precioCombo = SharedLocalDatabase.Num(body, "precioCombo");
                    if (precioCombo <= 0) precioCombo = SharedLocalDatabase.Num(body, "nuevoPrecioUnitario");
                    if (precioCombo <= 0) return ErrorResp("Indique el precio final del combo.");

                    var arts = SharedLocalDatabase.GetObjList(db, "articulos");
                    var compsIn = body.ContainsKey("componentes") ? body["componentes"] as IEnumerable : null;
                    var cleanComps = new List<object>();
                    var descParts = new List<string>();
                    if (compsIn != null)
                    {
                        foreach (object co in compsIn)
                        {
                            var cd = co as Dictionary<string, object>;
                            if (cd == null) continue;
                            string cCi = SharedLocalDatabase.Str(cd, "codigoInterno", "").Trim().ToUpperInvariant();
                            if (string.IsNullOrEmpty(cCi)) continue;
                            Dictionary<string, object> cArt = null;
                            foreach (object ao in arts)
                            {
                                var ad = ao as Dictionary<string, object>;
                                if (ad != null && string.Equals(SharedLocalDatabase.Str(ad, "codigoInterno", ""), cCi, StringComparison.OrdinalIgnoreCase))
                                { cArt = ad; break; }
                            }
                            if (cArt == null) continue;

                            bool isPes = SharedLocalDatabase.Bool(cArt, "esPesable", false);
                            double cQty = SharedLocalDatabase.Num3(cd, "cantidad");
                            if (cQty <= 0) cQty = 1;
                            double cTol = isPes ? Math.Max(0, SharedLocalDatabase.Num3(cd, "toleranciaKg")) : 0;
                            if (isPes && cTol >= cQty) cTol = Math.Round(cQty * 0.4, 3);
                            string cNom = SharedLocalDatabase.Str(cArt, "nombre", cCi);
                            string cUni = isPes ? "KG" : "UN";

                            var cleanC = new Dictionary<string, object>();
                            cleanC["codigoInterno"] = cCi;
                            cleanC["nombre"] = cNom;
                            cleanC["unidad"] = cUni;
                            cleanC["esPesable"] = isPes;
                            cleanC["cantidad"] = Math.Round(cQty, 3);
                            cleanC["toleranciaKg"] = Math.Round(cTol, 3);
                            cleanComps.Add(cleanC);

                            descParts.Add(isPes
                                ? string.Format("{0:0.###} kg {1}{2}", cQty, cNom, cTol > 0 ? string.Format(" (±{0:0.###}kg)", cTol) : "")
                                : string.Format("{0:0.##}x {1}", cQty, cNom));
                        }
                    }

                    if (cleanComps.Count < 2)
                        return ErrorResp("Un combo debe incluir al menos 2 artículos distintos.");

                    string nombreCombo = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                    if (string.IsNullOrEmpty(nombreCombo)) nombreCombo = "Combo " + (descParts.Count > 0 ? descParts[0] : "Especial");

                    if (isNew)
                    {
                        promo = new Dictionary<string, object>();
                        promo["id"] = "COMBO-" + DateTime.Now.ToString("MMddHHmmss");
                        promos.Insert(0, promo);
                    }

                    string comboCode = SharedLocalDatabase.Str(promo, "codigoInterno", "");
                    if (string.IsNullOrEmpty(comboCode)) comboCode = SharedLocalDatabase.Str(promo, "id", "COMBO-" + DateTime.Now.ToString("HHmmss"));

                    promo["nombre"] = nombreCombo;
                    promo["tipoPromo"] = "COMBO";
                    promo["codigoInterno"] = comboCode;
                    promo["articuloNombre"] = string.Join(" + ", descParts.ToArray());
                    promo["unidad"] = "UN";
                    promo["sucursalId"] = sucId;
                    promo["lleva"] = 1;
                    promo["paga"] = 1;
                    promo["cantidadMinima"] = 1;
                    promo["precioCombo"] = Math.Round(precioCombo, 2);
                    promo["nuevoPrecioUnitario"] = Math.Round(precioCombo, 2);
                    promo["pctDescuento"] = 0;
                    promo["componentes"] = cleanComps;
                    promo["activa"] = SharedLocalDatabase.Bool(body, "activa", true);
                    promo["autorizadoPor"] = actor;
                    promo["actualizado"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                    SharedLocalDatabase.AddAudit(db, actor, isNew ? "ALTA_COMBO" : "EDICION_COMBO", "Promociones / Combos",
                        string.Format("[{0}] {1} ($ {2:N2}): {3}", sucId, nombreCombo, precioCombo, promo["articuloNombre"]), null);

                    if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, true, false);
                    var rCombo = new Dictionary<string, object>();
                    rCombo["ok"] = true;
                    rCombo["promocion"] = promo;
                    return rCombo;
                }

                string ci = SharedLocalDatabase.Str(body, "codigoInterno", "").Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(ci)) return ErrorResp("Debe seleccionar un artículo para la promoción.");

                Dictionary<string, object> artObj = null;
                foreach (object o in SharedLocalDatabase.GetObjList(db, "articulos"))
                {
                    var a = o as Dictionary<string, object>;
                    if (a != null && string.Equals(SharedLocalDatabase.Str(a, "codigoInterno", ""), ci, StringComparison.OrdinalIgnoreCase))
                    {
                        artObj = a;
                        break;
                    }
                }
                if (artObj == null) return ErrorResp("Artículo no encontrado: " + ci);

                int lleva = SharedLocalDatabase.IntVal(body, "lleva");
                int paga = SharedLocalDatabase.IntVal(body, "paga");
                double cantMin = SharedLocalDatabase.Num3(body, "cantidadMinima");
                double nuevoPu = SharedLocalDatabase.Num(body, "nuevoPrecioUnitario");
                double pctDesc = SharedLocalDatabase.Num(body, "pctDescuento");

                if (tipoPromo == "NXM")
                {
                    if (lleva < 2 || paga < 1 || paga >= lleva)
                        return ErrorResp("En promoción NxM, 'Lleva' debe ser mayor que 'Paga' (ej: Lleva 3, Paga 2).");
                    cantMin = lleva;
                }
                else if (tipoPromo == "SEGUNDA_UNIDAD_PCT")
                {
                    if (pctDesc <= 0 || pctDesc > 100)
                        return ErrorResp("Indique un porcentaje válido para la 2da unidad (ej: 50%).");
                    cantMin = 2;
                }
                else
                {
                    if (cantMin <= 0) return ErrorResp("Indique la cantidad mínima (unidades o kilos).");
                    if (nuevoPu <= 0 && pctDesc <= 0) return ErrorResp("Indique el nuevo precio unitario o porcentaje de descuento.");
                }

                if (isNew)
                {
                    promo = new Dictionary<string, object>();
                    promo["id"] = "PROMO-" + DateTime.Now.ToString("MMddHHmmss");
                    promos.Insert(0, promo);
                }

                string unidad = SharedLocalDatabase.Bool(artObj, "esPesable", false) ? "KG" : "UN";
                string defaultNombre = tipoPromo == "NXM"
                    ? string.Format("Oferta {0}x{1}", lleva, paga)
                    : (tipoPromo == "SEGUNDA_UNIDAD_PCT"
                        ? string.Format("2da Unidad -{0}%", pctDesc)
                        : string.Format("Mayorista (+{0} {1})", cantMin, unidad));

                string nombrePromo = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                if (string.IsNullOrEmpty(nombrePromo)) nombrePromo = defaultNombre;

                promo["nombre"] = nombrePromo;
                promo["tipoPromo"] = tipoPromo;
                promo["codigoInterno"] = ci;
                promo["articuloNombre"] = SharedLocalDatabase.Str(artObj, "nombre", ci);
                promo["unidad"] = unidad;
                promo["sucursalId"] = sucId;
                promo["lleva"] = lleva;
                promo["paga"] = paga;
                promo["cantidadMinima"] = cantMin;
                promo["nuevoPrecioUnitario"] = nuevoPu;
                promo["pctDescuento"] = pctDesc;
                promo["activa"] = SharedLocalDatabase.Bool(body, "activa", true);
                promo["autorizadoPor"] = actor;
                promo["actualizado"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                artObj["pendienteEtiqueta"] = true;

                SharedLocalDatabase.AddAudit(db, actor, isNew ? "ALTA_PROMOCION" : "EDICION_PROMOCION", "Promociones / Ofertas",
                    string.Format("[{0}] {1} en {2} ({3})", sucId, nombrePromo, promo["articuloNombre"], ci), null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, true, false);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["promocion"] = promo;
                return r;
            });
        }

        private Dictionary<string, object> ApiEliminarPromocion(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "").Trim();
                string actor = SharedLocalDatabase.Str(body, "autorizadoPor", "Supervisor");
                var promos = SharedLocalDatabase.GetObjList(db, "promociones");
                var p = FindById(promos, id);
                if (p == null) return ErrorResp("Promoción no encontrada.");

                promos.Remove(p);
                SharedLocalDatabase.AddAudit(db, actor, "BAJA_PROMOCION", "Promociones / Ofertas",
                    string.Format("Eliminó promoción '{0}' de {1}", SharedLocalDatabase.Str(p, "nombre", ""), SharedLocalDatabase.Str(p, "articuloNombre", "")), null);

                if (_cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(false, false, false, true, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("PROMOCION_ELIMINAR", new Dictionary<string, object> { { "id", id } });
                }
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                return r;
            });
        }

        // ==================== CONTINGENCIA OFFLINE ARCA & COLA DE REIMPRESIÓN AUTOMÁTICA ====================
        private static bool IsArcaOnline(Dictionary<string, object> arcaCfg)
        {
            if (SharedLocalDatabase.Bool(arcaCfg, "simularSinConexion", false))
                return false;

            try
            {
                if (!NetworkInterface.GetIsNetworkAvailable())
                    return false;
            }
            catch { }

            return true;
        }

        private static int CountPendingArcaInSnapshot(Dictionary<string, object> snap)
        {
            int count = 0;
            foreach (object o in SharedLocalDatabase.GetObjList(snap, "ventas"))
            {
                var v = o as Dictionary<string, object>;
                if (v == null) continue;
                bool pendFac = SharedLocalDatabase.Str(v, "estado", "ACTIVA") == "ACTIVA" &&
                    SharedLocalDatabase.Str(v, "arcaEstado", "") == "PENDIENTE_COLA";
                bool pendNc = SharedLocalDatabase.Str(v, "arcaNcEstado", "") == "PENDIENTE_COLA" &&
                    (!v.ContainsKey("notaCredito") || v["notaCredito"] == null);
                if (pendFac || pendNc) count++;
            }
            return count;
        }

        private static Dictionary<string, object> BuildArcaFiscalDataFromRealCae(Dictionary<string, object> arcaCfg, ArcaWsClient.ArcaCaeResponse caeRes)
        {
            var arcaData = new Dictionary<string, object>();
            arcaData["letra"] = caeRes.letra;
            arcaData["puntoVenta"] = caeRes.puntoVenta;
            arcaData["nroFiscal"] = caeRes.nroFiscal;
            arcaData["cbteTipo"] = caeRes.cbteTipo;
            arcaData["cae"] = caeRes.cae;
            arcaData["vtoCae"] = caeRes.vtoCae;
            arcaData["modo"] = SharedLocalDatabase.Str(arcaCfg, "modo", "HOMOLOGACION");
            arcaData["qrUrl"] = caeRes.qrUrl;
            arcaData["inicioActividades"] = SharedLocalDatabase.Str(arcaCfg, "inicioActividades", "");
            arcaData["observaciones"] = caeRes.observaciones ?? "";
            return arcaData;
        }

        private Dictionary<string, object> ApiProbarConexionArca(Dictionary<string, object> body)
        {
            var snap = _db.ReadDbSnapshot();
            string rsId = SharedLocalDatabase.Str(body, "razonSocialId", SharedLocalDatabase.Str(body, "id", "")).Trim();
            Dictionary<string, object> rs = null;
            if (!string.IsNullOrEmpty(rsId))
            {
                rs = FindById(SharedLocalDatabase.GetRazonesSociales(snap), rsId);
            }
            if (rs == null)
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "").Trim();
                if (!string.IsNullOrEmpty(sucId))
                    rs = SharedLocalDatabase.GetRazonSocialForSucursal(snap, sucId);
            }
            if (rs == null)
                return ErrorResp("Primero guarde la Razón Social con su CUIT, puntos de venta y certificado digital para probar la conexión con ARCA.");

            var pvs = new List<int>();
            var pvsMap = SharedLocalDatabase.GetDict(rs, "puntosVentaPorSucursal");
            foreach (var kv in pvsMap)
            {
                foreach (int pvN in SharedLocalDatabase.ParsePvList(kv.Value))
                    if (!pvs.Contains(pvN)) pvs.Add(pvN);
            }

            var verifyRes = ArcaWsClient.VerifyArcaConnection(_db.AppDataDir, rs, pvs);
            bool vOk = SharedLocalDatabase.Bool(verifyRes, "ok", false);
            string vMsg = SharedLocalDatabase.Str(verifyRes, "message", "");
            string vAt = SharedLocalDatabase.Str(verifyRes, "checkedAt", DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));

            _db.Mutate(db =>
            {
                var rsMut = FindById(SharedLocalDatabase.GetRazonesSociales(db), SharedLocalDatabase.Str(rs, "id", ""));
                if (rsMut != null)
                {
                    rsMut["arcaVerificadoOk"] = vOk;
                    rsMut["arcaVerificadoFecha"] = vAt;
                    rsMut["arcaVerificadoMensaje"] = vMsg;
                    if (verifyRes.ContainsKey("certNotAfter")) rsMut["certificadoVencimiento"] = verifyRes["certNotAfter"];
                }
                SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(body, "usuario", "Administrador"), "PRUEBA_CONEXION_ARCA", "Facturación ARCA",
                    string.Format("{0}: {1}", SharedLocalDatabase.Str(rs, "razonSocial", ""), vMsg), null);
                return null;
            });
            if (_cloudSync != null) _cloudSync.PushPosStateAsync(true, false, false, false, false);

            return verifyRes;
        }

        private static Dictionary<string, object> BuildArcaFiscalData(Dictionary<string, object> arcaCfg, string letra, int pv, int nroFiscal, double total)
        {
            string cae = GenerateHomologacionCae(pv, nroFiscal);
            string vtoCae = DateTime.Now.AddDays(10).ToString("dd/MM/yyyy");
            string qrJson = string.Format("{{\"ver\":1,\"fecha\":\"{0}\",\"cuit\":{1},\"ptoVta\":{2},\"tipoCmp\":{3},\"nroCmp\":{4},\"importe\":{5},\"moneda\":\"PES\",\"ctz\":1,\"tipoCodAut\":\"E\",\"codAut\":{6}}}",
                DateTime.Now.ToString("yyyy-MM-dd"),
                SharedLocalDatabase.Str(arcaCfg, "cuit", "30716543219").Replace("-", ""),
                pv,
                letra == "A" ? 1 : (letra == "B" ? 6 : 11),
                nroFiscal,
                total.ToString("0.##", CultureInfo.InvariantCulture),
                cae);
            string qrUrl = "https://www.arca.gob.ar/fe/qr/?p=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(qrJson));

            var arcaData = new Dictionary<string, object>();
            arcaData["letra"] = letra;
            arcaData["puntoVenta"] = pv;
            arcaData["nroFiscal"] = nroFiscal;
            arcaData["cae"] = cae;
            arcaData["vtoCae"] = vtoCae;
            arcaData["modo"] = SharedLocalDatabase.Str(arcaCfg, "modo", "HOMOLOGACION");
            arcaData["qrUrl"] = qrUrl;
            return arcaData;
        }

        private Dictionary<string, object> ApiSetEstadoConexionArca(Dictionary<string, object> body)
        {
            bool simularOffline = SharedLocalDatabase.Bool(body, "simularSinConexion", false);
            string actor = SharedLocalDatabase.Str(body, "usuario", "Operador");

            _db.Mutate(db =>
            {
                var arca = SharedLocalDatabase.GetDict(db, "arcaConfig");
                arca["simularSinConexion"] = simularOffline;
                SharedLocalDatabase.AddAudit(db, actor, simularOffline ? "MODO_OFFLINE_ARCA_ACTIVO" : "CONEXION_ARCA_RESTABLECIDA", "POS / ARCA",
                    simularOffline ? "Contingencia ARCA activa (tickets provisorios en cola)" : "Conexión con ARCA activa — procesando cola pendiente", null);
                return null;
            });

            if (!simularOffline)
            {
                return ProcessPendingArcaQueue();
            }

            var snap = _db.ReadDbSnapshot();
            var r = new Dictionary<string, object>();
            r["ok"] = true;
            r["arcaOnline"] = false;
            r["procesadas"] = 0;
            r["pendientes"] = CountPendingArcaInSnapshot(snap);
            return r;
        }

        private void TryAutoProcessArcaQueue()
        {
            if (!_running) return;
            try
            {
                var snap = _db.ReadDbSnapshot();
                var arcaCfg = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                if (!IsArcaOnline(arcaCfg)) return;
                if (CountPendingArcaInSnapshot(snap) <= 0) return;
                ProcessPendingArcaQueue();
            }
            catch { }
        }

        private Dictionary<string, object> ProcessPendingArcaQueue()
        {
            lock (_arcaWorkerLock)
            {
                var ticketsToAutoPrint = new List<Dictionary<string, object>>();
                int procesadas = 0;
                bool onlineNow = true;

                _db.Mutate(db =>
                {
                    var arcaCfg = SharedLocalDatabase.GetDict(db, "arcaConfig");
                    onlineNow = IsArcaOnline(arcaCfg);
                    if (!onlineNow) return null;

                    var ventas = SharedLocalDatabase.GetObjList(db, "ventas");
                    // Recorrer de más antiguo a más reciente para mantener correlatividad cronológica
                    for (int i = ventas.Count - 1; i >= 0; i--)
                    {
                        var vta = ventas[i] as Dictionary<string, object>;
                        if (vta == null) continue;
                        if (SharedLocalDatabase.Str(vta, "estado", "ACTIVA") != "ACTIVA") continue;
                        if (SharedLocalDatabase.Str(vta, "arcaEstado", "") != "PENDIENTE_COLA") continue;

                        string sucId = SharedLocalDatabase.Str(vta, "sucursalId", "SUC-01");
                        var rsCola = SharedLocalDatabase.GetRazonSocialForSucursal(db, sucId) ?? arcaCfg;
                        int pv = SharedLocalDatabase.IntVal(vta, "emisorPuntoVenta");
                        if (pv <= 0) pv = SharedLocalDatabase.GetPuntoVentaForSucursal(db, sucId);
                        if (pv <= 0) pv = GetSucursalPv(db, sucId);
                        if (!IsArcaOnline(rsCola)) continue;
                        string cliIva = SharedLocalDatabase.Str(vta, "clienteCondicionIva", "Consumidor Final");
                        string cliCuit = SharedLocalDatabase.Str(vta, "clienteCuit", "");
                        string letra = SharedLocalDatabase.Str(vta, "arcaLetraPendiente", "");
                        if (string.IsNullOrEmpty(letra))
                        {
                            letra = (cliIva.IndexOf("Inscripto", StringComparison.OrdinalIgnoreCase) >= 0) ? "A" : "B";
                            if (SharedLocalDatabase.Str(rsCola, "condicionIva", "").IndexOf("Monotributo", StringComparison.OrdinalIgnoreCase) >= 0)
                                letra = "C";
                        }

                        double total = SharedLocalDatabase.Num(vta, "total");
                        var ivaBd = vta.ContainsKey("ivaBreakdown") && vta["ivaBreakdown"] is Dictionary<string, object>
                            ? (Dictionary<string, object>)vta["ivaBreakdown"]
                            : ArcaWsClient.ComputeItemsIvaBreakdown(vta.ContainsKey("items") ? vta["items"] as IEnumerable : null, total);

                        var caeRes = ArcaWsClient.SolicitarCaeReal(_db.AppDataDir, rsCola, pv, letra, cliCuit, cliIva, total, ivaBd);
                        if (!caeRes.ok)
                        {
                            vta["arcaUltimoError"] = caeRes.error ?? "Error al autorizar en ARCA";
                            if (caeRes.networkError) { onlineNow = false; break; }
                            continue;
                        }

                        int nroFiscal = caeRes.nroFiscal;
                        string numOficial = string.Format("{0:D4}-{1:D8}", pv, nroFiscal);
                        string provNum = SharedLocalDatabase.Str(vta, "numeroProvisorio", "");

                        var arcaData = BuildArcaFiscalDataFromRealCae(rsCola, caeRes);
                        vta["tipoComprobante"] = "FACTURA_" + letra;
                        vta["numero"] = numOficial;
                        vta["nroCorto"] = nroFiscal;
                        vta["numeroProvisorio"] = provNum;
                        vta["arca"] = arcaData;
                        vta["arcaEstado"] = "EMITIDA_DESDE_COLA";
                        vta["arcaEmitidaHora"] = DateTime.Now.ToString("HH:mm:ss");
                        vta["ivaBreakdown"] = ivaBd;
                        vta["emisorRazonSocial"] = SharedLocalDatabase.Str(rsCola, "razonSocial", "CARNES MIGNANI S.R.L.");
                        vta["emisorCuit"] = SharedLocalDatabase.Str(rsCola, "cuit", "");
                        vta["emisorCondicionIva"] = SharedLocalDatabase.Str(rsCola, "condicionIva", "IVA Responsable Inscripto");
                        vta["emisorIngresosBrutos"] = SharedLocalDatabase.Str(rsCola, "ingresosBrutos", "");
                        vta["emisorInicioActividades"] = SharedLocalDatabase.Str(rsCola, "inicioActividades", "");
                        vta["emisorDomicilioFiscal"] = SharedLocalDatabase.Str(rsCola, "domicilioFiscal", "");
                        vta["emisorPuntoVenta"] = pv;

                        ticketsToAutoPrint.Add(BuildAutoPrintFiscalPayload(vta, rsCola, arcaData, provNum));
                        procesadas++;

                        SharedLocalDatabase.AddAudit(db, "Cola Automática ARCA", "FACTURA_ARCA_COLA_EMITIDA", "POS / ARCA",
                            string.Format("Reconectado con ARCA: FACTURA {0} N° {1} (CAE {2}) emitida e impresa automáticamente",
                            letra, numOficial, arcaData["cae"]), null);
                    }

                    // Segunda pasada: Notas de Crédito en cola offline (se emiten UNA sola vez al volver internet/ARCA)
                    if (onlineNow)
                    {
                        for (int i = ventas.Count - 1; i >= 0; i--)
                        {
                            var vta = ventas[i] as Dictionary<string, object>;
                            if (vta == null) continue;
                            if (!string.Equals(SharedLocalDatabase.Str(vta, "arcaNcEstado", ""), "PENDIENTE_COLA", StringComparison.OrdinalIgnoreCase)) continue;
                            if (vta.ContainsKey("notaCredito") && vta["notaCredito"] != null) { vta["arcaNcEstado"] = "EMITIDA_DESDE_COLA"; vta["ncPendiente"] = false; continue; }

                            string tipoOrig = SharedLocalDatabase.Str(vta, "tipoComprobante", "");
                            if (!tipoOrig.StartsWith("FACTURA_")) { vta["arcaNcEstado"] = ""; vta["ncPendiente"] = false; continue; }

                            string sucId = SharedLocalDatabase.Str(vta, "sucursalId", "SUC-01");
                            var rsNc = SharedLocalDatabase.GetRazonSocialForSucursal(db, sucId) ?? arcaCfg;
                            if (!IsArcaOnline(rsNc)) { onlineNow = false; break; }
                            int pv = SharedLocalDatabase.IntVal(vta, "emisorPuntoVenta");
                            if (pv <= 0) pv = SharedLocalDatabase.GetPuntoVentaForSucursal(db, sucId);
                            if (pv <= 0) pv = GetSucursalPv(db, sucId);
                            string letra = tipoOrig.Replace("FACTURA_", "");
                            int origNro = SharedLocalDatabase.IntVal(vta, "nroCorto");
                            double totVta = SharedLocalDatabase.Num(vta, "total");
                            var ivaBd = vta.ContainsKey("ivaBreakdown") && vta["ivaBreakdown"] is Dictionary<string, object>
                                ? (Dictionary<string, object>)vta["ivaBreakdown"]
                                : ArcaWsClient.ComputeItemsIvaBreakdown(vta.ContainsKey("items") ? vta["items"] as IEnumerable : null, totVta);

                            var ncRes = ArcaWsClient.SolicitarNotaCreditoReal(
                                _db.AppDataDir, rsNc, pv, letra, pv, origNro,
                                SharedLocalDatabase.Str(vta, "clienteCuit", ""),
                                SharedLocalDatabase.Str(vta, "clienteCondicionIva", "Consumidor Final"),
                                totVta, ivaBd);

                            if (!ncRes.ok)
                            {
                                vta["arcaNcUltimoError"] = ncRes.error ?? "Error al autorizar Nota de Crédito en ARCA";
                                if (ncRes.networkError) { onlineNow = false; break; }
                                continue;
                            }

                            string numNc = string.Format("{0:D4}-{1:D8}", pv, ncRes.nroFiscal);
                            string codNc = letra == "A" ? "003" : (letra == "C" ? "013" : "008");
                            var ncObj = new Dictionary<string, object>();
                            ncObj["numero"] = numNc;
                            ncObj["nroFiscal"] = ncRes.nroFiscal;
                            ncObj["puntoVenta"] = pv;
                            ncObj["letra"] = letra;
                            ncObj["cbteTipo"] = ncRes.cbteTipo;
                            ncObj["cbteTipoCodigo"] = codNc;
                            ncObj["tipo"] = "NOTA_CREDITO_" + letra;
                            ncObj["comprobanteAsociado"] = SharedLocalDatabase.Str(vta, "numero", "");
                            ncObj["comprobanteAsociadoTipo"] = tipoOrig;
                            ncObj["total"] = totVta;
                            ncObj["ivaBreakdown"] = ivaBd;
                            ncObj["cae"] = ncRes.cae;
                            ncObj["vtoCae"] = ncRes.vtoCae;
                            ncObj["qrUrl"] = ncRes.qrUrl;
                            ncObj["modo"] = SharedLocalDatabase.Str(rsNc, "modo", "HOMOLOGACION");
                            ncObj["fechaHora"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                            vta["notaCredito"] = ncObj;
                            vta["arcaNcEstado"] = "EMITIDA_DESDE_COLA";
                            vta["ncPendiente"] = false;

                            var ncArcaData = new Dictionary<string, object>();
                            ncArcaData["letra"] = letra;
                            ncArcaData["puntoVenta"] = pv;
                            ncArcaData["nroFiscal"] = ncRes.nroFiscal;
                            ncArcaData["cbteTipo"] = ncRes.cbteTipo;
                            ncArcaData["cae"] = ncRes.cae;
                            ncArcaData["vtoCae"] = ncRes.vtoCae;
                            ncArcaData["qrUrl"] = ncRes.qrUrl;
                            ncArcaData["modo"] = SharedLocalDatabase.Str(rsNc, "modo", "HOMOLOGACION");
                            ncArcaData["inicioActividades"] = SharedLocalDatabase.Str(rsNc, "inicioActividades", "");

                            var ncPayload = BuildAutoPrintFiscalPayload(vta, rsNc, ncArcaData, "");
                            ncPayload["banner"] = string.Format("NOTA DE CRÉDITO {0} N° {1}", letra, numNc);
                            ncPayload["docLetra"] = letra;
                            ncPayload["docCodigo"] = codNc;
                            ncPayload["titulo"] = "COMPROBANTE FISCAL ARCA (COLA)";
                            ticketsToAutoPrint.Add(ncPayload);
                            procesadas++;

                            SharedLocalDatabase.AddAudit(db, "Cola Automática ARCA", "NC_ARCA_COLA_EMITIDA", "POS / ARCA",
                                string.Format("Reconectado con ARCA: NOTA DE CRÉDITO {0} N° {1} (anula {2}, CAE {3}) emitida e impresa",
                                letra, numNc, SharedLocalDatabase.Str(vta, "numero", ""), ncRes.cae), null);
                        }
                    }
                    return null;
                });

                if (procesadas > 0 && _cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(true, false, true, false, false);
                }

                // Imprimir automáticamente cada factura ARCA oficial desencolada en la comandera
                if (ticketsToAutoPrint.Count > 0)
                {
                    var pc = _db.GetPcSettings();
                    string printerName = SharedLocalDatabase.Str(pc, "printerName", "SIMULADOR_VIRTUAL");
                    string paperFmt = SharedLocalDatabase.Str(pc, "paperFormat", "80MM");
                    bool cut = SharedLocalDatabase.Bool(pc, "escPosCut", true);

                    foreach (var payload in ticketsToAutoPrint)
                    {
                        var printRes = ThermalPrinterEngine.PrintTicket(payload, printerName, paperFmt, cut, false);
                        _db.Mutate(db =>
                        {
                            var imps = SharedLocalDatabase.GetObjList(db, "impresiones");
                            var entry = new Dictionary<string, object>();
                            entry["id"] = "IMP-" + DateTime.Now.ToString("HHmmssfff");
                            entry["fechaHora"] = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
                            entry["printerName"] = printRes["printerName"];
                            entry["simulated"] = printRes["simulated"];
                            entry["autoArcaCola"] = true;
                            entry["ticket"] = payload;
                            imps.Insert(0, entry);
                            if (imps.Count > 60) imps.RemoveRange(60, imps.Count - 60);
                            return null;
                        });
                    }
                }

                var snapAfter = _db.ReadDbSnapshot();
                var res = new Dictionary<string, object>();
                res["ok"] = true;
                res["arcaOnline"] = onlineNow;
                res["procesadas"] = procesadas;
                res["pendientes"] = CountPendingArcaInSnapshot(snapAfter);
                return res;
            }
        }

        private static Dictionary<string, object> BuildAutoPrintFiscalPayload(
            Dictionary<string, object> vta,
            Dictionary<string, object> arcaCfg,
            Dictionary<string, object> arcaData,
            string provNum)
        {
            string letra = SharedLocalDatabase.Str(arcaData, "letra", "B");
            string codArca = letra == "A" ? "001" : (letra == "C" ? "011" : "006");
            string tipoTxt = SharedLocalDatabase.Str(vta, "tipoComprobante", "FACTURA_B").Replace("_", " ");
            var meta = new List<object>();
            meta.Add("COMPROBANTE: " + SharedLocalDatabase.Str(vta, "numero", "") + "   FECHA: " + DateTime.Now.ToString("dd/MM/yyyy HH:mm"));
            if (!string.IsNullOrEmpty(provNum)) meta.Add("REF. COLA SIN CONEXIÓN: " + provNum);
            meta.Add("SUCURSAL: " + SharedLocalDatabase.Str(vta, "sucursalNombre", "") + "  ·  CAJERO: " + SharedLocalDatabase.Str(vta, "cajero", ""));
            string cliCuit = SharedLocalDatabase.Str(vta, "clienteCuit", "");
            meta.Add("CLIENTE: " + SharedLocalDatabase.Str(vta, "clienteNombre", "Consumidor Final") + (!string.IsNullOrEmpty(cliCuit) ? (" · CUIT/DNI: " + cliCuit) : "") + " (" + SharedLocalDatabase.Str(vta, "clienteCondicionIva", "CF") + ")");

            var ivaBd = vta.ContainsKey("ivaBreakdown") && vta["ivaBreakdown"] is Dictionary<string, object>
                ? (Dictionary<string, object>)vta["ivaBreakdown"]
                : ArcaWsClient.ComputeItemsIvaBreakdown(vta.ContainsKey("items") ? vta["items"] as IEnumerable : null, SharedLocalDatabase.Num(vta, "total"));

            var totals = new List<object>();
            double descM = SharedLocalDatabase.Num(vta, "descuentoMonto");
            if (descM > 0.01)
            {
                totals.Add(new Dictionary<string, object> { { "label", "SUBTOTAL:" }, { "value", ThermalPrinterEngine.FmtMoney(SharedLocalDatabase.Num(vta, "subtotal")) }, { "highlight", false } });
                totals.Add(new Dictionary<string, object> { { "label", "DESCUENTO:" }, { "value", "-" + ThermalPrinterEngine.FmtMoney(descM) }, { "highlight", false } });
            }
            if (letra == "A")
            {
                double n21 = SharedLocalDatabase.Num(ivaBd, "neto21");
                double i21 = SharedLocalDatabase.Num(ivaBd, "iva21");
                double n105 = SharedLocalDatabase.Num(ivaBd, "neto105");
                double i105 = SharedLocalDatabase.Num(ivaBd, "iva105");
                if (n21 > 0.004)
                {
                    totals.Add(new Dictionary<string, object> { { "label", "NETO GRAVADO 21%:" }, { "value", ThermalPrinterEngine.FmtMoney(n21) }, { "highlight", false } });
                    totals.Add(new Dictionary<string, object> { { "label", "IVA 21%:" }, { "value", ThermalPrinterEngine.FmtMoney(i21) }, { "highlight", false } });
                }
                if (n105 > 0.004)
                {
                    totals.Add(new Dictionary<string, object> { { "label", "NETO GRAVADO 10,5%:" }, { "value", ThermalPrinterEngine.FmtMoney(n105) }, { "highlight", false } });
                    totals.Add(new Dictionary<string, object> { { "label", "IVA 10,5%:" }, { "value", ThermalPrinterEngine.FmtMoney(i105) }, { "highlight", false } });
                }
            }
            totals.Add(new Dictionary<string, object> { { "label", "TOTAL:" }, { "value", ThermalPrinterEngine.FmtMoney(SharedLocalDatabase.Num(vta, "total")) }, { "highlight", true } });

            string iibb = SharedLocalDatabase.Str(arcaCfg, "ingresosBrutos", "");
            string iniAct = SharedLocalDatabase.Str(arcaCfg, "inicioActividades", "");
            var subParts = new List<string>();
            subParts.Add("CUIT: " + SharedLocalDatabase.Str(arcaCfg, "cuit", "") + " · " + SharedLocalDatabase.Str(arcaCfg, "condicionIva", "IVA Resp. Inscripto"));
            if (!string.IsNullOrEmpty(iibb) || !string.IsNullOrEmpty(iniAct))
            {
                string l2 = (!string.IsNullOrEmpty(iibb) ? ("IIBB: " + iibb) : "");
                if (!string.IsNullOrEmpty(iniAct)) l2 += (string.IsNullOrEmpty(l2) ? "" : " · ") + "Inicio Act.: " + iniAct;
                subParts.Add(l2);
            }
            string domF = SharedLocalDatabase.Str(arcaCfg, "domicilioFiscal", "");
            if (!string.IsNullOrEmpty(domF)) subParts.Add(domF);

            var p = new Dictionary<string, object>();
            p["format"] = "THERMAL";
            p["docLetra"] = letra;
            p["docCodigo"] = codArca;
            p["empresa"] = SharedLocalDatabase.Str(arcaCfg, "razonSocial", "CARNES MIGNANI S.R.L.");
            p["subEmpresa"] = string.Join("\n", subParts.ToArray());
            p["banner"] = tipoTxt + " (EMITIDA AL RECONECTAR ARCA)";
            p["metaLines"] = meta;
            p["items"] = vta.ContainsKey("items") ? vta["items"] : new List<object>();
            p["totals"] = totals;
            if (letra == "B")
            {
                p["transparenciaFiscal"] = new Dictionary<string, object>
                {
                    { "ivaContenido", SharedLocalDatabase.Num(ivaBd, "ivaTotal") },
                    { "iva21", SharedLocalDatabase.Num(ivaBd, "iva21") },
                    { "iva105", SharedLocalDatabase.Num(ivaBd, "iva105") },
                    { "otrosImpuestos", 0.0 }
                };
            }
            p["arcaCae"] = SharedLocalDatabase.Str(arcaData, "cae", "");
            p["arcaVto"] = SharedLocalDatabase.Str(arcaData, "vtoCae", "");
            p["arcaQrUrl"] = SharedLocalDatabase.Str(arcaData, "qrUrl", "");
            p["arcaModo"] = SharedLocalDatabase.Str(arcaData, "modo", "");
            p["footer"] = "Comprobante fiscal emitido automáticamente al restablecer conexión con ARCA";
            return p;
        }

        // ==================== CLIENTES Y CUENTA CORRIENTE ====================
        private Dictionary<string, object> ApiGuardarCliente(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var clientes = SharedLocalDatabase.GetObjList(db, "clientes");
                string id = SharedLocalDatabase.Str(body, "id", "").Trim();
                string nombre = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                if (string.IsNullOrEmpty(nombre)) return ErrorResp("El nombre del cliente es obligatorio.");

                Dictionary<string, object> cli = !string.IsNullOrEmpty(id) ? FindById(clientes, id) : null;
                bool isNew = (cli == null);
                if (isNew)
                {
                    cli = new Dictionary<string, object>();
                    cli["id"] = "CLI-" + DateTime.Now.ToString("MMddHHmmss");
                    cli["saldoActual"] = 0.0;
                    clientes.Insert(1, cli);
                }

                cli["nombre"] = nombre;
                cli["cuitDni"] = SharedLocalDatabase.Str(body, "cuitDni", "");
                cli["condicionIva"] = SharedLocalDatabase.Str(body, "condicionIva", "Consumidor Final");
                cli["telefono"] = SharedLocalDatabase.Str(body, "telefono", "");
                cli["direccion"] = SharedLocalDatabase.Str(body, "direccion", "");
                cli["limiteCredito"] = SharedLocalDatabase.Num(body, "limiteCredito");
                cli["habilitaCtaCte"] = SharedLocalDatabase.Bool(body, "habilitaCtaCte", true);
                cli["activo"] = true;

                SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(body, "usuario", "Caja"), isNew ? "ALTA_CLIENTE" : "EDICION_CLIENTE", "Clientes",
                    nombre + " (" + cli["condicionIva"] + ")", null);

                if (_cloudSync != null)
                {
                    string mayIdSave = SharedLocalDatabase.Str(cli, "mayoristaId", "");
                    string cliIdNow = SharedLocalDatabase.Str(cli, "id", "");
                    if (string.IsNullOrEmpty(mayIdSave) && cliIdNow.StartsWith("MAY-", StringComparison.OrdinalIgnoreCase))
                        mayIdSave = cliIdNow.Substring(4);
                    _cloudSync.EnqueueOrExecuteCloudAction("CLIENTE_GUARDAR", new Dictionary<string, object>
                    {
                        { "clienteLocalId", cliIdNow },
                        { "mayoristaId", mayIdSave },
                        { "nombre", nombre },
                        { "cuitDni", SharedLocalDatabase.Str(cli, "cuitDni", "") },
                        { "condicionIva", SharedLocalDatabase.Str(cli, "condicionIva", "Consumidor Final") },
                        { "telefono", SharedLocalDatabase.Str(cli, "telefono", "") },
                        { "direccion", SharedLocalDatabase.Str(cli, "direccion", "") },
                        { "limiteCredito", SharedLocalDatabase.Num(cli, "limiteCredito") }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["cliente"] = cli;
                return r;
            });
        }

        private Dictionary<string, object> ApiPagoCtaCte(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                if (!SharedLocalDatabase.Bool(body, "fromAdmin", false))
                {
                    return ErrorResp("Los pagos de Cuenta Corriente se registran únicamente desde el Panel Administrativo (módulo Cuentas Corrientes).");
                }
                string cliId = SharedLocalDatabase.Str(body, "clienteId", "");
                double monto = SharedLocalDatabase.Num(body, "monto");
                string metodo = SharedLocalDatabase.Str(body, "metodo", "EFECTIVO").ToUpperInvariant();
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "");
                string actor = SharedLocalDatabase.Str(body, "usuario", "Caja");

                var cli = FindById(SharedLocalDatabase.GetObjList(db, "clientes"), cliId);
                if (cli == null) return ErrorResp("Cliente no encontrado.");
                if (monto <= 0) return ErrorResp("El monto debe ser mayor a cero.");

                string turnoId = "ADMIN";
                if (!string.IsNullOrEmpty(sucId))
                {
                    string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                    var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                    var caja = ResolveOpenCaja(cajas, sucId, cajaNumero);
                    if (caja == null)
                        return ErrorResp("CAJA_CERRADA: Debe abrir la caja con el fondo inicial antes de registrar cobros de Cuenta Corriente.");
                    turnoId = SharedLocalDatabase.Str(caja, "turnoId", "SIN-TURNO");
                }

                cli["saldoActual"] = Math.Round(SharedLocalDatabase.Num(cli, "saldoActual") - monto, 2);

                if (!string.IsNullOrEmpty(sucId))
                {
                    var movs = SharedLocalDatabase.GetObjList(db, "movimientosCajaSucursal");
                    var m = new Dictionary<string, object>();
                    m["id"] = "COB-" + DateTime.Now.ToString("HHmmssfff");
                    m["turnoId"] = turnoId;
                    m["sucursalId"] = sucId;
                    m["sucursalNombre"] = GetSucursalName(db, sucId);
                    m["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                    m["hora"] = DateTime.Now.ToString("HH:mm");
                    m["grupo"] = "COBRO_CTACTE";
                    m["tipo"] = "COBRO_CTACTE";
                    m["metodo"] = metodo;
                    m["clienteId"] = cliId;
                    m["clienteNombre"] = cli["nombre"];
                    m["concepto"] = "Cobro Cta. Cte.: " + cli["nombre"] + " (" + metodo + ")";
                    m["cajero"] = actor;
                    m["monto"] = monto;
                    m["afectaEfectivo"] = (metodo == "EFECTIVO");
                    movs.Insert(0, m);
                }

                SharedLocalDatabase.AddAudit(db, actor, "COBRO_CTA_CTE", "Clientes / Caja",
                    string.Format("{0} abonó $ {1:N2} ({2})", cli["nombre"], monto, metodo), null);

                if (_cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(false, false, true, false, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("CTACTE_PAGO", new Dictionary<string, object>
                    {
                        { "clienteId", SharedLocalDatabase.Str(cli, "mayoristaId", cliId) },
                        { "fecha", DateTime.Now.ToString("yyyy-MM-dd") },
                        { "monto", monto },
                        { "metodoPago", metodo },
                        { "observaciones", "Cobro en Caja POS (" + actor + ")" }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["cliente"] = cli;
                return r;
            });
        }

        // ==================== MINI-PUESTO ADMINISTRATIVO: COMPRAS DE SUCURSAL ====================
        private Dictionary<string, object> ApiGuardarCompra(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string sucId = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                string sucNom = GetSucursalName(db, sucId);
                string provId = SharedLocalDatabase.Str(body, "proveedorId", "");
                var prov = FindById(SharedLocalDatabase.GetObjList(db, "proveedores"), provId);
                string provNom = prov != null ? SharedLocalDatabase.Str(prov, "nombre", "") : SharedLocalDatabase.Str(body, "proveedorNombre", "Proveedor Local");

                double monto = SharedLocalDatabase.Num(body, "montoTotal");
                if (monto <= 0) return ErrorResp("El monto de la compra debe ser mayor a cero.");

                string condicion = SharedLocalDatabase.Str(body, "condicionPago", "CUENTA_CORRIENTE").ToUpperInvariant(); // CAJA_SUCURSAL | CUENTA_CORRIENTE | TESORERIA_CENTRAL
                string sector = SharedLocalDatabase.Str(body, "sector", "Almacén");
                string actor = SharedLocalDatabase.Str(body, "usuario", "Encargado Sucursal");
                string origenCarga = SharedLocalDatabase.Str(body, "origenCarga", "MINI_ADMIN_SUCURSAL");
                int nro = SharedLocalDatabase.NextSeq(db, "compra", 800);

                var compra = new Dictionary<string, object>();
                compra["id"] = "CMP-" + nro;
                compra["numeroInterno"] = nro;
                compra["fecha"] = SharedLocalDatabase.Str(body, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                compra["hora"] = DateTime.Now.ToString("HH:mm");
                compra["sucursalId"] = sucId;
                compra["sucursalNombre"] = sucNom;
                compra["proveedorId"] = provId;
                compra["proveedorNombre"] = provNom;
                compra["tipoComprobante"] = SharedLocalDatabase.Str(body, "tipoComprobante", "Factura / Remito");
                compra["numeroComprobante"] = SharedLocalDatabase.Str(body, "numeroComprobante", "");
                compra["sector"] = sector;
                compra["detalle"] = SharedLocalDatabase.Str(body, "detalle", "Compra de mercadería");
                compra["montoTotal"] = monto;
                compra["condicionPago"] = condicion;
                compra["origenCarga"] = origenCarga;
                compra["creadoPor"] = actor;
                compra["estado"] = "ACTIVA";

                var compras = SharedLocalDatabase.GetObjList(db, "compras");
                compras.Insert(0, compra);

                if (condicion == "CUENTA_CORRIENTE" && prov != null)
                {
                    prov["saldoPendiente"] = Math.Round(SharedLocalDatabase.Num(prov, "saldoPendiente") + monto, 2);
                }
                else if (condicion == "CAJA_SUCURSAL")
                {
                    // Impactar automáticamente como egreso de efectivo en la caja abierta de la sucursal
                    string cajaNumero = SharedLocalDatabase.Str(body, "cajaNumero", "Caja 01");
                    var cajas = SharedLocalDatabase.GetDict(db, "cajasAbiertas");
                    var caja = ResolveOpenCaja(cajas, sucId, cajaNumero);
                    if (caja == null)
                        return ErrorResp("CAJA_CERRADA: Debe abrir la caja con el fondo inicial antes de pagar compras con efectivo de caja.");
                    double efvoDispCompra = CalcEfectivoDisponibleTurno(db, caja);
                    if (monto > efvoDispCompra + 0.009)
                        return ErrorResp(string.Format("Efectivo insuficiente en caja para pagar esta compra. Disponible: $ {0:N2}.", efvoDispCompra));
                    string turnoId = SharedLocalDatabase.Str(caja, "turnoId", "SIN-TURNO");

                    int nroEgr = SharedLocalDatabase.NextSeq(db, "egreso", 501);
                    var movs = SharedLocalDatabase.GetObjList(db, "movimientosCajaSucursal");
                    var egr = new Dictionary<string, object>();
                    egr["id"] = "EGR-" + nroEgr;
                    egr["numero"] = nroEgr;
                    egr["turnoId"] = turnoId;
                    egr["sucursalId"] = sucId;
                    egr["sucursalNombre"] = sucNom;
                    egr["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                    egr["hora"] = DateTime.Now.ToString("HH:mm");
                    egr["grupo"] = "EGRESO";
                    egr["tipo"] = "PAGO_COMPRA_LOCAL";
                    egr["categoria"] = "Compra Proveedor (" + sector + ")";
                    egr["concepto"] = "Pago Compra #" + nro + " — " + provNom + ": " + compra["detalle"];
                    string cmpTitular = SharedLocalDatabase.Str(caja, "cajeroNombre", "").Trim();
                    bool cmpOtro = !string.IsNullOrEmpty(cmpTitular)
                        && !string.Equals(UnifiedCloudSync.NormalizeKey(actor), UnifiedCloudSync.NormalizeKey(cmpTitular), StringComparison.OrdinalIgnoreCase);
                    egr["cajero"] = actor;
                    egr["realizadoPor"] = actor;
                    egr["cajaTitular"] = string.IsNullOrEmpty(cmpTitular) ? actor : cmpTitular;
                    egr["operadoPorOtroCajero"] = cmpOtro;
                    egr["registroCajero"] = cmpOtro ? ("Caja de " + cmpTitular + " · Realizado por " + actor) : actor;
                    egr["responsable"] = actor;
                    egr["monto"] = monto;
                    egr["afectaEfectivo"] = true;
                    egr["compraId"] = compra["id"];
                    movs.Insert(0, egr);
                }

                SharedLocalDatabase.AddAudit(db, actor, "ALTA_COMPRA", "Compras / Mini-Admin",
                    string.Format("[{0}] {1} · Sector {2} · $ {3:N2} ({4})", sucNom, provNom, sector, monto, condicion), null);

                if (_cloudSync != null)
                {
                    string provRubro = prov != null
                        ? SharedLocalDatabase.Str(prov, "rubroPrincipal", "Mercadería / Hacienda")
                        : SharedLocalDatabase.Str(body, "rubro", "Mercadería / Hacienda");
                    if (string.IsNullOrWhiteSpace(provRubro)) provRubro = "Mercadería / Hacienda";
                    _cloudSync.PushPosStateAsync(false, false, true, false, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("COMPRA_SUCURSAL", new Dictionary<string, object>
                    {
                        { "id", compra["id"] },
                        { "posCompraId", compra["id"] },
                        { "proveedorId", provId },
                        { "proveedorNombre", provNom },
                        { "rubro", provRubro },
                        { "sucursalId", sucId },
                        { "sucursalNombre", sucNom },
                        { "fecha", compra["fecha"] },
                        { "tipoComprobante", SharedLocalDatabase.Str(compra, "tipoComprobante", "Factura A") },
                        { "numeroComprobante", compra["numeroComprobante"] },
                        { "sector", sector },
                        { "detalle", compra["detalle"] },
                        { "montoTotal", monto },
                        { "condicionPago", condicion == "CUENTA_CORRIENTE" ? "cuenta_corriente" : "contado" },
                        { "creadoPor", actor }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["compra"] = compra;
                return r;
            });
        }

        private Dictionary<string, object> ApiGuardarProveedor(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string nombre = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                if (string.IsNullOrEmpty(nombre)) return ErrorResp("Nombre de proveedor obligatorio.");
                var provs = SharedLocalDatabase.GetObjList(db, "proveedores");
                var p = new Dictionary<string, object>();
                p["id"] = Guid.NewGuid().ToString();
                p["nombre"] = nombre;
                p["cuit"] = SharedLocalDatabase.Str(body, "cuit", "");
                p["sectorDefault"] = SharedLocalDatabase.Str(body, "sectorDefault", "Almacén");
                p["telefono"] = SharedLocalDatabase.Str(body, "telefono", "");
                p["saldoPendiente"] = 0.0;
                p["activo"] = true;
                provs.Add(p);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("PROVEEDOR_ALTA", new Dictionary<string, object>
                    {
                        { "id", p["id"] },
                        { "nombre", nombre },
                        { "cuit", p["cuit"] },
                        { "rubroPrincipal", "Mercadería / Hacienda" },
                        { "telefono", p["telefono"] }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["proveedor"] = p;
                return r;
            });
        }

        // ==================== INTERPASES INTEGRADOS (CLON EXACTO DEL FLUJO ORIGINAL: SUCURSAL + PRODUCCIÓN + EDICIÓN AUDITADA) ====================
        private static List<object> NormalizeInterpaseItems(object rawItems, out double totMonto, out double totKg, out double totUn)
        {
            totMonto = 0; totKg = 0; totUn = 0;
            var clean = new List<object>();
            IEnumerable en = rawItems as IEnumerable;
            if (en == null || rawItems is string) return clean;
            foreach (object o in en)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                string uni = SharedLocalDatabase.Str(d, "unidad", "UN").ToUpperInvariant();
                double cant = Math.Round(SharedLocalDatabase.Num3(d, "cantidad"), 3);
                if (cant <= 0) continue;
                double pu = Math.Round(SharedLocalDatabase.Num(d, "precioUnitario"), 2);
                double sub = Math.Round(cant * pu, 2);
                totMonto += sub;
                if (uni == "KG") totKg += cant; else totUn += cant;

                var item = new Dictionary<string, object>();
                item["codigoInterno"] = SharedLocalDatabase.Str(d, "codigoInterno", "");
                item["codigoBarras"] = SharedLocalDatabase.Str(d, "codigoBarras", "");
                item["nombre"] = SharedLocalDatabase.Str(d, "nombre", "");
                item["rubro"] = SharedLocalDatabase.Str(d, "rubro", "");
                item["sector"] = SharedLocalDatabase.Str(d, "sector", "");
                item["unidad"] = uni;
                item["cantidad"] = cant;
                item["precioUnitario"] = pu;
                item["subtotal"] = sub;
                clean.Add(item);
            }
            totMonto = Math.Round(totMonto, 2);
            totKg = Math.Round(totKg, 3);
            totUn = Math.Round(totUn, 2);
            return clean;
        }

        private Dictionary<string, object> ApiCrearInterpase(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                int nro = SharedLocalDatabase.NextSeq(db, "interpase", 900);
                string tipo = SharedLocalDatabase.Str(body, "tipo", "SUCURSAL").ToUpperInvariant();
                if (tipo != "PRODUCCION") tipo = "SUCURSAL";

                string origId = SharedLocalDatabase.Str(body, "origenId", "SUC-01");
                string destId = SharedLocalDatabase.Str(body, "destinoId", tipo == "PRODUCCION" ? "FRIGO" : "SUC-02");
                if (origId == destId) return ErrorResp("La sucursal de origen y destino no pueden ser la misma.");

                double totM, totKg, totUn;
                var itemsEnv = NormalizeInterpaseItems(body.ContainsKey("items") ? body["items"] : (body.ContainsKey("itemsEnviados") ? body["itemsEnviados"] : null), out totM, out totKg, out totUn);
                if (itemsEnv.Count == 0) return ErrorResp("Agregue al menos un artículo al interpase.");
                foreach (object io in itemsEnv)
                {
                    var idict = io as Dictionary<string, object>;
                    if (idict != null && (SharedLocalDatabase.Num(idict, "precioUnitario") <= 0 || SharedLocalDatabase.Num(idict, "subtotal") <= 0))
                        return ErrorResp("No puede salir mercadería en $0 (" + SharedLocalDatabase.Str(idict, "nombre", "artículo") + "). Cargue el precio antes de emitir el interpase.");
                }

                string nowFull = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                var it = new Dictionary<string, object>();
                it["id"] = "INT-" + nro;
                it["numero"] = nro;
                it["tipo"] = tipo;
                it["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                it["hora"] = DateTime.Now.ToString("HH:mm");
                it["fechaCreacion"] = nowFull;
                it["origenId"] = origId;
                it["origenNombre"] = GetSucursalName(db, origId);
                it["destinoId"] = destId;
                it["destinoNombre"] = GetSucursalName(db, destId);
                it["sector"] = SharedLocalDatabase.Str(body, "sector", "GENERAL");
                it["cajero"] = SharedLocalDatabase.Str(body, "cajero", "Operador");
                it["observaciones"] = SharedLocalDatabase.Str(body, "observaciones", "");
                it["total"] = totM;
                it["totalEnviado"] = totM;
                it["totalKg"] = totKg;
                it["totalKgEnviado"] = totKg;
                it["totalUn"] = totUn;
                it["totalUnidEnviado"] = totUn;
                it["items"] = itemsEnv;
                it["itemsEnviados"] = itemsEnv;
                it["itemsDevueltos"] = new List<object>();
                it["totalDevuelto"] = 0.0;
                it["totalKgDevuelto"] = 0.0;
                it["totalUnidDevuelto"] = 0.0;
                it["historialModificaciones"] = new List<object>();
                it["estado"] = (tipo == "PRODUCCION") ? "EN_PRODUCCION" : "ENVIADO";

                // Actualizar último precio conocido en la sucursal de origen si el operador lo ingresó/ajustó
                var articulos = SharedLocalDatabase.GetObjList(db, "articulos");
                foreach (object io in itemsEnv)
                {
                    var idict = io as Dictionary<string, object>;
                    if (idict == null) continue;
                    double pu = SharedLocalDatabase.Num(idict, "precioUnitario");
                    string ci = SharedLocalDatabase.Str(idict, "codigoInterno", "");
                    if (pu <= 0 || string.IsNullOrEmpty(ci)) continue;
                    foreach (object ao in articulos)
                    {
                        var ad = ao as Dictionary<string, object>;
                        if (ad != null && string.Equals(SharedLocalDatabase.Str(ad, "codigoInterno", ""), ci, StringComparison.OrdinalIgnoreCase))
                        {
                            var ps = SharedLocalDatabase.GetDict(ad, "preciosSucursal");
                            ps[origId] = pu;
                            break;
                        }
                    }
                }

                SharedLocalDatabase.GetObjList(db, "interpases").Insert(0, it);
                SharedLocalDatabase.AddAudit(db, SharedLocalDatabase.Str(it, "cajero", ""), tipo == "PRODUCCION" ? "ENVIO_A_PRODUCCION" : "ENVIO_INTERPASE", "Interpases",
                    string.Format("{0} ({1}): {2} -> {3} · Sector {4} ($ {5:N2})", it["id"], tipo, it["origenNombre"], it["destinoNombre"], it["sector"], totM), null);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_CREAR", new Dictionary<string, object>
                    {
                        { "localId", it["id"] },
                        { "tipo", tipo },
                        { "sector", it["sector"] },
                        { "cajero", it["cajero"] },
                        { "origenNombre", it["origenNombre"] },
                        { "origenCodigo", origId },
                        { "destinoNombre", it["destinoNombre"] },
                        { "destinoCodigo", destId },
                        { "observaciones", it["observaciones"] },
                        { "items", itemsEnv },
                        { "interpaseSnapshot", it }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["interpase"] = it;
                return r;
            });
        }

        private Dictionary<string, object> ApiRecibirInterpase(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                var it = FindById(SharedLocalDatabase.GetObjList(db, "interpases"), id);
                if (it == null) return ErrorResp("Interpase no encontrado.");
                if (SharedLocalDatabase.Str(it, "estado", "") == "ANULADO") return ErrorResp("No se puede recibir un interpase anulado.");

                string actor = SharedLocalDatabase.Str(body, "usuario", "Sucursal Destino");
                string obsRec = SharedLocalDatabase.Str(body, "observacionesRecepcion", "");
                string nowFull = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                // Procesar diferencias de kilos/cantidades recibidas si la sucursal ajustó cantidades al recibir
                var diffs = new List<string>();
                if (body.ContainsKey("itemsRecibidos") && body["itemsRecibidos"] is IEnumerable && !(body["itemsRecibidos"] is string))
                {
                    var rawRecList = new List<object>();
                    foreach (object rawObj in (IEnumerable)body["itemsRecibidos"])
                    {
                        var rd = rawObj as Dictionary<string, object>;
                        if (rd == null) continue;
                        var copy = new Dictionary<string, object>(rd);
                        if (copy.ContainsKey("cantidadRecibida") && !copy.ContainsKey("cantidad"))
                        {
                            copy["cantidad"] = copy["cantidadRecibida"];
                        }
                        rawRecList.Add(copy);
                    }
                    double totRec, kgRec, unRec;
                    var normRec = NormalizeInterpaseItems(rawRecList, out totRec, out kgRec, out unRec);
                    if (normRec.Count > 0)
                    {
                        var envList = SharedLocalDatabase.GetObjList(it, "itemsEnviados");
                        for (int i = 0; i < normRec.Count; i++)
                        {
                            var nr = normRec[i] as Dictionary<string, object>;
                            var ev = (i < envList.Count) ? (envList[i] as Dictionary<string, object>) : null;
                            if (nr != null && ev != null)
                            {
                                double cEnv = SharedLocalDatabase.Num3(ev, "cantidad");
                                double cRec = SharedLocalDatabase.Num3(nr, "cantidad");
                                double dif = Math.Round(cRec - cEnv, 3);
                                nr["cantidadEnviada"] = cEnv;
                                nr["diferencia"] = dif;
                                if (Math.Abs(dif) > 0.0009)
                                {
                                    string uni = SharedLocalDatabase.Str(nr, "unidad", "KG");
                                    diffs.Add(string.Format("{0}: enviado {1} {2} -> recibido {3} {2} ({4}{5} {2})",
                                        SharedLocalDatabase.Str(nr, "nombre", ""),
                                        cEnv.ToString("0.###", CultureInfo.InvariantCulture), uni,
                                        cRec.ToString("0.###", CultureInfo.InvariantCulture),
                                        dif > 0 ? "+" : "", dif.ToString("0.###", CultureInfo.InvariantCulture)));
                                }
                            }
                        }
                        it["itemsRecibidos"] = normRec;
                        it["totalRecibido"] = totRec;
                        it["totalKgRecibido"] = kgRec;
                        it["tieneDiferenciaRecepcion"] = diffs.Count > 0;
                        it["conDiferenciaRecepcion"] = diffs.Count > 0;
                        if (diffs.Count > 0)
                        {
                            it["diferenciasRecepcion"] = string.Join(" | ", diffs.ToArray());
                            var hist = SharedLocalDatabase.GetObjList(it, "historialModificaciones");
                            var h = new Dictionary<string, object>();
                            h["fecha"] = nowFull;
                            h["accion"] = "RECEPCION_CON_DIFERENCIA";
                            h["usuario"] = actor;
                            h["motivo"] = string.IsNullOrWhiteSpace(obsRec) ? "Diferencia de pesaje/cantidad al recibir" : obsRec;
                            h["resumenCambios"] = string.Join(" | ", diffs.ToArray());
                            hist.Insert(0, h);
                            if (string.IsNullOrWhiteSpace(obsRec)) obsRec = "Diferencia al recibir: " + string.Join("; ", diffs.ToArray());
                            else obsRec = obsRec + " · " + string.Join("; ", diffs.ToArray());
                        }
                    }
                }

                it["estado"] = "RECIBIDO";
                it["recibidoPor"] = actor;
                it["horaRecepcion"] = nowFull;
                it["fechaRecepcion"] = nowFull;
                if (!string.IsNullOrEmpty(obsRec)) it["observacionesRecepcion"] = obsRec;

                SharedLocalDatabase.AddAudit(db, actor, diffs.Count > 0 ? "RECEPCION_INTERPASE_DIFERENCIA" : "RECEPCION_INTERPASE", "Interpases",
                    "Confirmado " + id + " en " + it["destinoNombre"] + (string.IsNullOrEmpty(obsRec) ? "" : " · " + obsRec), null);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_RECIBIR", new Dictionary<string, object>
                    {
                        { "id", id }, { "usuario", actor }, { "observaciones", obsRec }, { "interpaseSnapshot", it }
                    });
                    if (diffs.Count > 0 && it.ContainsKey("itemsRecibidos"))
                    {
                        _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_EDITAR", new Dictionary<string, object>
                        {
                            { "id", id }, { "usuario", actor }, { "motivo", obsRec }, { "items", it["itemsRecibidos"] }, { "interpaseSnapshot", it }
                        });
                    }
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["interpase"] = it;
                return r;
            });
        }

        private Dictionary<string, object> ApiCompletarProduccionInterpase(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                var it = FindById(SharedLocalDatabase.GetObjList(db, "interpases"), id);
                if (it == null) return ErrorResp("Interpase de producción no encontrado.");
                if (SharedLocalDatabase.Str(it, "estado", "") == "ANULADO") return ErrorResp("El interpase está anulado.");

                double totDev, kgDev, unDev;
                var itemsDev = NormalizeInterpaseItems(body.ContainsKey("itemsDevueltos") ? body["itemsDevueltos"] : null, out totDev, out kgDev, out unDev);
                if (itemsDev.Count == 0) return ErrorResp("Cargue al menos un artículo devuelto ya producido.");
                foreach (object io in itemsDev)
                {
                    var idict = io as Dictionary<string, object>;
                    if (idict != null && (SharedLocalDatabase.Num(idict, "precioUnitario") <= 0 || SharedLocalDatabase.Num(idict, "subtotal") <= 0))
                        return ErrorResp("No puede salir mercadería producida en $0 (" + SharedLocalDatabase.Str(idict, "nombre", "artículo") + "). Cargue el precio antes de completar.");
                }

                string actor = SharedLocalDatabase.Str(body, "usuario", "Producción");
                string obsProd = SharedLocalDatabase.Str(body, "observacionesProduccion", "");
                string nowFull = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                it["itemsDevueltos"] = itemsDev;
                it["totalDevuelto"] = totDev;
                it["totalKgDevuelto"] = kgDev;
                it["totalUnidDevuelto"] = unDev;
                it["estado"] = "COMPLETADO";
                it["recibidoPor"] = actor;
                it["fechaRecepcion"] = nowFull;
                it["horaRecepcion"] = nowFull;
                if (!string.IsNullOrEmpty(obsProd)) it["observacionesProduccion"] = obsProd;

                SharedLocalDatabase.AddAudit(db, actor, "PRODUCCION_COMPLETADA", "Interpases",
                    string.Format("{0}: Devuelto producido {1} -> {2} ($ {3:N2})", id, it["destinoNombre"], it["origenNombre"], totDev), null);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_PRODUCCION", new Dictionary<string, object>
                    {
                        { "id", id }, { "itemsDevueltos", itemsDev }, { "usuario", actor }, { "observaciones", obsProd }, { "interpaseSnapshot", it }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["interpase"] = it;
                return r;
            });
        }

        private Dictionary<string, object> ApiEditarInterpase(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                string motivo = SharedLocalDatabase.Str(body, "motivo", "").Trim();
                string actor = SharedLocalDatabase.Str(body, "usuario", "Operador");
                if (string.IsNullOrEmpty(motivo)) return ErrorResp("El motivo de la modificación es obligatorio.");

                var it = FindById(SharedLocalDatabase.GetObjList(db, "interpases"), id);
                if (it == null) return ErrorResp("Interpase no encontrado.");
                if (SharedLocalDatabase.Str(it, "estado", "") == "ANULADO") return ErrorResp("No se puede editar un interpase anulado.");

                double oldTot = SharedLocalDatabase.Num(it, "totalEnviado") > 0 ? SharedLocalDatabase.Num(it, "totalEnviado") : SharedLocalDatabase.Num(it, "total");
                double totM, totKg, totUn;
                var nuevosItems = NormalizeInterpaseItems(body.ContainsKey("items") ? body["items"] : null, out totM, out totKg, out totUn);
                if (nuevosItems.Count == 0) return ErrorResp("El interpase debe conservar al menos un producto (o anúlelo).");
                foreach (object io in nuevosItems)
                {
                    var idict = io as Dictionary<string, object>;
                    if (idict != null && (SharedLocalDatabase.Num(idict, "precioUnitario") <= 0 || SharedLocalDatabase.Num(idict, "subtotal") <= 0))
                        return ErrorResp("No puede guardar mercadería en $0 (" + SharedLocalDatabase.Str(idict, "nombre", "artículo") + ").");
                }

                it["items"] = nuevosItems;
                it["itemsEnviados"] = nuevosItems;
                it["total"] = totM;
                it["totalEnviado"] = totM;
                it["totalKg"] = totKg;
                it["totalKgEnviado"] = totKg;
                it["totalUn"] = totUn;
                it["totalUnidEnviado"] = totUn;

                var hist = SharedLocalDatabase.GetObjList(it, "historialModificaciones");
                var h = new Dictionary<string, object>();
                h["accion"] = "MODIFICADO";
                h["usuario"] = actor;
                h["fecha"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                h["motivo"] = motivo;
                h["resumenCambios"] = string.Format("Total anterior: $ {0:N2} -> Nuevo total: $ {1:N2} ({2} ítems)", oldTot, totM, nuevosItems.Count);
                hist.Insert(0, h);

                SharedLocalDatabase.AddAudit(db, actor, "MODIFICACION_INTERPASE", "Interpases",
                    string.Format("{0} modificado ($ {1:N2} -> $ {2:N2}) · Motivo: {3}", id, oldTot, totM, motivo), null);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_EDITAR", new Dictionary<string, object>
                    {
                        { "id", id }, { "motivo", motivo }, { "usuario", actor },
                        { "itemsEnviados", nuevosItems }, { "totalEnviado", totM }, { "interpaseSnapshot", it }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["interpase"] = it;
                return r;
            });
        }

        private Dictionary<string, object> ApiAnularInterpase(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                string motivo = SharedLocalDatabase.Str(body, "motivo", "").Trim();
                string actor = SharedLocalDatabase.Str(body, "usuario", "Operador");
                if (string.IsNullOrEmpty(motivo)) return ErrorResp("Indique el motivo de anulación del interpase.");

                var it = FindById(SharedLocalDatabase.GetObjList(db, "interpases"), id);
                if (it == null) return ErrorResp("Interpase no encontrado.");

                it["estado"] = "ANULADO";
                var hist = SharedLocalDatabase.GetObjList(it, "historialModificaciones");
                var h = new Dictionary<string, object>();
                h["accion"] = "ANULADO";
                h["usuario"] = actor;
                h["fecha"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
                h["motivo"] = motivo;
                h["resumenCambios"] = "Comprobante anulado — excluido de totales";
                hist.Insert(0, h);

                SharedLocalDatabase.AddAudit(db, actor, "ANULACION_INTERPASE", "Interpases",
                    string.Format("{0} anulado · Motivo: {1}", id, motivo), null);

                if (_cloudSync != null)
                {
                    _cloudSync.EnqueueOrExecuteCloudAction("INTERPASE_ANULAR", new Dictionary<string, object>
                    {
                        { "id", id }, { "motivo", motivo }, { "usuario", actor }, { "interpaseSnapshot", it }
                    });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["interpase"] = it;
                return r;
            });
        }

        // ==================== TESORERÍA CENTRAL Y RRHH ====================
        private Dictionary<string, object> ApiConfirmarRetiroTesoreria(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                var pend = FindById(SharedLocalDatabase.GetObjList(db, "tesoreriaRetirosPendientes"), id);
                if (pend == null) return ErrorResp("Retiro pendiente no encontrado.");
                if (SharedLocalDatabase.Str(pend, "estado", "") == "RECIBIDO")
                    return ErrorResp("Este retiro ya fue ingresado en Tesorería.");

                string actor = SharedLocalDatabase.Str(body, "usuario", "Tesorería Central");
                pend["estado"] = "RECIBIDO";
                pend["recibidoPor"] = actor;
                pend["fechaRecepcion"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

                var tesMovs = SharedLocalDatabase.GetObjList(db, "tesoreriaMovimientos");
                var tm = new Dictionary<string, object>();
                tm["id"] = "TES-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                tm["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                tm["hora"] = DateTime.Now.ToString("HH:mm");
                tm["tipo"] = "INGRESO";
                tm["categoria"] = "Retiro de Sucursal";
                tm["sucursalNombre"] = pend["sucursalNombre"];
                tm["concepto"] = string.Format("Recepción Retiro #{0} de {1} ({2})", pend["numero"], pend["sucursalNombre"], pend["observaciones"]);
                tm["monto"] = pend["monto"];
                tm["responsable"] = actor;
                tesMovs.Insert(0, tm);

                SharedLocalDatabase.AddAudit(db, actor, "RECEPCION_RETIRO_SUCURSAL", "Tesorería",
                    string.Format("Ingresado Retiro #{0} de {1} por $ {2:N2}", pend["numero"], pend["sucursalNombre"], SharedLocalDatabase.Num(pend, "monto")), null);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                return r;
            });
        }

        private Dictionary<string, object> ApiMovimientoTesoreriaCentral(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                double monto = SharedLocalDatabase.Num(body, "monto");
                if (monto <= 0) return ErrorResp("Monto inválido.");
                var tm = new Dictionary<string, object>();
                tm["id"] = "TES-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                tm["fecha"] = DateTime.Now.ToString("yyyy-MM-dd");
                tm["hora"] = DateTime.Now.ToString("HH:mm");
                tm["tipo"] = SharedLocalDatabase.Str(body, "tipo", "INGRESO").ToUpperInvariant();
                tm["categoria"] = SharedLocalDatabase.Str(body, "categoria", "General");
                tm["concepto"] = SharedLocalDatabase.Str(body, "concepto", "");
                tm["monto"] = monto;
                tm["responsable"] = SharedLocalDatabase.Str(body, "usuario", "Tesorería");
                SharedLocalDatabase.GetObjList(db, "tesoreriaMovimientos").Insert(0, tm);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                return r;
            });
        }

        private Dictionary<string, object> ApiGuardarEmpleado(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string nom = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                string ape = SharedLocalDatabase.Str(body, "apellido", "").Trim();
                if (string.IsNullOrEmpty(nom)) return ErrorResp("Nombre obligatorio.");
                var emps = SharedLocalDatabase.GetObjList(db, "empleados");
                string id = SharedLocalDatabase.Str(body, "id", "");
                var emp = !string.IsNullOrEmpty(id) ? FindById(emps, id) : null;
                if (emp == null)
                {
                    emp = new Dictionary<string, object>();
                    emp["id"] = "EMP-" + DateTime.Now.ToString("MMddHHmmss");
                    emps.Add(emp);
                }
                emp["nombre"] = nom;
                emp["apellido"] = ape;
                emp["dni"] = SharedLocalDatabase.Str(body, "dni", "");
                emp["puesto"] = SharedLocalDatabase.Str(body, "puesto", "Operador");
                emp["sucursalId"] = SharedLocalDatabase.Str(body, "sucursalId", "SUC-01");
                emp["sector"] = SharedLocalDatabase.Str(body, "sector", "General");
                emp["sueldoBase"] = SharedLocalDatabase.Num(body, "sueldoBase");
                emp["activo"] = true;

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["empleado"] = emp;
                return r;
            });
        }

        private Dictionary<string, object> ApiGuardarNovedadRrhh(Dictionary<string, object> body)
        {
            string empId = SharedLocalDatabase.Str(body, "empleadoId", "").Trim();
            if (string.IsNullOrEmpty(empId)) return ErrorResp("Debe seleccionar un empleado.");
            string tipo = SharedLocalDatabase.Str(body, "tipo", "descuento").Trim().ToLowerInvariant();
            double monto = SharedLocalDatabase.Num(body, "monto");
            if (monto <= 0) return ErrorResp("El monto debe ser mayor a cero.");
            string fecha = SharedLocalDatabase.Str(body, "fecha", DateTime.Now.ToString("yyyy-MM-dd")).Trim();
            if (string.IsNullOrEmpty(fecha)) fecha = DateTime.Now.ToString("yyyy-MM-dd");
            string desc = SharedLocalDatabase.Str(body, "descripcion", "Novedad RRHH").Trim();
            string cierreId = SharedLocalDatabase.Str(body, "cierreId", "").Trim();
            string actor = SharedLocalDatabase.Str(body, "usuario", "Administración").Trim();
            string signo = (tipo == "bono" || tipo == "hora_extra") ? "informativo" : "resta";
            string empNombreOut = "";
            bool cierreActualizado = false;

            var resp = _db.Mutate(db =>
            {
                empNombreOut = GetEmpleadoName(db, empId);
                var nov = new Dictionary<string, object>();
                nov["id"] = "NOV-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                nov["empleadoId"] = empId;
                nov["empleadoNombre"] = empNombreOut;
                nov["fecha"] = fecha;
                nov["hora"] = DateTime.Now.ToString("HH:mm");
                nov["periodo"] = fecha.Length >= 7 ? fecha.Substring(0, 7) : DateTime.Now.ToString("yyyy-MM");
                nov["tipo"] = tipo;
                nov["signo"] = signo;
                nov["cantidad"] = 1.0;
                nov["unidad"] = "u";
                nov["monto"] = monto;
                nov["descripcion"] = desc;
                nov["estado"] = "pendiente";
                SharedLocalDatabase.GetObjList(db, "rrhhNovedades").Insert(0, nov);

                if (!string.IsNullOrEmpty(cierreId))
                {
                    var cierre = FindById(SharedLocalDatabase.GetObjList(db, "cierresCaja"), cierreId);
                    if (cierre != null)
                    {
                        cierre["faltanteImputadoRrhh"] = true;
                        cierre["faltanteImputadoEmpleadoId"] = empId;
                        cierre["faltanteImputadoEmpleadoNombre"] = empNombreOut;
                        cierre["faltanteImputadoMonto"] = monto;
                        cierre["faltanteImputadoFecha"] = fecha;
                        cierreActualizado = true;
                    }
                    SharedLocalDatabase.AddAudit(db, actor, "FALTANTE_IMPUTADO_RRHH", "Control de Cajas / RRHH",
                        string.Format("Cierre {0} · Empleado: {1} · Monto: $ {2:N2} · {3}", cierreId, empNombreOut, monto, desc), null);
                }
                else
                {
                    SharedLocalDatabase.AddAudit(db, actor, "RRHH_NOVEDAD", "RRHH",
                        string.Format("Empleado: {0} · {1} · $ {2:N2} · {3}", empNombreOut, tipo, monto, desc), null);
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["empleadoNombre"] = empNombreOut;
                return r;
            });

            bool synced = false;
            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                synced = _cloudSync.ExecuteCloudActionImmediate("RRHH_NOVEDAD", new Dictionary<string, object>
                {
                    { "empleadoId", empId }, { "fecha", fecha }, { "tipo", tipo },
                    { "signo", signo }, { "cantidad", 1.0 }, { "unidad", "u" },
                    { "monto", monto }, { "descripcion", desc }
                });
                if (cierreActualizado)
                {
                    _cloudSync.PushPosStateAsync(false, true, true, false, false);
                }
            }
            resp["syncedToCloud"] = synced;
            return resp;
        }

        private Dictionary<string, object> ApiGuardarNovedadPos(Dictionary<string, object> body)
        {
            string empId = SharedLocalDatabase.Str(body, "empleadoId", "");
            string tipo = SharedLocalDatabase.Str(body, "tipo", "hora_extra").ToLowerInvariant();
            string fecha = SharedLocalDatabase.Str(body, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
            double monto = SharedLocalDatabase.Num(body, "monto");
            double cantidad = SharedLocalDatabase.Num(body, "cantidad");
            if (cantidad <= 0) cantidad = 1;
            string unidad = SharedLocalDatabase.Str(body, "unidad", tipo == "hora_extra" ? "hs" : "u");
            string desc = SharedLocalDatabase.Str(body, "descripcion", "Registro desde Caja").Trim();
            string sucNom = SharedLocalDatabase.Str(body, "sucursalNombre", "");
            string actor = SharedLocalDatabase.Str(body, "usuario", "Cajero");
            string signo = (tipo == "hora_extra" || tipo == "bono") ? "informativo" : "resta";

            var resp = _db.Mutate(db =>
            {
                string empNom = GetEmpleadoName(db, empId);
                var nov = new Dictionary<string, object>();
                nov["id"] = "NOV-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                nov["empleadoId"] = empId;
                nov["empleadoNombre"] = empNom;
                nov["fecha"] = fecha;
                nov["hora"] = DateTime.Now.ToString("HH:mm");
                nov["periodo"] = fecha.Length >= 7 ? fecha.Substring(0, 7) : DateTime.Now.ToString("yyyy-MM");
                nov["tipo"] = tipo;
                nov["signo"] = signo;
                nov["cantidad"] = cantidad;
                nov["unidad"] = unidad;
                nov["monto"] = monto;
                nov["descripcion"] = (string.IsNullOrEmpty(sucNom) ? "" : "[" + sucNom + "] ") + desc;
                nov["estado"] = "pendiente";
                SharedLocalDatabase.GetObjList(db, "rrhhNovedades").Insert(0, nov);
                SharedLocalDatabase.AddAudit(db, actor, "RRHH_NOVEDAD_POS", "RRHH / POS",
                    string.Format("{0} · {1} ({2}) · $ {3:N2} · {4}", empNom, tipo, signo, monto, desc), null);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["novedad"] = nov;
                return r;
            });

            if (_cloudSync != null && SharedLocalDatabase.Bool(resp, "ok", false))
            {
                _cloudSync.EnqueueOrExecuteCloudAction("RRHH_NOVEDAD", new Dictionary<string, object>
                {
                    { "empleadoId", empId }, { "fecha", fecha }, { "tipo", tipo },
                    { "signo", signo }, { "cantidad", cantidad }, { "unidad", unidad },
                    { "monto", monto }, { "descripcion", (string.IsNullOrEmpty(sucNom) ? "" : "[" + sucNom + "] ") + desc }
                });
            }
            return resp;
        }

        private Dictionary<string, object> ApiGuardarBancoHorasPos(Dictionary<string, object> body)
        {
            string empId = SharedLocalDatabase.Str(body, "empleadoId", "");
            string tipo = SharedLocalDatabase.Str(body, "tipo", "a_favor").ToLowerInvariant();
            if (tipo != "a_favor" && tipo != "a_deber") tipo = "a_favor";
            string fecha = SharedLocalDatabase.Str(body, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
            double horas = Math.Abs(SharedLocalDatabase.Num(body, "horas"));
            if (horas <= 0) return ErrorResp("Ingrese una cantidad de horas mayor a cero.");
            string motivo = SharedLocalDatabase.Str(body, "motivo", "Registro desde POS").Trim();
            string sucNom = SharedLocalDatabase.Str(body, "sucursalNombre", "");
            string actor = SharedLocalDatabase.Str(body, "usuario", "Cajero");

            _db.Mutate(db =>
            {
                string empNom = GetEmpleadoName(db, empId);
                SharedLocalDatabase.AddAudit(db, actor, "BANCO_HORAS_POS", "RRHH / POS",
                    string.Format("{0} · {1} {2:0.##} hs · {3}", empNom, tipo == "a_favor" ? "+" : "-", horas, motivo), null);
                return null;
            });

            if (_cloudSync != null)
            {
                _cloudSync.EnqueueOrExecuteCloudAction("RRHH_BANCO_HORAS", new Dictionary<string, object>
                {
                    { "empleadoId", empId }, { "fecha", fecha }, { "tipo", tipo },
                    { "horas", horas }, { "motivo", motivo }, { "origen", "pos" },
                    { "sucursalNombre", sucNom }, { "creadoPor", actor }
                });
            }
            var rOk = new Dictionary<string, object>();
            rOk["ok"] = true;
            return rOk;
        }

        // ==================== USUARIOS, LLAVEROS DE SUPERVISOR & ARCA ====================
        private Dictionary<string, object> ApiGuardarUsuario(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var users = SharedLocalDatabase.GetObjList(db, "usuarios");
                string id = SharedLocalDatabase.Str(body, "id", "");
                string nombre = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                string username = SharedLocalDatabase.Str(body, "username", "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(nombre) || string.IsNullOrEmpty(username))
                    return ErrorResp("Usuario y nombre completo son obligatorios.");

                var u = !string.IsNullOrEmpty(id) ? FindById(users, id) : null;
                bool isNew = (u == null);

                foreach (object eo in users)
                {
                    var ed = eo as Dictionary<string, object>;
                    if (ed == null || !SharedLocalDatabase.Bool(ed, "activo", true)) continue;
                    string eId = SharedLocalDatabase.Str(ed, "id", "");
                    string eUser = SharedLocalDatabase.Str(ed, "username", "").Trim().ToLowerInvariant();
                    if (!isNew && string.Equals(eId, id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (eUser == username)
                        return ErrorResp("Ya existe un operador activo con el usuario \"" + username + "\".");
                }

                string pin = SharedLocalDatabase.Str(body, "pin", "").Trim();
                if (isNew && (string.IsNullOrEmpty(pin) || pin.Length < 4))
                    return ErrorResp("El PIN es obligatorio (mínimo 4 caracteres) para usuarios nuevos.");
                if (!isNew && !string.IsNullOrEmpty(pin) && pin.Length < 4)
                    return ErrorResp("El PIN debe tener al menos 4 caracteres.");

                if (isNew)
                {
                    u = new Dictionary<string, object>();
                    u["id"] = "u-" + DateTime.Now.ToString("MMddHHmmss");
                    u["llaveroCodigo"] = "";
                    users.Add(u);
                }

                string rol = SharedLocalDatabase.Str(body, "rol", "CAJERO").ToUpperInvariant();
                u["username"] = username;
                u["nombre"] = nombre;
                u["rol"] = rol;
                if (!string.IsNullOrEmpty(pin)) u["pin"] = pin;

                u["cambiarPreciosSucursal"] = SharedLocalDatabase.Bool(body, "cambiarPreciosSucursal", rol != "CAJERO");
                u["sucursalAsignada"] = SharedLocalDatabase.Str(body, "sucursalAsignada", "");
                u["empleadoId"] = SharedLocalDatabase.Str(body, "empleadoId", "").Trim();
                u["activo"] = SharedLocalDatabase.Bool(body, "activo", true);

                SharedLocalDatabase.AddAudit(db, "Administrador", isNew ? "ALTA_USUARIO" : "EDICION_USUARIO", "Usuarios de Caja",
                    string.Format("{0} ({1}) · Cambio precios suc.: {2}", nombre, rol, u["cambiarPreciosSucursal"]), null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, false, true);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["usuario"] = CloneWithoutPin(u);
                return r;
            });
        }

        private Dictionary<string, object> ApiRegenerarLlavero(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                string id = SharedLocalDatabase.Str(body, "id", "");
                bool revocar = SharedLocalDatabase.Bool(body, "revocar", false);
                var u = FindById(SharedLocalDatabase.GetObjList(db, "usuarios"), id);
                if (u == null) return ErrorResp("Usuario no encontrado.");

                string nuevo = revocar ? "" : GenerateKeychainCode(SharedLocalDatabase.Str(u, "username", "SUP"));
                u["llaveroCodigo"] = nuevo;

                SharedLocalDatabase.AddAudit(db, "Administrador", revocar ? "REVOCACION_LLAVERO" : "NUEVO_LLAVERO_BARRAS", "Usuarios y Llaveros",
                    SharedLocalDatabase.Str(u, "nombre", "") + (revocar ? " (Llavero deshabilitado)" : " -> " + nuevo), null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(false, false, false, false, true);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["llaveroCodigo"] = nuevo;
                return r;
            });
        }

        private static string GenerateKeychainCode(string username)
        {
            string tag = (username ?? "SUP").ToUpperInvariant();
            if (tag.Length > 4) tag = tag.Substring(0, 4);
            Random rnd = new Random(Guid.NewGuid().GetHashCode());
            return string.Format("SUP-{0}-{1}", tag, rnd.Next(1000, 9999));
        }

        private Dictionary<string, object> ApiGuardarSucursal(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var sucs = SharedLocalDatabase.GetObjList(db, "sucursales");
                string id = SharedLocalDatabase.Str(body, "id", "").Trim().ToUpperInvariant();
                string nombre = SharedLocalDatabase.Str(body, "nombre", "").Trim();
                if (string.IsNullOrEmpty(nombre)) return ErrorResp("Nombre de sucursal obligatorio.");

                var s = !string.IsNullOrEmpty(id) ? FindById(sucs, id) : null;
                if (s == null)
                {
                    s = new Dictionary<string, object>();
                    s["id"] = string.IsNullOrEmpty(id) ? ("SUC-0" + (sucs.Count + 1)) : id;
                    sucs.Add(s);
                }
                s["nombre"] = nombre;
                s["direccion"] = SharedLocalDatabase.Str(body, "direccion", "");
                s["puntoVentaArca"] = SharedLocalDatabase.IntVal(body, "puntoVentaArca") > 0 ? SharedLocalDatabase.IntVal(body, "puntoVentaArca") : sucs.Count;
                s["esProduccion"] = SharedLocalDatabase.Bool(body, "esProduccion", false);
                s["activa"] = SharedLocalDatabase.Bool(body, "activa", true);

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["sucursal"] = s;
                return r;
            });
        }

        private Dictionary<string, object> ApiGuardarArca(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var arca = SharedLocalDatabase.GetDict(db, "arcaConfig");
                foreach (var kv in body)
                {
                    arca[kv.Key] = kv.Value;
                }

                // Sincronizar puntos de venta fiscales en el listado de sucursales
                if (arca.ContainsKey("puntosVentaPorSucursal") && arca["puntosVentaPorSucursal"] is Dictionary<string, object>)
                {
                    var pvs = (Dictionary<string, object>)arca["puntosVentaPorSucursal"];
                    foreach (object o in SharedLocalDatabase.GetObjList(db, "sucursales"))
                    {
                        var s = o as Dictionary<string, object>;
                        if (s == null) continue;
                        string sid = SharedLocalDatabase.Str(s, "id", "");
                        if (pvs.ContainsKey(sid))
                        {
                            s["puntoVentaArca"] = SharedLocalDatabase.IntVal(pvs, sid);
                        }
                    }
                }

                SharedLocalDatabase.AddAudit(db, "Administrador", "CONFIG_ARCA", "Facturación ARCA",
                    "Actualizada configuración ARCA (" + SharedLocalDatabase.Str(arca, "modo", "NO_CONFIGURADO") + " · CUIT " + SharedLocalDatabase.Str(arca, "cuit", "") + " · Habilitada: " + (SharedLocalDatabase.Bool(arca, "habilitadoFiscal", false) ? "Sí" : "No") + ")", null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(true, false, false, false, false);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["arcaConfig"] = arca;
                return r;
            });
        }

        private Dictionary<string, object> ApiGuardarRazonSocial(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var arca = SharedLocalDatabase.GetDict(db, "arcaConfig");
                var razones = SharedLocalDatabase.GetObjList(arca, "razonesSociales");
                string id = SharedLocalDatabase.Str(body, "id", "").Trim();
                string razonSocial = SharedLocalDatabase.Str(body, "razonSocial", "").Trim();
                if (string.IsNullOrEmpty(razonSocial))
                    return ErrorResp("El nombre de la Razón Social es obligatorio.");

                var asigList = SharedLocalDatabase.GetStrList(body, "sucursalesAsignadas");
                var cleanAsig = new List<object>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string s in asigList)
                {
                    string st = (s ?? "").Trim();
                    if (!string.IsNullOrEmpty(st) && seen.Add(st))
                        cleanAsig.Add(st);
                }

                // Validar exclusividad 1:N: una sucursal NO puede pertenecer a dos razones sociales
                foreach (object o in razones)
                {
                    var other = o as Dictionary<string, object>;
                    if (other == null) continue;
                    string oid = SharedLocalDatabase.Str(other, "id", "");
                    if (!string.IsNullOrEmpty(id) && string.Equals(oid, id, StringComparison.OrdinalIgnoreCase)) continue;
                    string otherNom = SharedLocalDatabase.Str(other, "razonSocial", "otra razón social");
                    var otherAsig = SharedLocalDatabase.GetStrList(other, "sucursalesAsignadas");
                    foreach (object ao in cleanAsig)
                    {
                        string sucId = Convert.ToString(ao);
                        foreach (string os in otherAsig)
                        {
                            if (string.Equals(os, sucId, StringComparison.OrdinalIgnoreCase))
                            {
                                string sNom = GetSucursalName(db, sucId);
                                return ErrorResp("La sucursal \"" + sNom + "\" ya está asignada a \"" + otherNom + "\". Una sucursal solo puede pertenecer a una razón social.");
                            }
                        }
                    }
                }

                Dictionary<string, object> target = !string.IsNullOrEmpty(id) ? FindById(razones, id) : null;
                bool isNew = (target == null);
                if (isNew)
                {
                    target = new Dictionary<string, object>();
                    target["id"] = "RS-" + Guid.NewGuid().ToString("N").Substring(0, 8).ToUpperInvariant();
                    razones.Add(target);
                }

                target["razonSocial"] = razonSocial;
                target["nombreFantasia"] = SharedLocalDatabase.Str(body, "nombreFantasia", razonSocial).Trim();
                target["cuit"] = SharedLocalDatabase.Str(body, "cuit", "").Trim();
                target["condicionIva"] = SharedLocalDatabase.Str(body, "condicionIva", "IVA Responsable Inscripto").Trim();
                target["ingresosBrutos"] = SharedLocalDatabase.Str(body, "ingresosBrutos", "").Trim();
                target["inicioActividades"] = SharedLocalDatabase.Str(body, "inicioActividades", "").Trim();
                target["domicilioFiscal"] = SharedLocalDatabase.Str(body, "domicilioFiscal", "").Trim();
                target["modo"] = SharedLocalDatabase.Str(body, "modo", "NO_CONFIGURADO").Trim().ToUpperInvariant();
                target["habilitadoFiscal"] = SharedLocalDatabase.Bool(body, "habilitadoFiscal", false);
                // Procesar carga de certificado digital (.crt + .key PEM o .pfx/.p12) cifrado en nube y caché local
                string rsIdFinal = SharedLocalDatabase.Str(target, "id", "");
                string certPemIn = SharedLocalDatabase.Str(body, "certPemContent", "").Trim();
                string keyPemIn = SharedLocalDatabase.Str(body, "keyPemContent", "").Trim();
                string pfxB64In = SharedLocalDatabase.Str(body, "pfxBase64Content", "").Trim();
                string pfxPassIn = SharedLocalDatabase.Str(body, "pfxPassword", "");

                if (!string.IsNullOrEmpty(pfxB64In))
                {
                    try
                    {
                        byte[] pfxBytes = Convert.FromBase64String(pfxB64In);
                        using (var testCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(pfxBytes, pfxPassIn, System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable | System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet))
                        {
                            if (!testCert.HasPrivateKey) return ErrorResp("El archivo .pfx no contiene una clave privada válida.");
                            var bundle = new ArcaWsClient.ArcaCertBundleItem
                            {
                                razonSocialId = rsIdFinal,
                                tipo = "PFX",
                                certFileName = SharedLocalDatabase.Str(body, "pfxFileName", "certificado.pfx"),
                                pfxBase64 = pfxB64In,
                                pfxPassword = pfxPassIn,
                                subject = testCert.Subject,
                                notBefore = testCert.NotBefore.ToString("dd/MM/yyyy"),
                                notAfter = testCert.NotAfter.ToString("dd/MM/yyyy"),
                                thumbprint = testCert.Thumbprint,
                                updatedAt = DateTime.UtcNow.ToString("o")
                            };
                            ArcaWsClient.SaveLocalCertBundle(_db.AppDataDir, bundle);
                            target["certificadoRuta"] = bundle.certFileName;
                            target["clavePrivadaRuta"] = "(incluida en PFX)";
                            target["certificadoCargado"] = true;
                            target["clavePrivadaCargada"] = true;
                            target["certificadoVencimiento"] = bundle.notAfter;
                            target["certificadoTitular"] = bundle.subject;
                        }
                    }
                    catch (Exception exCert)
                    {
                        return ErrorResp("Certificado .pfx inválido o contraseña incorrecta: " + exCert.Message);
                    }
                }
                else if (!string.IsNullOrEmpty(certPemIn) || !string.IsNullOrEmpty(keyPemIn))
                {
                    if (string.IsNullOrEmpty(certPemIn) || string.IsNullOrEmpty(keyPemIn))
                        return ErrorResp("Debe cargar ambos archivos: el certificado (.crt/.pem) y su clave privada (.key/.pem).");
                    try
                    {
                        using (var testCert = ArcaWsClient.BuildCertFromPemStrings(certPemIn, keyPemIn))
                        {
                            var bundle = new ArcaWsClient.ArcaCertBundleItem
                            {
                                razonSocialId = rsIdFinal,
                                tipo = "PEM",
                                certFileName = SharedLocalDatabase.Str(body, "certFileName", "certificado.crt"),
                                keyFileName = SharedLocalDatabase.Str(body, "keyFileName", "privada.key"),
                                certPem = certPemIn,
                                keyPem = keyPemIn,
                                subject = testCert.Subject,
                                notBefore = testCert.NotBefore.ToString("dd/MM/yyyy"),
                                notAfter = testCert.NotAfter.ToString("dd/MM/yyyy"),
                                thumbprint = testCert.Thumbprint,
                                updatedAt = DateTime.UtcNow.ToString("o")
                            };
                            ArcaWsClient.SaveLocalCertBundle(_db.AppDataDir, bundle);
                            target["certificadoRuta"] = bundle.certFileName;
                            target["clavePrivadaRuta"] = bundle.keyFileName;
                            target["certificadoCargado"] = true;
                            target["clavePrivadaCargada"] = true;
                            target["certificadoVencimiento"] = bundle.notAfter;
                            target["certificadoTitular"] = bundle.subject;
                        }
                    }
                    catch (Exception exPem)
                    {
                        return ErrorResp("Error validando certificado/clave privada: " + exPem.Message);
                    }
                }
                else
                {
                    string certRuta = SharedLocalDatabase.Str(body, "certificadoRuta", SharedLocalDatabase.Str(target, "certificadoRuta", "")).Trim();
                    string claveRuta = SharedLocalDatabase.Str(body, "clavePrivadaRuta", SharedLocalDatabase.Str(target, "clavePrivadaRuta", "")).Trim();
                    bool hasVault = ArcaWsClient.HasUsableCertificate(_db.AppDataDir, target);
                    target["certificadoRuta"] = certRuta;
                    target["certificadoCargado"] = hasVault || SharedLocalDatabase.Bool(body, "certificadoCargado", false) || !string.IsNullOrEmpty(certRuta);
                    target["clavePrivadaRuta"] = claveRuta;
                    target["clavePrivadaCargada"] = hasVault || SharedLocalDatabase.Bool(body, "clavePrivadaCargada", false) || !string.IsNullOrEmpty(claveRuta);
                }

                target["simularSinConexion"] = SharedLocalDatabase.Bool(body, "simularSinConexion", false);
                target["sucursalesAsignadas"] = cleanAsig;

                var pvsIn = body.ContainsKey("puntosVentaPorSucursal") && body["puntosVentaPorSucursal"] is Dictionary<string, object>
                    ? (Dictionary<string, object>)body["puntosVentaPorSucursal"]
                    : new Dictionary<string, object>();
                var cleanPvs = new Dictionary<string, object>();
                foreach (object ao in cleanAsig)
                {
                    string sid = Convert.ToString(ao);
                    var pvList = pvsIn.ContainsKey(sid) ? SharedLocalDatabase.ParsePvList(pvsIn[sid]) : new List<int>();
                    if (pvList.Count > 1)
                    {
                        var arr = new List<object>();
                        foreach (int pvN in pvList) arr.Add(pvN);
                        cleanPvs[sid] = arr;
                    }
                    else
                    {
                        cleanPvs[sid] = pvList.Count == 1 ? pvList[0] : 0;
                    }
                }
                target["puntosVentaPorSucursal"] = cleanPvs;

                SyncArcaRazonesIntoSucursales(db, arca);

                SharedLocalDatabase.AddAudit(db, "Administrador", isNew ? "ALTA_RAZON_SOCIAL" : "EDICION_RAZON_SOCIAL", "Facturación ARCA",
                    "Razón social \"" + razonSocial + "\" (CUIT " + SharedLocalDatabase.Str(target, "cuit", "") + ") con " + cleanAsig.Count + " sucursal(es) asignada(s)", null);

                if (_cloudSync != null) _cloudSync.PushPosStateAsync(true, false, false, false, false);
                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["razonSocial"] = target;
                r["arcaConfig"] = arca;
                return r;
            });
        }

        private Dictionary<string, object> ApiEliminarRazonSocial(Dictionary<string, object> body)
        {
            return _db.Mutate(db =>
            {
                var arca = SharedLocalDatabase.GetDict(db, "arcaConfig");
                var razones = SharedLocalDatabase.GetObjList(arca, "razonesSociales");
                string id = SharedLocalDatabase.Str(body, "id", "").Trim();
                int idx = -1;
                string nom = "";
                for (int i = 0; i < razones.Count; i++)
                {
                    var d = razones[i] as Dictionary<string, object>;
                    if (d != null && string.Equals(SharedLocalDatabase.Str(d, "id", ""), id, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        nom = SharedLocalDatabase.Str(d, "razonSocial", id);
                        break;
                    }
                }
                if (idx < 0) return ErrorResp("Razón social no encontrada.");
                razones.RemoveAt(idx);
                SyncArcaRazonesIntoSucursales(db, arca);

                SharedLocalDatabase.AddAudit(db, "Administrador", "BAJA_RAZON_SOCIAL", "Facturación ARCA", "Eliminada razón social \"" + nom + "\"", null);
                if (_cloudSync != null)
                {
                    _cloudSync.PushPosStateAsync(true, false, false, false, false);
                    _cloudSync.EnqueueOrExecuteCloudAction("RAZON_SOCIAL_ELIMINAR", new Dictionary<string, object> { { "id", id } });
                }

                var r = new Dictionary<string, object>();
                r["ok"] = true;
                r["arcaConfig"] = arca;
                return r;
            });
        }

        private static void SyncArcaRazonesIntoSucursales(Dictionary<string, object> db, Dictionary<string, object> arca)
        {
            var razones = SharedLocalDatabase.GetObjList(arca, "razonesSociales");
            var globalPvs = SharedLocalDatabase.GetDict(arca, "puntosVentaPorSucursal");
            var sucToRs = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (object o in razones)
            {
                var rs = o as Dictionary<string, object>;
                if (rs == null) continue;
                var asig = SharedLocalDatabase.GetStrList(rs, "sucursalesAsignadas");
                var pvsRs = SharedLocalDatabase.GetDict(rs, "puntosVentaPorSucursal");
                foreach (string sid in asig)
                {
                    sucToRs[sid] = rs;
                    if (pvsRs.ContainsKey(sid))
                        globalPvs[sid] = pvsRs[sid];
                }
            }
            arca["puntosVentaPorSucursal"] = globalPvs;

            foreach (object o in SharedLocalDatabase.GetObjList(db, "sucursales"))
            {
                var s = o as Dictionary<string, object>;
                if (s == null) continue;
                string sid = SharedLocalDatabase.Str(s, "id", "");
                if (sucToRs.ContainsKey(sid))
                {
                    var rs = sucToRs[sid];
                    var pvsRs = SharedLocalDatabase.GetDict(rs, "puntosVentaPorSucursal");
                    var pvList = pvsRs.ContainsKey(sid) ? SharedLocalDatabase.ParsePvList(pvsRs[sid]) : new List<int>();
                    var pvArr = new List<object>();
                    foreach (int pvn in pvList) pvArr.Add(pvn);
                    s["razonSocialId"] = SharedLocalDatabase.Str(rs, "id", "");
                    s["razonSocialNombre"] = SharedLocalDatabase.Str(rs, "razonSocial", "");
                    s["puntoVentaArca"] = pvList.Count > 0 ? pvList[0] : 0;
                    s["puntosVentaArca"] = pvArr;
                }
                else if (razones.Count > 0)
                {
                    s["razonSocialId"] = "";
                    s["razonSocialNombre"] = "";
                    s["puntoVentaArca"] = 0;
                    s["puntosVentaArca"] = new List<object>();
                }
            }
        }

        // ==================== IMPRESIÓN EN COMANDERA ====================
        private Dictionary<string, object> ApiPrintTicket(Dictionary<string, object> body)
        {
            var pc = _db.GetPcSettings();
            string format = SharedLocalDatabase.Str(body, "format", "THERMAL").ToUpperInvariant();
            string printerName = (format == "A4")
                ? SharedLocalDatabase.Str(pc, "printerA4Name", "VISTA_PREVIA_A4")
                : SharedLocalDatabase.Str(pc, "printerName", "SIMULADOR_VIRTUAL");
            string paperFmt = SharedLocalDatabase.Str(pc, "paperFormat", "80MM");
            bool cut = (format != "A4") && SharedLocalDatabase.Bool(pc, "escPosCut", true);
            bool drawer = (format != "A4") && SharedLocalDatabase.Bool(pc, "openCashDrawer", false) && SharedLocalDatabase.Bool(body, "allowDrawer", false);

            var printRes = ThermalPrinterEngine.PrintTicket(body, printerName, paperFmt, cut, drawer);

            _db.Mutate(db =>
            {
                var imps = SharedLocalDatabase.GetObjList(db, "impresiones");
                var entry = new Dictionary<string, object>();
                entry["id"] = "IMP-" + DateTime.Now.ToString("HHmmssfff");
                entry["fechaHora"] = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
                entry["printerName"] = printRes["printerName"];
                entry["simulated"] = printRes["simulated"];
                entry["ticket"] = body;
                imps.Insert(0, entry);
                if (imps.Count > 60) imps.RemoveRange(60, imps.Count - 60);
                return null;
            });

            return printRes;
        }

        // ==================== LOOKUP HELPERS ====================
        private static Dictionary<string, object> FindById(List<object> list, string id)
        {
            if (list == null || string.IsNullOrEmpty(id)) return null;
            foreach (object o in list)
            {
                var d = o as Dictionary<string, object>;
                if (d != null && string.Equals(SharedLocalDatabase.Str(d, "id", ""), id, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            return null;
        }

        private static string GetSucursalName(Dictionary<string, object> db, string sucId)
        {
            var s = FindById(SharedLocalDatabase.GetObjList(db, "sucursales"), sucId);
            return s != null ? SharedLocalDatabase.Str(s, "nombre", sucId) : sucId;
        }

        private static int GetSucursalPv(Dictionary<string, object> db, string sucId)
        {
            var s = FindById(SharedLocalDatabase.GetObjList(db, "sucursales"), sucId);
            int pv = s != null ? SharedLocalDatabase.IntVal(s, "puntoVentaArca") : 1;
            return pv > 0 ? pv : 1;
        }

        private static string GetEmpleadoName(Dictionary<string, object> db, string empId)
        {
            var e = FindById(SharedLocalDatabase.GetObjList(db, "empleados"), empId);
            if (e == null) return empId;
            return (SharedLocalDatabase.Str(e, "nombre", "") + " " + SharedLocalDatabase.Str(e, "apellido", "")).Trim();
        }
    }
}
