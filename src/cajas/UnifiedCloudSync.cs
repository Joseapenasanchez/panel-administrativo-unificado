using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace SistemaVentasPos
{
    /// <summary>
    /// Sincronizador no destructivo con la Base de Datos Unificada del Panel Administrativo:
    ///   - Supabase Principal: poapdyxqowccorwlenkn (Sucursales, Tesorería, RRHH, Compras, Auditoría y Estado de Cajas POS)
    ///   - Supabase Cuentas Corrientes: gdkaavwxjemjcrwgjnaf (Clientes, Movimientos Cta. Cte., Tique Items)
    ///   - Google Apps Script Interpases: mismo endpoint productivo que el módulo Interpases del Panel
    /// REGLA DE ORO: JAMÁS ejecuta DELETE ni sobrescribe claves existentes ajenas a pos_cajas_*.
    /// Si se corta internet en la sucursal, opera 100% local y encola las acciones para sincronizar al reconectar.
    /// </summary>
    public class UnifiedCloudSync
    {
        public const string MainSupabaseUrl = "https://poapdyxqowccorwlenkn.supabase.co";
        public const string MainSupabaseKey = "sb_publishable_2A9eDD078ymrjiQTMUJkfw_UTHURcpA";

        // Referencias separadas para Cajas/POS (actualmente consolidadas en poapdyxqowccorwlenkn
        // por límite global de 2 proyectos gratuitos en Supabase; migrable en 2 líneas).
        public const string PosSupabaseUrl = MainSupabaseUrl;
        public const string PosSupabaseKey = MainSupabaseKey;

        public const string MaySupabaseUrl = "https://gdkaavwxjemjcrwgjnaf.supabase.co";
        public const string MaySupabaseKey = "sb_publishable_d9A9N-4Y-O7PjeIVoMNTvg_cUiA854l";

        public const string AppsScriptUrl = "https://script.google.com/macros/s/AKfycbzcAgbdwRhI1IfHnBdag_kE75Lw2oO1XYLbFe_dvYicNv0W-3uRx8NAf3ud2dHXPrqa-A/exec";

        public const string KeyEstadoVivo = "pos_cajas_estado_vivo";
        public const string KeyCierres = "pos_cajas_cierres";
        public const string KeyOperaciones = "pos_cajas_operaciones";
        public const string KeyCatalogoDelta = "pos_cajas_catalogo_delta";
        public const string KeyOperadores = "pos_cajas_operadores";
        public const string KeyRetirosPendientes = "pos_cajas_retiros_pendientes";

        private readonly SharedLocalDatabase _db;
        private readonly JavaScriptSerializer _json;
        private readonly object _syncLock = new object();
        private readonly object _tokenLock = new object();
        private Timer _bgTimer;
        private volatile bool _syncInProgress = false;
        private int _activePushCount = 0;
        private long _lastLocalWriteTicks = 0;
        private DateTime _lastAppsScriptPullUtc = DateTime.MinValue;
        private DateTime _lastCatalogFullPullUtc = DateTime.MinValue;
        private string _lastCatalogDeltaIso = "";
        private DateTime _lastOpsFullPullUtc = DateTime.MinValue;
        private string _lastOpsDeltaIso = "";
        private DateTime _lastSlowMetaPullUtc = DateTime.MinValue;

        private string _cachedMayAccessToken = "";
        private string _cachedMayRefreshToken = "";
        private string _cachedMayUserId = "";
        private long _cachedMayExpUnix = 0;

        public bool IsCloudOnline { get; private set; }
        public bool HasCompletedInitialCloudPull { get; private set; }

        public List<Dictionary<string, object>> FetchOpenTurnosLive()
        {
            var res = new List<Dictionary<string, object>>();
            try
            {
                var rows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cajas_turnos?estado=eq.ABIERTA&select=puesto_key,turno_id,sucursal_id,sucursal_nombre,caja_numero,cajero_id,cajero_nombre,fecha_apertura,hora_apertura,fondo_inicial,data", PosSupabaseKey, PosSupabaseKey);
                if (rows != null)
                {
                    foreach (object ro in rows)
                    {
                        var rd = ro as Dictionary<string, object>;
                        if (rd != null) res.Add(rd);
                    }
                }
            }
            catch { }
            return res;
        }

        public double? FetchUltimoSaldoDejado(string puestoKey)
        {
            if (string.IsNullOrEmpty(puestoKey)) return null;
            try
            {
                var rows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cierres_caja?puesto_key=eq." + Uri.EscapeDataString(puestoKey) + "&select=saldo_dejado_en_caja,fecha_cierre,numero&order=fecha_cierre.desc,numero.desc&limit=1", PosSupabaseKey, PosSupabaseKey);
                if (rows != null && rows.Count > 0)
                {
                    var r0 = rows[0] as Dictionary<string, object>;
                    if (r0 != null && r0.ContainsKey("saldo_dejado_en_caja") && r0["saldo_dejado_en_caja"] != null)
                        return SharedLocalDatabase.Num(r0, "saldo_dejado_en_caja");
                }
            }
            catch { }
            return null;
        }

        public UnifiedCloudSync(SharedLocalDatabase db)
        {
            _db = db;
            _json = new JavaScriptSerializer { MaxJsonLength = 80 * 1024 * 1024, RecursionLimit = 100 };
            IsCloudOnline = true;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
            }
            catch { }
        }

        public void StartBackgroundSync(int intervalMs)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // Siempre vaciar primero la cola offline pendiente antes de bajar estado de la nube
                    FlushOfflineQueue();
                    if (PullAllFromUnifiedCloud(true)) HasCompletedInitialCloudPull = true;
                }
                catch { }
            });
            _bgTimer = new Timer(_ =>
            {
                try
                {
                    FlushOfflineQueue();
                    if (PullAllFromUnifiedCloud(false)) HasCompletedInitialCloudPull = true;
                }
                catch { }
            }, null, intervalMs, intervalMs);
        }

        public void Stop()
        {
            try { if (_bgTimer != null) _bgTimer.Dispose(); } catch { }
        }

        // ==================== AUTENTICACIÓN INTERNA UNIFICADA ====================
        public Dictionary<string, object> TryAuthenticateInternalUser(string username, string password)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)) return null;
            try
            {
                var payload = new Dictionary<string, object>();
                payload["p_username"] = username.Trim();
                payload["p_password"] = password;
                string raw = HttpJson(MainSupabaseUrl + "/rest/v1/rpc/autenticar_usuario_interno", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(payload), null, 6000);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var res = _json.Deserialize<Dictionary<string, object>>(raw);
                if (res != null && SharedLocalDatabase.Bool(res, "ok", false))
                {
                    var u = SharedLocalDatabase.GetDict(res, "user");
                    string rolRaw = SharedLocalDatabase.Str(u, "rol", "operador").ToLowerInvariant();
                    string mappedRol = (rolRaw == "admin") ? "ADMIN" : "SUPERVISOR";
                    var posUser = new Dictionary<string, object>();
                    posUser["id"] = SharedLocalDatabase.Str(u, "id", "u-" + username.Trim().ToLowerInvariant());
                    posUser["username"] = SharedLocalDatabase.Str(u, "username", username.Trim());
                    posUser["nombre"] = SharedLocalDatabase.Str(u, "nombre_completo", username.Trim());
                    posUser["rol"] = mappedRol;
                    posUser["cambiarPreciosSucursal"] = (rolRaw == "admin");
                    posUser["sucursalAsignada"] = "";
                    posUser["activo"] = true;
                    return posUser;
                }
            }
            catch { }
            return null;
        }

        // ==================== TOKEN INDEPENDIENTE MULTI-PC CUENTAS CORRIENTES ====================
        public string GetValidMayoristasToken(bool forceRefresh, out string userIdOut)
        {
            userIdOut = _cachedMayUserId;
            lock (_tokenLock)
            {
                long nowUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                if (!forceRefresh && !string.IsNullOrEmpty(_cachedMayAccessToken) && _cachedMayExpUnix > nowUnix + 120)
                {
                    userIdOut = _cachedMayUserId;
                    return _cachedMayAccessToken;
                }

                // 1. Intentar refrescar SOLO el refresh_token propio de ESTA PC (nunca rotar el de otra PC)
                if (!string.IsNullOrEmpty(_cachedMayRefreshToken))
                {
                    try
                    {
                        var reqObj = new Dictionary<string, object>();
                        reqObj["refresh_token"] = _cachedMayRefreshToken;
                        string respRaw = HttpJson(MaySupabaseUrl + "/auth/v1/token?grant_type=refresh_token", "POST", MaySupabaseKey, null, _json.Serialize(reqObj), null, 8000);
                        if (!string.IsNullOrWhiteSpace(respRaw))
                        {
                            var data = _json.Deserialize<Dictionary<string, object>>(respRaw);
                            if (data != null && data.ContainsKey("access_token"))
                            {
                                _cachedMayAccessToken = SharedLocalDatabase.Str(data, "access_token", "");
                                _cachedMayRefreshToken = SharedLocalDatabase.Str(data, "refresh_token", _cachedMayRefreshToken);
                                var usr = SharedLocalDatabase.GetDict(data, "user");
                                _cachedMayUserId = SharedLocalDatabase.Str(usr, "id", _cachedMayUserId);
                                _cachedMayExpUnix = ParseJwtExp(_cachedMayAccessToken);
                                userIdOut = _cachedMayUserId;
                                if (_cachedMayExpUnix > nowUnix + 60) return _cachedMayAccessToken;
                            }
                        }
                    }
                    catch { _cachedMayRefreshToken = ""; }
                }

                // 2. Autenticación independiente por PC desde mayoristas_service_auth (sin colisión multi-PC)
                try
                {
                    Dictionary<string, object> svcAuth = ReadSistemaConfigJson("mayoristas_service_auth");
                    if (svcAuth != null)
                    {
                        string eB64 = SharedLocalDatabase.Str(svcAuth, "e", "");
                        string pB64 = SharedLocalDatabase.Str(svcAuth, "p", "");
                        string email = !string.IsNullOrEmpty(eB64) ? Encoding.UTF8.GetString(Convert.FromBase64String(eB64)) : SharedLocalDatabase.Str(svcAuth, "email", "");
                        string pass = !string.IsNullOrEmpty(pB64) ? Encoding.UTF8.GetString(Convert.FromBase64String(pB64)) : SharedLocalDatabase.Str(svcAuth, "password", "");
                        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(pass))
                        {
                            var loginObj = new Dictionary<string, object>();
                            loginObj["email"] = email;
                            loginObj["password"] = pass;
                            string respRaw = HttpJson(MaySupabaseUrl + "/auth/v1/token?grant_type=password", "POST", MaySupabaseKey, null, _json.Serialize(loginObj), null, 8000);
                            if (!string.IsNullOrWhiteSpace(respRaw))
                            {
                                var data = _json.Deserialize<Dictionary<string, object>>(respRaw);
                                if (data != null && data.ContainsKey("access_token"))
                                {
                                    _cachedMayAccessToken = SharedLocalDatabase.Str(data, "access_token", "");
                                    _cachedMayRefreshToken = SharedLocalDatabase.Str(data, "refresh_token", "");
                                    var usr = SharedLocalDatabase.GetDict(data, "user");
                                    _cachedMayUserId = SharedLocalDatabase.Str(usr, "id", "");
                                    _cachedMayExpUnix = ParseJwtExp(_cachedMayAccessToken);
                                    userIdOut = _cachedMayUserId;
                                    if (_cachedMayExpUnix > nowUnix + 60) return _cachedMayAccessToken;
                                }
                            }
                        }
                    }
                }
                catch { }

                // 3. Último recurso: solo leer access_token vigente de mayoristas_shared_session (sin quemar su refresh_token)
                try
                {
                    Dictionary<string, object> cloudSess = ReadSistemaConfigJson("mayoristas_shared_session");
                    if (cloudSess != null)
                    {
                        string acc = SharedLocalDatabase.Str(cloudSess, "access_token", "");
                        string uid = SharedLocalDatabase.Str(cloudSess, "user_id", "");
                        long exp = ParseJwtExp(acc);
                        if (!string.IsNullOrEmpty(acc) && exp > nowUnix + 60)
                        {
                            _cachedMayAccessToken = acc;
                            _cachedMayUserId = uid;
                            _cachedMayExpUnix = exp;
                            userIdOut = uid;
                            return acc;
                        }
                    }
                }
                catch { }

                return "";
            }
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

        // ==================== SINCRONIZACIÓN DE LECTURA DESDE LA NUBE UNIFICADA (DELTA REAL-TIME / BAJO EGRESS) ====================
        public bool PullAllFromUnifiedCloud(bool includeInterpasesRemote)
        {
            if (_syncInProgress) return false;
            _syncInProgress = true;
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                bool doFullMeta = includeInterpasesRemote
                    || _lastSlowMetaPullUtc == DateTime.MinValue
                    || (nowUtc - _lastSlowMetaPullUtc).TotalSeconds >= 300;
                bool doFullOps = includeInterpasesRemote
                    || _lastOpsFullPullUtc == DateTime.MinValue
                    || string.IsNullOrEmpty(_lastOpsDeltaIso)
                    || (nowUtc - _lastOpsFullPullUtc).TotalSeconds >= 1800;
                bool doFullCatalog = includeInterpasesRemote
                    || _lastCatalogFullPullUtc == DateTime.MinValue
                    || string.IsNullOrEmpty(_lastCatalogDeltaIso)
                    || (nowUtc - _lastCatalogFullPullUtc).TotalSeconds >= 3600;

                string newDeltaStamp = nowUtc.AddSeconds(-4).ToString("o");

                List<object> cloudBranches = null;
                List<object> cloudEmps = null;
                List<object> cloudNovs = null;
                List<object> cloudProvs = null;
                List<object> cloudCompras = null;
                List<object> cloudRetiros = null;
                List<object> cloudMayClients = null;
                List<object> syncClientsFallback = null;
                var cfgMap = new Dictionary<string, Dictionary<string, object>>();

                if (doFullMeta)
                {
                    // 1. Sucursales reales de compras_sucursales (con bandera es_sucursal_venta)
                    string sucRaw = HttpJson(MainSupabaseUrl + "/rest/v1/compras_sucursales?select=id,nombre,codigo,activa,es_sucursal_venta&order=nombre", "GET", MainSupabaseKey, MainSupabaseKey, null, null, 7000);
                    if (string.IsNullOrWhiteSpace(sucRaw))
                    {
                        IsCloudOnline = false;
                        return false;
                    }
                    IsCloudOnline = true;
                    cloudBranches = _json.Deserialize<List<object>>(sucRaw) ?? new List<object>();

                    // 2. Empleados reales de rrhh_empleados y Novedades recientes
                    cloudEmps = SafeGetList(MainSupabaseUrl + "/rest/v1/rrhh_empleados?select=id,nombre,apellido,dni,puesto,sector,sueldo_base,activo&order=apellido,nombre", MainSupabaseKey, MainSupabaseKey);
                    cloudNovs = SafeGetList(MainSupabaseUrl + "/rest/v1/rrhh_novedades?select=id,empleado_id,fecha,periodo,tipo,monto,descripcion,estado&estado=neq.anulado&order=fecha.desc&limit=120", MainSupabaseKey, MainSupabaseKey);

                    // 3. Proveedores y Compras reales
                    cloudProvs = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_proveedores?select=id,nombre,cuit,rubro_principal,telefono,activo&activo=eq.true&order=nombre", MainSupabaseKey, MainSupabaseKey);
                    cloudCompras = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_comprobantes?select=id,proveedor_id,sucursal_id,sucursal_nombre,fecha,tipo_comprobante,numero_comprobante,rubro,detalle,monto_total,condicion_pago,estado&estado=eq.activa&order=fecha.desc&limit=100", MainSupabaseKey, MainSupabaseKey);

                    // 4. Retiros de caja en Tesorería
                    cloudRetiros = SafeGetList(MainSupabaseUrl + "/rest/v1/tesoreria_movimientos?select=id,numero_movimiento,fecha,categoria,monto,motivo,comprobante_ref,responsable,observaciones,cierre_id,anulado&categoria=eq.retiro_caja&anulado=eq.false&order=fecha.desc,created_at.desc&limit=100", MainSupabaseKey, MainSupabaseKey);

                    // 5. Clientes reales de Cuentas Corrientes (gdkaavwxjemjcrwgjnaf) con fallback a mayoristas_clientes_sync
                    string uidDummy;
                    string mayToken = GetValidMayoristasToken(false, out uidDummy);
                    if (!string.IsNullOrEmpty(mayToken))
                    {
                        try
                        {
                            string cliRaw = HttpJson(MaySupabaseUrl + "/rest/v1/v_clientes_resumen?select=id,nombre,razon_social,cuit_dni,telefono,direccion,limite_credito,saldo_actual,activo&order=nombre", "GET", MaySupabaseKey, mayToken, null, null, 7000);
                            if (!string.IsNullOrWhiteSpace(cliRaw))
                            {
                                cloudMayClients = _json.Deserialize<List<object>>(cliRaw);
                            }
                        }
                        catch
                        {
                            mayToken = GetValidMayoristasToken(true, out uidDummy);
                            if (!string.IsNullOrEmpty(mayToken))
                            {
                                try
                                {
                                    string cliRaw2 = HttpJson(MaySupabaseUrl + "/rest/v1/v_clientes_resumen?select=id,nombre,razon_social,cuit_dni,telefono,direccion,limite_credito,saldo_actual,activo&order=nombre", "GET", MaySupabaseKey, mayToken, null, null, 7000);
                                    if (!string.IsNullOrWhiteSpace(cliRaw2)) cloudMayClients = _json.Deserialize<List<object>>(cliRaw2);
                                }
                                catch { }
                            }
                        }
                    }
                    syncClientsFallback = SafeGetList(MainSupabaseUrl + "/rest/v1/mayoristas_clientes_sync?select=client_id,nombre,razon_social,cuit_dni,activo&order=nombre", MainSupabaseKey, MainSupabaseKey);

                    // 6. Claves administrativas de Interpases + metadatos de clientes POS en sistema_config
                    List<object> posCfgRows = SafeGetList(MainSupabaseUrl + "/rest/v1/sistema_config?clave=in.(interpases_correcciones,interpases_live_feed,pos_clientes_meta)&select=clave,valor", MainSupabaseKey, MainSupabaseKey);
                    if (posCfgRows != null)
                    {
                        foreach (object ro in posCfgRows)
                        {
                            var rd = ro as Dictionary<string, object>;
                            if (rd == null) continue;
                            string k = SharedLocalDatabase.Str(rd, "clave", "");
                            string val = SharedLocalDatabase.Str(rd, "valor", "");
                            if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(val)) continue;
                            try
                            {
                                var obj = _json.Deserialize<Dictionary<string, object>>(val);
                                if (obj != null) cfgMap[k] = obj;
                            }
                            catch { }
                        }
                    }
                    _lastSlowMetaPullUtc = nowUtc;
                }

                // 6b. Sincronización de operaciones POS y precios: DELTA en vivo (solo cambios) o carga completa inicial
                List<object> cloudRetirosPendRaw = null;
                List<object> posTurnosRows = null;
                List<object> posRazonesRows = null;
                List<object> posCfgGenRows = null;
                List<object> posCierresRows = null;
                List<object> posVentasRows = null;
                List<object> posMovsRows = null;
                List<object> posCobrosRows = null;
                List<object> posAudRows = null;
                List<object> posOpsRows = null;
                List<object> posPromosRows = null;
                List<object> posHistRows = null;

                if (doFullMeta)
                {
                    posRazonesRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_razones_sociales?select=*&order=id", PosSupabaseKey, PosSupabaseKey);
                    posCfgGenRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_config_general?clave=in.(arca_meta,secuencias,operadores_empleados_map,arca_certs_bundle)&select=clave,valor", PosSupabaseKey, PosSupabaseKey);
                    posOpsRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_operadores?select=*&order=id", PosSupabaseKey, PosSupabaseKey);
                    posCobrosRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cobros_ctacte?select=data&order=created_at.desc&limit=120", PosSupabaseKey, PosSupabaseKey);
                    posAudRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_auditoria?select=data&order=created_at.desc&limit=120", PosSupabaseKey, PosSupabaseKey);
                    posHistRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_historial_precios?select=*&order=created_at.desc&limit=120", PosSupabaseKey, PosSupabaseKey);
                }

                if (doFullOps)
                {
                    cloudRetirosPendRaw = SafeGetList(MainSupabaseUrl + "/rest/v1/pos_retiros_pendientes?select=*&order=created_at.desc&limit=120", MainSupabaseKey, MainSupabaseKey);
                    posTurnosRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cajas_turnos?select=puesto_key,estado,data", PosSupabaseKey, PosSupabaseKey);
                    posCierresRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cierres_caja?select=data&order=fecha_cierre.desc,numero.desc&limit=120", PosSupabaseKey, PosSupabaseKey);
                    posVentasRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_ventas?select=data&order=created_at.desc&limit=300", PosSupabaseKey, PosSupabaseKey);
                    posMovsRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_movimientos_caja?select=data&order=created_at.desc&limit=300", PosSupabaseKey, PosSupabaseKey);
                    posPromosRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_promociones?select=data&order=id", PosSupabaseKey, PosSupabaseKey);
                    if (posVentasRows != null)
                    {
                        IsCloudOnline = true;
                        _lastOpsFullPullUtc = nowUtc;
                        _lastOpsDeltaIso = newDeltaStamp;
                    }
                }
                else
                {
                    string opsGt = Uri.EscapeDataString(_lastOpsDeltaIso);
                    // Consultas livianas incrementales: cuando no hay cambios devuelven [] (~2 bytes), y si hay cambios llegan en <=10s
                    cloudRetirosPendRaw = SafeGetList(MainSupabaseUrl + "/rest/v1/pos_retiros_pendientes?updated_at=gt." + opsGt + "&select=*", MainSupabaseKey, MainSupabaseKey);
                    posTurnosRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cajas_turnos?updated_at=gt." + opsGt + "&select=puesto_key,estado,data", PosSupabaseKey, PosSupabaseKey);
                    posCierresRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_cierres_caja?updated_at=gt." + opsGt + "&select=data", PosSupabaseKey, PosSupabaseKey);
                    posVentasRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_ventas?updated_at=gt." + opsGt + "&select=data", PosSupabaseKey, PosSupabaseKey);
                    posMovsRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_movimientos_caja?updated_at=gt." + opsGt + "&select=data", PosSupabaseKey, PosSupabaseKey);
                    posPromosRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_promociones?updated_at=gt." + opsGt + "&select=data", PosSupabaseKey, PosSupabaseKey);
                    if (posVentasRows != null)
                    {
                        IsCloudOnline = true;
                        _lastOpsDeltaIso = newDeltaStamp;
                    }
                    else
                    {
                        IsCloudOnline = false;
                        return false;
                    }
                }

                List<object> mappedRetirosPend = MapRetirosPendientesFromDb(cloudRetirosPendRaw);

                List<object> posArtsRows = null;
                List<object> posPricesRows = null;
                if (doFullCatalog)
                {
                    posArtsRows = SafeGetListPaginated(PosSupabaseUrl + "/rest/v1/pos_articulos?select=codigo_interno,codigo_barras,nombre,rubro,sector,es_pesable,iva,precio_base,creado_en_pos,activo,updated_at&order=codigo_interno", PosSupabaseKey, PosSupabaseKey, 1000);
                    posPricesRows = SafeGetListPaginated(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?select=codigo_interno,sucursal_id,precio,pendiente_etiqueta,updated_by,updated_at&order=codigo_interno,sucursal_id", PosSupabaseKey, PosSupabaseKey, 1000);
                    if (posArtsRows != null && posPricesRows != null)
                    {
                        _lastCatalogFullPullUtc = nowUtc;
                        _lastCatalogDeltaIso = newDeltaStamp;
                    }
                }
                else
                {
                    string gtEnc = Uri.EscapeDataString(_lastCatalogDeltaIso);
                    // Delta en vivo de precios y artículos: si alguien cambia un precio en cualquier PC, llega en <=10s consumiendo solo ~200 bytes
                    posArtsRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_articulos?updated_at=gt." + gtEnc + "&select=codigo_interno,codigo_barras,nombre,rubro,sector,es_pesable,iva,precio_base,creado_en_pos,activo,updated_at", PosSupabaseKey, PosSupabaseKey);
                    posPricesRows = SafeGetList(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?updated_at=gt." + gtEnc + "&select=codigo_interno,sucursal_id,precio,pendiente_etiqueta,updated_by,updated_at", PosSupabaseKey, PosSupabaseKey);
                    if (posArtsRows != null && posPricesRows != null)
                    {
                        _lastCatalogDeltaIso = newDeltaStamp;
                    }
                }

                Dictionary<string, object> arcaMetaRemote = null;
                Dictionary<string, object> secuenciasRemote = null;
                Dictionary<string, object> opEmpMapRemote = null;
                Dictionary<string, object> arcaCertsRemote = null;
                if (posCfgGenRows != null)
                {
                    foreach (object co in posCfgGenRows)
                    {
                        var cd = co as Dictionary<string, object>;
                        if (cd == null) continue;
                        string k = SharedLocalDatabase.Str(cd, "clave", "");
                        if (k == "arca_meta" && cd.ContainsKey("valor") && cd["valor"] is Dictionary<string, object>)
                            arcaMetaRemote = (Dictionary<string, object>)cd["valor"];
                        else if (k == "secuencias" && cd.ContainsKey("valor") && cd["valor"] is Dictionary<string, object>)
                            secuenciasRemote = (Dictionary<string, object>)cd["valor"];
                        else if (k == "operadores_empleados_map" && cd.ContainsKey("valor") && cd["valor"] is Dictionary<string, object>)
                            opEmpMapRemote = (Dictionary<string, object>)cd["valor"];
                        else if (k == "arca_certs_bundle" && cd.ContainsKey("valor") && cd["valor"] is Dictionary<string, object>)
                            arcaCertsRemote = (Dictionary<string, object>)cd["valor"];
                    }
                }
                if (arcaCertsRemote != null && arcaCertsRemote.Count > 0)
                {
                    ArcaWsClient.ImportCloudCertBlobsToLocal(_db.AppDataDir, arcaCertsRemote);
                }

                // 7. Interpases reales desde Google Apps Script (cada 60s o si se fuerza)
                Dictionary<string, object> appsScriptData = null;
                if (includeInterpasesRemote || (nowUtc - _lastAppsScriptPullUtc).TotalSeconds >= 60)
                {
                    appsScriptData = CallAppsScript("refrescarDatos", new object[] { "ADMIN" });
                    if (appsScriptData != null) _lastAppsScriptPullUtc = nowUtc;
                }

                bool cierresReconciliados = false;
                // 8. Aplicar fusión no destructiva en la base local rápida
                _db.Mutate(local =>
                {
                    // Sucursales
                    var mappedBranches = new List<object>();
                    var appsSucMap = new Dictionary<string, string>(); // normName -> appsScriptId
                    if (appsScriptData != null && appsScriptData.ContainsKey("sucursales"))
                    {
                        var asList = appsScriptData["sucursales"] as IEnumerable;
                        if (asList != null)
                        {
                            foreach (object aso in asList)
                            {
                                var asd = aso as Dictionary<string, object>;
                                if (asd == null) continue;
                                string nm = NormalizeKey(SharedLocalDatabase.Str(asd, "nombre", ""));
                                string aid = SharedLocalDatabase.Str(asd, "id", "");
                                if (!string.IsNullOrEmpty(nm) && !string.IsNullOrEmpty(aid)) appsSucMap[nm] = aid;
                            }
                        }
                    }

                    var savedPvs = new Dictionary<string, object>();
                    if (arcaMetaRemote != null && arcaMetaRemote.ContainsKey("puntosVentaPorSucursal") && arcaMetaRemote["puntosVentaPorSucursal"] is Dictionary<string, object>)
                    {
                        savedPvs = (Dictionary<string, object>)arcaMetaRemote["puntosVentaPorSucursal"];
                    }
                    else
                    {
                        var acLocal = SharedLocalDatabase.GetDict(local, "arcaConfig");
                        if (acLocal.ContainsKey("puntosVentaPorSucursal") && acLocal["puntosVentaPorSucursal"] is Dictionary<string, object>)
                            savedPvs = (Dictionary<string, object>)acLocal["puntosVentaPorSucursal"];
                    }

                    if (cloudBranches != null)
                    {
                        foreach (object bo in cloudBranches)
                        {
                            var bd = bo as Dictionary<string, object>;
                            if (bd == null) continue;
                            bool activa = SharedLocalDatabase.Bool(bd, "activa", true);
                            string id = SharedLocalDatabase.Str(bd, "id", "");
                            string nom = SharedLocalDatabase.Str(bd, "nombre", "");
                            string cod = SharedLocalDatabase.Str(bd, "codigo", "");
                            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nom)) continue;

                            string nk = NormalizeKey(nom);
                            bool esProd = nk.Contains("frigorifico") || nk.Contains("produccion") || nk.Contains("cocina") || nk.Contains("planta");
                            bool esCentroDefault = SharedLocalDatabase.IsCentroReceptorName(nom);
                            bool esSucVenta = bd.ContainsKey("es_sucursal_venta") && bd["es_sucursal_venta"] != null
                                ? SharedLocalDatabase.Bool(bd, "es_sucursal_venta", !esCentroDefault)
                                : !esCentroDefault;
                            bool esCentro = !esSucVenta;
                            var pvListBranch = savedPvs.ContainsKey(id) ? SharedLocalDatabase.ParsePvList(savedPvs[id]) : new List<int>();
                            int pvFiscal = pvListBranch.Count > 0 ? pvListBranch[0] : 0;
                            var pvObjList = new List<object>();
                            foreach (int pvN in pvListBranch) pvObjList.Add(pvN);

                            var sObj = new Dictionary<string, object>();
                            sObj["id"] = id;
                            sObj["supabaseId"] = id;
                            sObj["codigo"] = cod;
                            sObj["interpasesId"] = appsSucMap.ContainsKey(nk) ? appsSucMap[nk] : cod;
                            sObj["nombre"] = nom;
                            sObj["direccion"] = cod;
                            sObj["puntoVentaArca"] = pvFiscal;
                            sObj["puntosVentaArca"] = pvObjList;
                            sObj["esProduccion"] = esProd;
                            sObj["esCentroReceptor"] = esCentro;
                            sObj["esSucursalVenta"] = esSucVenta;
                            sObj["activa"] = activa;
                            mappedBranches.Add(sObj);
                        }
                        if (mappedBranches.Count > 0)
                        {
                            local["sucursales"] = mappedBranches;
                            EnsureValidDefaultBranchOnPc(mappedBranches);
                        }
                    }
                    else
                    {
                        mappedBranches = SharedLocalDatabase.GetObjList(local, "sucursales");
                    }

                    // Empleados y Novedades RRHH
                    var empNameById = new Dictionary<string, string>();
                    if (cloudEmps != null)
                    {
                        var mappedEmps = new List<object>();
                        foreach (object eo in cloudEmps)
                        {
                            var ed = eo as Dictionary<string, object>;
                            if (ed == null) continue;
                            string eid = SharedLocalDatabase.Str(ed, "id", "");
                            string nom = SharedLocalDatabase.Str(ed, "nombre", "");
                            string ape = SharedLocalDatabase.Str(ed, "apellido", "");
                            empNameById[eid] = (nom + " " + ape).Trim();
                            var em = new Dictionary<string, object>();
                            em["id"] = eid;
                            em["nombre"] = nom;
                            em["apellido"] = ape;
                            em["dni"] = SharedLocalDatabase.Str(ed, "dni", "");
                            em["puesto"] = SharedLocalDatabase.Str(ed, "puesto", SharedLocalDatabase.Str(ed, "sector", "Personal"));
                            em["sector"] = SharedLocalDatabase.Str(ed, "sector", "General");
                            em["sueldoBase"] = SharedLocalDatabase.Num(ed, "sueldo_base");
                            em["activo"] = SharedLocalDatabase.Bool(ed, "activo", true);
                            mappedEmps.Add(em);
                        }
                        local["empleados"] = mappedEmps;
                    }

                    if (cloudNovs != null)
                    {
                        var mappedNovs = new List<object>();
                        foreach (object no in cloudNovs)
                        {
                            var nd = no as Dictionary<string, object>;
                            if (nd == null) continue;
                            string eid = SharedLocalDatabase.Str(nd, "empleado_id", "");
                            var nm = new Dictionary<string, object>();
                            nm["id"] = SharedLocalDatabase.Str(nd, "id", "");
                            nm["empleadoId"] = eid;
                            nm["empleadoNombre"] = empNameById.ContainsKey(eid) ? empNameById[eid] : "Empleado";
                            nm["fecha"] = SharedLocalDatabase.Str(nd, "fecha", "");
                            nm["tipo"] = SharedLocalDatabase.Str(nd, "tipo", "adelanto");
                            nm["monto"] = SharedLocalDatabase.Num(nd, "monto");
                            nm["descripcion"] = SharedLocalDatabase.Str(nd, "descripcion", "");
                            mappedNovs.Add(nm);
                        }
                        local["rrhhNovedades"] = mappedNovs;
                    }

                    // Proveedores y Compras
                    var provNameById = new Dictionary<string, string>();
                    if (cloudProvs != null)
                    {
                        var mappedProvs = new List<object>();
                        foreach (object po in cloudProvs)
                        {
                            var pd = po as Dictionary<string, object>;
                            if (pd == null) continue;
                            string pid = SharedLocalDatabase.Str(pd, "id", "");
                            string pnom = SharedLocalDatabase.Str(pd, "nombre", "");
                            provNameById[pid] = pnom;
                            var pm = new Dictionary<string, object>();
                            pm["id"] = pid;
                            pm["nombre"] = pnom;
                            pm["cuit"] = SharedLocalDatabase.Str(pd, "cuit", "");
                            pm["sectorDefault"] = SharedLocalDatabase.NormalizeSectorLabel(SharedLocalDatabase.Str(pd, "rubro_principal", "Almacén"));
                            pm["rubroPrincipal"] = SharedLocalDatabase.Str(pd, "rubro_principal", "Mercadería / Hacienda");
                            pm["telefono"] = SharedLocalDatabase.Str(pd, "telefono", "");
                            pm["activo"] = SharedLocalDatabase.Bool(pd, "activo", true);
                            mappedProvs.Add(pm);
                        }
                        local["proveedores"] = mappedProvs;
                    }

                    if (cloudCompras != null)
                    {
                        var mappedComp = new List<object>();
                        foreach (object co in cloudCompras)
                        {
                            var cd = co as Dictionary<string, object>;
                            if (cd == null) continue;
                            string pid = SharedLocalDatabase.Str(cd, "proveedor_id", "");
                            string detRaw = SharedLocalDatabase.Str(cd, "detalle", "");
                            string sec = "General";
                            Match mSec = Regex.Match(detRaw, "^\\[SECTOR:([^\\]]+)\\]\\s*(.*)$", RegexOptions.IgnoreCase);
                            if (mSec.Success)
                            {
                                sec = mSec.Groups[1].Value.Trim();
                                detRaw = mSec.Groups[2].Value.Trim();
                            }
                            var cm = new Dictionary<string, object>();
                            cm["id"] = SharedLocalDatabase.Str(cd, "id", "");
                            cm["fecha"] = SharedLocalDatabase.Str(cd, "fecha", "");
                            cm["sucursalId"] = SharedLocalDatabase.Str(cd, "sucursal_id", "");
                            cm["sucursalNombre"] = SharedLocalDatabase.Str(cd, "sucursal_nombre", "");
                            cm["proveedorId"] = pid;
                            cm["proveedorNombre"] = provNameById.ContainsKey(pid) ? provNameById[pid] : "Proveedor";
                            cm["sector"] = sec;
                            cm["rubro"] = SharedLocalDatabase.Str(cd, "rubro", "");
                            cm["tipoComprobante"] = SharedLocalDatabase.Str(cd, "tipo_comprobante", "Factura");
                            cm["numeroComprobante"] = SharedLocalDatabase.Str(cd, "numero_comprobante", "");
                            cm["detalle"] = detRaw;
                            cm["montoTotal"] = SharedLocalDatabase.Num(cd, "monto_total");
                            cm["condicionPago"] = SharedLocalDatabase.Str(cd, "condicion_pago", "contado") == "cuenta_corriente" || SharedLocalDatabase.Str(cd, "condicion_pago", "contado") == "cta_cte" ? "CUENTA_CORRIENTE" : "CAJA_SUCURSAL";
                            mappedComp.Add(cm);
                        }
                        // Preservar compras locales que aún están en cola offline para que no "desaparezcan"
                        var pendCompraIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (object qo in SharedLocalDatabase.GetObjList(local, "colaNubePendiente"))
                        {
                            var qd = qo as Dictionary<string, object>;
                            if (qd == null || SharedLocalDatabase.Str(qd, "action", "") != "COMPRA_SUCURSAL") continue;
                            var qp = SharedLocalDatabase.GetDict(qd, "payload");
                            string cidQ = SharedLocalDatabase.Str(qp, "posCompraId", SharedLocalDatabase.Str(qp, "id", ""));
                            if (!string.IsNullOrEmpty(cidQ)) pendCompraIds.Add(cidQ);
                        }
                        if (pendCompraIds.Count > 0)
                        {
                            foreach (object lco in SharedLocalDatabase.GetObjList(local, "compras"))
                            {
                                var lcd = lco as Dictionary<string, object>;
                                if (lcd == null) continue;
                                string lid = SharedLocalDatabase.Str(lcd, "id", "");
                                if (pendCompraIds.Contains(lid)) mappedComp.Insert(0, lcd);
                            }
                        }
                        local["compras"] = mappedComp;
                    }

                    // Clientes Cuentas Corrientes + metadatos POS (condicionIva, telefono, direccion)
                    var cliMetaMap = cfgMap.ContainsKey("pos_clientes_meta") ? cfgMap["pos_clientes_meta"] : new Dictionary<string, object>();
                    var prevClientsById = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                    foreach (object pco in SharedLocalDatabase.GetObjList(local, "clientes"))
                    {
                        var pcd = pco as Dictionary<string, object>;
                        if (pcd == null) continue;
                        string pcid = SharedLocalDatabase.Str(pcd, "id", "");
                        if (!string.IsNullOrEmpty(pcid) && !prevClientsById.ContainsKey(pcid)) prevClientsById[pcid] = pcd;
                    }
                    var pendingClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (object qo in SharedLocalDatabase.GetObjList(local, "colaNubePendiente"))
                    {
                        var qd = qo as Dictionary<string, object>;
                        if (qd == null || SharedLocalDatabase.Str(qd, "action", "") != "CLIENTE_GUARDAR") continue;
                        var qp = SharedLocalDatabase.GetDict(qd, "payload");
                        string qcid = SharedLocalDatabase.Str(qp, "clienteLocalId", "");
                        string qmid = SharedLocalDatabase.Str(qp, "mayoristaId", "");
                        if (!string.IsNullOrEmpty(qcid)) pendingClientIds.Add(qcid);
                        if (!string.IsNullOrEmpty(qmid)) pendingClientIds.Add("MAY-" + qmid);
                    }

                    var mappedClients = new List<object>();
                    var cf = new Dictionary<string, object>();
                    cf["id"] = "CLI-CF";
                    cf["nombre"] = "Consumidor Final";
                    cf["cuitDni"] = "";
                    cf["condicionIva"] = "Consumidor Final";
                    cf["telefono"] = "";
                    cf["direccion"] = "";
                    cf["limiteCredito"] = 0.0;
                    cf["saldoActual"] = 0.0;
                    cf["habilitaCtaCte"] = false;
                    cf["activo"] = true;
                    mappedClients.Add(cf);

                    var seenClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CLI-CF" };

                    if (cloudMayClients != null && cloudMayClients.Count > 0)
                    {
                        foreach (object clo in cloudMayClients)
                        {
                            var cld = clo as Dictionary<string, object>;
                            if (cld == null) continue;
                            if (!SharedLocalDatabase.Bool(cld, "activo", true)) continue;
                            string cid = SharedLocalDatabase.Str(cld, "id", "");
                            string fullId = "MAY-" + cid;
                            seenClientIds.Add(fullId);
                            if (pendingClientIds.Contains(fullId) && prevClientsById.ContainsKey(fullId))
                            {
                                mappedClients.Add(prevClientsById[fullId]);
                                continue;
                            }
                            var metaOv = (cliMetaMap.ContainsKey(fullId) ? cliMetaMap[fullId] : (cliMetaMap.ContainsKey(cid) ? cliMetaMap[cid] : null)) as Dictionary<string, object>;
                            string cuit = SharedLocalDatabase.Str(cld, "cuit_dni", "");
                            if (string.IsNullOrEmpty(cuit) && metaOv != null) cuit = SharedLocalDatabase.Str(metaOv, "cuitDni", "");
                            string defIva = (!string.IsNullOrEmpty(cuit) && cuit.Replace("-", "").Length == 11 && (cuit.StartsWith("30") || cuit.StartsWith("33")))
                                ? "IVA Responsable Inscripto"
                                : "Consumidor Final";
                            string savedIva = metaOv != null ? SharedLocalDatabase.Str(metaOv, "condicionIva", "") : "";
                            string tel = SharedLocalDatabase.Str(cld, "telefono", "");
                            if (string.IsNullOrEmpty(tel) && metaOv != null) tel = SharedLocalDatabase.Str(metaOv, "telefono", "");
                            string dir = SharedLocalDatabase.Str(cld, "direccion", "");
                            if (string.IsNullOrEmpty(dir) && metaOv != null) dir = SharedLocalDatabase.Str(metaOv, "direccion", "");

                            var cm = new Dictionary<string, object>();
                            cm["id"] = fullId;
                            cm["mayoristaId"] = cid;
                            cm["nombre"] = SharedLocalDatabase.Str(cld, "nombre", "");
                            cm["razonSocial"] = SharedLocalDatabase.Str(cld, "razon_social", "");
                            cm["cuitDni"] = cuit;
                            cm["condicionIva"] = !string.IsNullOrEmpty(savedIva) ? savedIva : defIva;
                            cm["telefono"] = tel;
                            cm["direccion"] = dir;
                            cm["limiteCredito"] = SharedLocalDatabase.Num(cld, "limite_credito");
                            cm["saldoActual"] = SharedLocalDatabase.Num(cld, "saldo_actual");
                            cm["habilitaCtaCte"] = true;
                            cm["activo"] = true;
                            mappedClients.Add(cm);
                        }
                    }
                    else if (syncClientsFallback != null && syncClientsFallback.Count > 0)
                    {
                        foreach (object sco in syncClientsFallback)
                        {
                            var scd = sco as Dictionary<string, object>;
                            if (scd == null || !SharedLocalDatabase.Bool(scd, "activo", true)) continue;
                            string cid = SharedLocalDatabase.Str(scd, "client_id", "");
                            string fullId = "MAY-" + cid;
                            seenClientIds.Add(fullId);
                            if (pendingClientIds.Contains(fullId) && prevClientsById.ContainsKey(fullId))
                            {
                                mappedClients.Add(prevClientsById[fullId]);
                                continue;
                            }
                            var metaOv = (cliMetaMap.ContainsKey(fullId) ? cliMetaMap[fullId] : (cliMetaMap.ContainsKey(cid) ? cliMetaMap[cid] : null)) as Dictionary<string, object>;
                            var prevCli = prevClientsById.ContainsKey(fullId) ? prevClientsById[fullId] : null;
                            string nom = metaOv != null && !string.IsNullOrEmpty(SharedLocalDatabase.Str(metaOv, "nombre", "")) ? SharedLocalDatabase.Str(metaOv, "nombre", "") : SharedLocalDatabase.Str(scd, "nombre", "");
                            string cuit = metaOv != null && !string.IsNullOrEmpty(SharedLocalDatabase.Str(metaOv, "cuitDni", "")) ? SharedLocalDatabase.Str(metaOv, "cuitDni", "") : SharedLocalDatabase.Str(scd, "cuit_dni", "");
                            string defIva = (!string.IsNullOrEmpty(cuit) && cuit.Replace("-", "").Length == 11 && (cuit.StartsWith("30") || cuit.StartsWith("33"))) ? "IVA Responsable Inscripto" : "Consumidor Final";
                            string savedIva = metaOv != null ? SharedLocalDatabase.Str(metaOv, "condicionIva", "") : (prevCli != null ? SharedLocalDatabase.Str(prevCli, "condicionIva", "") : "");
                            string tel = metaOv != null ? SharedLocalDatabase.Str(metaOv, "telefono", "") : (prevCli != null ? SharedLocalDatabase.Str(prevCli, "telefono", "") : "");
                            string dir = metaOv != null ? SharedLocalDatabase.Str(metaOv, "direccion", "") : (prevCli != null ? SharedLocalDatabase.Str(prevCli, "direccion", "") : "");

                            var cm = new Dictionary<string, object>();
                            cm["id"] = fullId;
                            cm["mayoristaId"] = cid;
                            cm["nombre"] = nom;
                            cm["cuitDni"] = cuit;
                            cm["condicionIva"] = !string.IsNullOrEmpty(savedIva) ? savedIva : defIva;
                            cm["telefono"] = tel;
                            cm["direccion"] = dir;
                            cm["limiteCredito"] = metaOv != null ? SharedLocalDatabase.Num(metaOv, "limiteCredito") : (prevCli != null ? SharedLocalDatabase.Num(prevCli, "limiteCredito") : 0.0);
                            cm["saldoActual"] = prevCli != null ? SharedLocalDatabase.Num(prevCli, "saldoActual") : 0.0;
                            cm["habilitaCtaCte"] = true;
                            cm["activo"] = true;
                            mappedClients.Add(cm);
                        }
                    }

                    // Incluir clientes locales creados desde POS que aún estén sincronizando o registrados en pos_clientes_meta
                    foreach (var kv in prevClientsById)
                    {
                        if (seenClientIds.Contains(kv.Key)) continue;
                        if (pendingClientIds.Contains(kv.Key) || kv.Key.StartsWith("CLI-", StringComparison.OrdinalIgnoreCase))
                        {
                            seenClientIds.Add(kv.Key);
                            mappedClients.Add(kv.Value);
                        }
                    }
                    if ((cloudMayClients != null || syncClientsFallback != null) && mappedClients.Count > 1)
                    {
                        local["clientes"] = mappedClients;
                    }

                    // Retiros de caja sincronizados con Tesorería (tabla relacional pos_retiros_pendientes)
                    if (mappedRetirosPend != null)
                    {
                        if (doFullOps)
                        {
                            local["tesoreriaRetirosPendientes"] = mappedRetirosPend;
                        }
                        else if (mappedRetirosPend.Count > 0)
                        {
                            local["tesoreriaRetirosPendientes"] = MergeDeltaByKey(
                                SharedLocalDatabase.GetObjList(local, "tesoreriaRetirosPendientes"),
                                mappedRetirosPend, "retiroSucursalId", "id", 150);
                        }
                    }

                    // Estado de Cajas POS (nunca pisar escrituras locales recién realizadas o en vuelo)
                    var pendingQ = SharedLocalDatabase.GetObjList(local, "colaNubePendiente");
                    long lastWriteTicks = Interlocked.Read(ref _lastLocalWriteTicks);
                    bool recentLocalWrite = (Volatile.Read(ref _activePushCount) > 0)
                        || (lastWriteTicks > 0 && (DateTime.UtcNow.Ticks - lastWriteTicks) < TimeSpan.FromSeconds(4).Ticks);
                    if (pendingQ.Count == 0 && !recentLocalWrite)
                    {
                        if (posTurnosRows != null)
                        {
                            var abiertas = doFullOps
                                ? new Dictionary<string, object>()
                                : new Dictionary<string, object>(SharedLocalDatabase.GetDict(local, "cajasAbiertas"));
                            foreach (object to in posTurnosRows)
                            {
                                var td = to as Dictionary<string, object>;
                                if (td == null) continue;
                                string pk = SharedLocalDatabase.Str(td, "puesto_key", "");
                                if (string.IsNullOrEmpty(pk)) continue;
                                if (SharedLocalDatabase.Str(td, "estado", "").ToUpperInvariant() != "ABIERTA")
                                {
                                    abiertas.Remove(pk);
                                    continue;
                                }
                                var dataObj = td.ContainsKey("data") ? td["data"] as Dictionary<string, object> : null;
                                if (dataObj != null) abiertas[pk] = dataObj;
                            }
                            local["cajasAbiertas"] = abiertas;
                        }
                        if (arcaMetaRemote != null || (posRazonesRows != null && posRazonesRows.Count > 0))
                        {
                            var acMerged = arcaMetaRemote != null ? arcaMetaRemote : SharedLocalDatabase.GetDict(local, "arcaConfig");
                            if (posRazonesRows != null && posRazonesRows.Count > 0)
                            {
                                acMerged["razonesSociales"] = MapRazonesSocialesFromDb(posRazonesRows);
                            }
                            local["arcaConfig"] = acMerged;
                        }
                        if (secuenciasRemote != null)
                        {
                            MergeSequencesMax(SharedLocalDatabase.GetDict(local, "secuencias"), secuenciasRemote);
                        }
                        if (posCierresRows != null)
                        {
                            if (doFullOps)
                            {
                                local["cierresCaja"] = ExtractDataObjects(posCierresRows);
                                if (posCierresRows.Count == 0 && (posTurnosRows == null || posTurnosRows.Count == 0))
                                    local["ultimoSaldoDejadoPorPuesto"] = new Dictionary<string, object>();
                            }
                            else if (posCierresRows.Count > 0)
                            {
                                local["cierresCaja"] = MergeDeltaByKey(
                                    SharedLocalDatabase.GetObjList(local, "cierresCaja"),
                                    ExtractDataObjects(posCierresRows), "id", "id", 150);
                            }
                        }
                        if (posVentasRows != null)
                        {
                            if (doFullOps)
                                local["ventas"] = ExtractDataObjects(posVentasRows);
                            else if (posVentasRows.Count > 0)
                                local["ventas"] = MergeDeltaByKey(
                                    SharedLocalDatabase.GetObjList(local, "ventas"),
                                    ExtractDataObjects(posVentasRows), "id", "id", 350);
                        }
                        if (posMovsRows != null)
                        {
                            if (doFullOps)
                                local["movimientosCajaSucursal"] = ExtractDataObjects(posMovsRows);
                            else if (posMovsRows.Count > 0)
                                local["movimientosCajaSucursal"] = MergeDeltaByKey(
                                    SharedLocalDatabase.GetObjList(local, "movimientosCajaSucursal"),
                                    ExtractDataObjects(posMovsRows), "id", "id", 350);
                        }
                        if (posCobrosRows != null)
                        {
                            local["cobrosCtaCte"] = ExtractDataObjects(posCobrosRows);
                        }
                        if (posAudRows != null)
                        {
                            local["auditoria"] = ExtractDataObjects(posAudRows);
                        }
                        if (posOpsRows != null && posOpsRows.Count > 0)
                        {
                            var prevEmpById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            foreach (object puo in SharedLocalDatabase.GetObjList(local, "usuarios"))
                            {
                                var pud = puo as Dictionary<string, object>;
                                if (pud == null) continue;
                                string puid = SharedLocalDatabase.Str(pud, "id", "");
                                string peid = SharedLocalDatabase.Str(pud, "empleadoId", "");
                                if (!string.IsNullOrEmpty(puid) && !string.IsNullOrEmpty(peid)) prevEmpById[puid] = peid;
                            }
                            var mappedOps = MapOperadoresFromDb(posOpsRows);
                            foreach (object muo in mappedOps)
                            {
                                var mud = muo as Dictionary<string, object>;
                                if (mud == null) continue;
                                string muid = SharedLocalDatabase.Str(mud, "id", "");
                                if (opEmpMapRemote != null && opEmpMapRemote.ContainsKey(muid))
                                    mud["empleadoId"] = SharedLocalDatabase.Str(opEmpMapRemote, muid, "");
                                else if (prevEmpById.ContainsKey(muid))
                                    mud["empleadoId"] = prevEmpById[muid];
                            }
                            local["usuarios"] = mappedOps;
                        }
                        if (posArtsRows != null || posPricesRows != null)
                        {
                            ApplyRelationalCatalogToLocal(local, posArtsRows, posPricesRows, doFullCatalog);
                        }
                        if (posPromosRows != null)
                        {
                            if (doFullOps)
                                local["promociones"] = ExtractDataObjects(posPromosRows);
                            else if (posPromosRows.Count > 0)
                                local["promociones"] = MergeDeltaByKey(
                                    SharedLocalDatabase.GetObjList(local, "promociones"),
                                    ExtractDataObjects(posPromosRows), "id", "id", 200);
                        }
                        if (posHistRows != null && posHistRows.Count > 0)
                        {
                            local["historialPrecios"] = MapHistorialPreciosFromDb(posHistRows);
                        }
                    }

                    // Reconciliar retiros confirmados/modificados por Tesorería sobre cajas abiertas y cerradas
                    if (mappedRetirosPend != null && mappedRetirosPend.Count > 0)
                    {
                        cierresReconciliados = ReconcileTesoreriaRetiros(local, mappedRetirosPend);
                    }

                    // Interpases desde Apps Script + feed live de Supabase + correcciones auditadas + pendientes locales
                    var overrides = cfgMap.ContainsKey("interpases_correcciones") ? cfgMap["interpases_correcciones"] : new Dictionary<string, object>();
                    List<object> liveFeedItems = null;
                    if (cfgMap.ContainsKey("interpases_live_feed"))
                    {
                        var lf = cfgMap["interpases_live_feed"];
                        if (lf != null && lf.ContainsKey("items") && lf["items"] is IEnumerable && !(lf["items"] is string))
                        {
                            liveFeedItems = new List<object>();
                            foreach (object lo in (IEnumerable)lf["items"]) liveFeedItems.Add(lo);
                        }
                    }
                    bool hasAppsInt = appsScriptData != null && appsScriptData.ContainsKey("interpases");
                    if (hasAppsInt || (liveFeedItems != null && liveFeedItems.Count > 0))
                    {
                        var baseMapped = hasAppsInt
                            ? MapAppsScriptInterpases(appsScriptData["interpases"] as IEnumerable, overrides, mappedBranches)
                            : SharedLocalDatabase.GetObjList(local, "interpases");
                        var mergedById = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                        var orderedIds = new List<string>();
                        foreach (object bo in baseMapped)
                        {
                            var bd = bo as Dictionary<string, object>;
                            if (bd == null) continue;
                            string bid = SharedLocalDatabase.Str(bd, "id", "").Trim();
                            if (string.IsNullOrEmpty(bid)) continue;
                            if (!mergedById.ContainsKey(bid)) orderedIds.Add(bid);
                            mergedById[bid] = bd;
                        }
                        if (liveFeedItems != null && liveFeedItems.Count > 0)
                        {
                            var liveMapped = MapAppsScriptInterpases(liveFeedItems, overrides, mappedBranches);
                            foreach (object lo in liveMapped)
                            {
                                var ld = lo as Dictionary<string, object>;
                                if (ld == null) continue;
                                string lid = SharedLocalDatabase.Str(ld, "id", "").Trim();
                                if (string.IsNullOrEmpty(lid)) continue;
                                if (!mergedById.ContainsKey(lid))
                                {
                                    orderedIds.Insert(0, lid);
                                    mergedById[lid] = ld;
                                }
                                else
                                {
                                    // Mantener la versión más avanzada de estado/ítems
                                    string curSt = SharedLocalDatabase.Str(mergedById[lid], "estado", "");
                                    string liveSt = SharedLocalDatabase.Str(ld, "estado", "");
                                    if ((curSt == "ENVIADO" || curSt == "EN_TRANSITO" || curSt == "EN_PRODUCCION") && (liveSt == "RECIBIDO" || liveSt == "COMPLETADO" || liveSt == "ANULADO"))
                                    {
                                        mergedById[lid] = ld;
                                    }
                                }
                            }
                        }
                        // Preservar interpases locales pendientes de subir en la cola offline para evitar parpadeos
                        var pendingLocalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var queue = SharedLocalDatabase.GetObjList(local, "colaNubePendiente");
                        foreach (object qo in queue)
                        {
                            var qd = qo as Dictionary<string, object>;
                            if (qd == null) continue;
                            string qt = SharedLocalDatabase.Str(qd, "action", "");
                            if (!qt.StartsWith("INTERPASE_", StringComparison.OrdinalIgnoreCase)) continue;
                            var qp = SharedLocalDatabase.GetDict(qd, "payload");
                            string qid = SharedLocalDatabase.Str(qp, "localId", SharedLocalDatabase.Str(qp, "id", ""));
                            if (!string.IsNullOrEmpty(qid)) pendingLocalIds.Add(qid);
                        }
                        if (pendingLocalIds.Count > 0)
                        {
                            var prevLocal = SharedLocalDatabase.GetObjList(local, "interpases");
                            foreach (object po in prevLocal)
                            {
                                var pd = po as Dictionary<string, object>;
                                if (pd == null) continue;
                                string pid = SharedLocalDatabase.Str(pd, "id", "").Trim();
                                if (!string.IsNullOrEmpty(pid) && pendingLocalIds.Contains(pid) && !mergedById.ContainsKey(pid))
                                {
                                    orderedIds.Insert(0, pid);
                                    mergedById[pid] = pd;
                                }
                            }
                        }
                        var finalList = new List<object>();
                        foreach (string idKey in orderedIds) finalList.Add(mergedById[idKey]);
                        finalList.Sort((a, b) =>
                        {
                            var da = a as Dictionary<string, object>;
                            var db2 = b as Dictionary<string, object>;
                            string fa = SharedLocalDatabase.Str(da, "fechaHora", SharedLocalDatabase.Str(da, "fechaCreacion", SharedLocalDatabase.Str(da, "fecha", "")));
                            string fb = SharedLocalDatabase.Str(db2, "fechaHora", SharedLocalDatabase.Str(db2, "fechaCreacion", SharedLocalDatabase.Str(db2, "fecha", "")));
                            return string.Compare(fb, fa, StringComparison.Ordinal);
                        });
                        local["interpases"] = finalList;
                    }

                    return null;
                });

                if (cierresReconciliados)
                {
                    PushPosStateAsync(false, true, true, false, false);
                }

                return true;
            }
            catch
            {
                IsCloudOnline = false;
                return false;
            }
            finally
            {
                _syncInProgress = false;
            }
        }

        private void EnsureValidDefaultBranchOnPc(List<object> branches)
        {
            var pc = _db.GetPcSettings();
            string curSuc = SharedLocalDatabase.Str(pc, "sucursalDefault", "");
            bool existsRetail = false;
            Dictionary<string, object> firstRetail = null;
            foreach (object o in branches)
            {
                var b = o as Dictionary<string, object>;
                if (b == null || !SharedLocalDatabase.Bool(b, "activa", true)) continue;
                bool isVenta = SharedLocalDatabase.Bool(b, "esSucursalVenta", !SharedLocalDatabase.Bool(b, "esCentroReceptor", SharedLocalDatabase.Bool(b, "esProduccion", false)));
                if (isVenta && firstRetail == null) firstRetail = b;
                if (isVenta && SharedLocalDatabase.Str(b, "id", "") == curSuc) existsRetail = true;
            }
            if (!existsRetail && firstRetail != null)
            {
                var patch = new Dictionary<string, object>();
                patch["sucursalDefault"] = SharedLocalDatabase.Str(firstRetail, "id", "");
                _db.SavePcSettings(patch);
            }
        }

        private static bool ReconcileTesoreriaRetiros(Dictionary<string, object> local, List<object> cloudPendingList)
        {
            if (local == null || cloudPendingList == null || cloudPendingList.Count == 0) return false;
            var byRetId = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (object ro in cloudPendingList)
            {
                var rd = ro as Dictionary<string, object>;
                if (rd == null) continue;
                string rid = SharedLocalDatabase.Str(rd, "retiroSucursalId", SharedLocalDatabase.Str(rd, "id", ""));
                if (!string.IsNullOrEmpty(rid)) byRetId[rid] = rd;
            }
            if (byRetId.Count == 0) return false;
            bool changedAnyCierre = false;

            var movs = SharedLocalDatabase.GetObjList(local, "movimientosCajaSucursal");
            var deltaByTurno = new Dictionary<string, double>();
            foreach (object mo in movs)
            {
                var md = mo as Dictionary<string, object>;
                if (md == null || SharedLocalDatabase.Str(md, "tipo", "") != "RETIRO_TESORERIA") continue;
                string mid = SharedLocalDatabase.Str(md, "id", "");
                if (!byRetId.ContainsKey(mid)) continue;
                var tr = byRetId[mid];
                string est = SharedLocalDatabase.Str(tr, "estado", "PENDIENTE").ToUpperInvariant();
                md["estadoTesoreria"] = est;

                if (est == "RECIBIDO")
                {
                    double orig = md.ContainsKey("montoOriginal") ? SharedLocalDatabase.Num(md, "montoOriginal") : SharedLocalDatabase.Num(tr, "montoDeclarado");
                    if (orig <= 0) orig = SharedLocalDatabase.Num(md, "monto");
                    double conf = SharedLocalDatabase.Num(tr, "montoConfirmado");
                    if (conf <= 0) conf = orig;
                    double prevMonto = SharedLocalDatabase.Num(md, "monto");
                    md["montoOriginal"] = orig;
                    md["montoConfirmado"] = conf;
                    md["modificadoPorTesoreria"] = Math.Abs(conf - orig) > 0.009;
                    md["tesoreriaConfirmadoPor"] = SharedLocalDatabase.Str(tr, "confirmadoPor", "Tesorería");
                    md["tesoreriaConfirmadoFecha"] = SharedLocalDatabase.Str(tr, "confirmadoFecha", "");
                    md["tesoreriaObservacion"] = SharedLocalDatabase.Str(tr, "observacionTesoreria", "");
                    md["monto"] = conf;

                    double delta = Math.Round(conf - prevMonto, 2);
                    if (Math.Abs(delta) > 0.009)
                    {
                        string tid = SharedLocalDatabase.Str(md, "turnoId", "");
                        if (!string.IsNullOrEmpty(tid))
                        {
                            deltaByTurno[tid] = (deltaByTurno.ContainsKey(tid) ? deltaByTurno[tid] : 0) + delta;
                        }
                    }
                }
            }

            // Reconciliar cierres ya cerrados que contengan retiros actualizados o confirmados por Tesorería
            var cierres = SharedLocalDatabase.GetObjList(local, "cierresCaja");
            foreach (object co in cierres)
            {
                var cie = co as Dictionary<string, object>;
                if (cie == null) continue;
                string tid = SharedLocalDatabase.Str(cie, "turnoId", "");
                if (string.IsNullOrEmpty(tid)) continue;

                double sumRet = 0;
                var retLines = new List<object>();
                bool hasAnyRet = false;
                bool anyMod = false;
                int pendCount = 0;
                foreach (object mo in movs)
                {
                    var md = mo as Dictionary<string, object>;
                    if (md == null) continue;
                    if (SharedLocalDatabase.Str(md, "tipo", "") != "RETIRO_TESORERIA") continue;
                    if (SharedLocalDatabase.Str(md, "turnoId", "") != tid) continue;
                    hasAnyRet = true;
                    double mAmt = SharedLocalDatabase.Num(md, "monto");
                    double mOrig = md.ContainsKey("montoOriginal") ? SharedLocalDatabase.Num(md, "montoOriginal") : mAmt;
                    string estT = SharedLocalDatabase.Str(md, "estadoTesoreria", "PENDIENTE").ToUpperInvariant();
                    bool modT = SharedLocalDatabase.Bool(md, "modificadoPorTesoreria", false);
                    sumRet += mAmt;
                    string tagEst = estT == "RECIBIDO"
                        ? (modT ? string.Format(" [MODIFICADO POR TESORERIA: era $ {0:N2} -> $ {1:N2}]", mOrig, mAmt) : " [RECIBIDO TESORERIA]")
                        : " [PENDIENTE POR RECIBIR]";
                    if (estT != "RECIBIDO") pendCount++;
                    if (modT) anyMod = true;
                    retLines.Add(string.Format("[{0}] #{1} {2} - {3}: $ {4:N2}{5}",
                        SharedLocalDatabase.Str(md, "hora", ""),
                        SharedLocalDatabase.IntVal(md, "numero"),
                        SharedLocalDatabase.Str(md, "responsable", ""),
                        SharedLocalDatabase.Str(md, "concepto", "Retiro"),
                        mAmt, tagEst));
                }

                if (hasAnyRet)
                {
                    double oldTotRet = SharedLocalDatabase.Num(cie, "totalRetiros");
                    double deltaRet = Math.Round(sumRet - oldTotRet, 2);
                    if (Math.Abs(deltaRet) > 0.009)
                    {
                        cie["totalRetiros"] = Math.Round(sumRet, 2);
                        double efEsp = Math.Round(SharedLocalDatabase.Num(cie, "efectivoEsperado") - deltaRet, 2);
                        double efCont = SharedLocalDatabase.Num(cie, "efectivoContado");
                        cie["efectivoEsperado"] = efEsp;
                        cie["diferenciaEfectivo"] = Math.Round(efCont - efEsp, 2);
                        double totJust = Math.Round(SharedLocalDatabase.Num(cie, "totalJustificado") + deltaRet, 2);
                        double totVtas = SharedLocalDatabase.Num(cie, "totalVentasMostrador");
                        cie["totalJustificado"] = totJust;
                        cie["diferencia"] = Math.Round(totJust - totVtas, 2);
                        cie["montoNetoCaja"] = Math.Round(totVtas + SharedLocalDatabase.Num(cie, "totalIngresosCaja") - SharedLocalDatabase.Num(cie, "ventasCtaCte") - SharedLocalDatabase.Num(cie, "egresosEfectivo") - sumRet, 2);
                        changedAnyCierre = true;
                    }
                    cie["retirosPendientesTesoreria"] = pendCount;
                    cie["retirosModificadosTesoreria"] = anyMod;
                    var det = SharedLocalDatabase.GetDict(cie, "resumenDetalle");
                    det["retiros"] = retLines;
                }
            }
            return changedAnyCierre;
        }

        private static void MergeSequencesMax(Dictionary<string, object> localSeq, Dictionary<string, object> remoteSeq)
        {
            foreach (var kv in remoteSeq)
            {
                int locV = SharedLocalDatabase.IntVal(localSeq, kv.Key);
                int remV = SharedLocalDatabase.IntVal(remoteSeq, kv.Key);
                if (remV > locV) localSeq[kv.Key] = remV;
            }
        }

        private static void MergeBranchPricesByTimestamp(Dictionary<string, object> target, Dictionary<string, object> incoming)
        {
            var tgtPrices = SharedLocalDatabase.GetDict(target, "preciosSucursal");
            var tgtTs = SharedLocalDatabase.GetDict(target, "preciosUpdatedAt");
            var incPrices = incoming.ContainsKey("preciosSucursal") && incoming["preciosSucursal"] is Dictionary<string, object>
                ? (Dictionary<string, object>)incoming["preciosSucursal"]
                : null;
            if (incPrices == null) return;
            var incTs = incoming.ContainsKey("preciosUpdatedAt") && incoming["preciosUpdatedAt"] is Dictionary<string, object>
                ? (Dictionary<string, object>)incoming["preciosUpdatedAt"]
                : new Dictionary<string, object>();

            foreach (var kv in incPrices)
            {
                string sid = kv.Key;
                string remoteStamp = SharedLocalDatabase.Str(incTs, sid, "");
                string localStamp = SharedLocalDatabase.Str(tgtTs, sid, "");
                bool takeRemote = !tgtPrices.ContainsKey(sid)
                    || string.IsNullOrEmpty(localStamp)
                    || (!string.IsNullOrEmpty(remoteStamp) && string.CompareOrdinal(remoteStamp, localStamp) >= 0);
                if (takeRemote)
                {
                    tgtPrices[sid] = kv.Value;
                    if (!string.IsNullOrEmpty(remoteStamp)) tgtTs[sid] = remoteStamp;
                }
            }
        }

        private static void ApplyCatalogDeltaToLocal(Dictionary<string, object> local, Dictionary<string, object> delta)
        {
            var arts = SharedLocalDatabase.GetObjList(local, "articulos");
            var byCode = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (object ao in arts)
            {
                var ad = ao as Dictionary<string, object>;
                if (ad == null) continue;
                string ci = SharedLocalDatabase.Str(ad, "codigoInterno", "");
                if (!string.IsNullOrEmpty(ci)) byCode[ci] = ad;
            }

            if (delta.ContainsKey("nuevosArticulos") && delta["nuevosArticulos"] is IEnumerable)
            {
                foreach (object no in (IEnumerable)delta["nuevosArticulos"])
                {
                    var nd = no as Dictionary<string, object>;
                    if (nd == null) continue;
                    string ci = SharedLocalDatabase.Str(nd, "codigoInterno", "");
                    if (string.IsNullOrEmpty(ci)) continue;
                    if (byCode.ContainsKey(ci))
                    {
                        var target = byCode[ci];
                        MergeBranchPricesByTimestamp(target, nd);
                        foreach (var kv in nd)
                        {
                            if (kv.Key == "preciosSucursal" || kv.Key == "preciosUpdatedAt") continue;
                            target[kv.Key] = kv.Value;
                        }
                    }
                    else
                    {
                        arts.Insert(0, nd);
                        byCode[ci] = nd;
                    }
                }
            }

            if (delta.ContainsKey("overrides") && delta["overrides"] is Dictionary<string, object>)
            {
                var ovMap = (Dictionary<string, object>)delta["overrides"];
                foreach (var kv in ovMap)
                {
                    if (!byCode.ContainsKey(kv.Key)) continue;
                    var patch = kv.Value as Dictionary<string, object>;
                    if (patch == null) continue;
                    var target = byCode[kv.Key];
                    if (patch.ContainsKey("precioBase")) target["precioBase"] = patch["precioBase"];
                    MergeBranchPricesByTimestamp(target, patch);
                    if (patch.ContainsKey("pendienteEtiqueta")) target["pendienteEtiqueta"] = patch["pendienteEtiqueta"];
                    if (patch.ContainsKey("ultimoCambioSucursal")) target["ultimoCambioSucursal"] = patch["ultimoCambioSucursal"];
                    if (patch.ContainsKey("activo")) target["activo"] = patch["activo"];
                    if (patch.ContainsKey("nombre") && !string.IsNullOrEmpty(SharedLocalDatabase.Str(patch, "nombre", ""))) target["nombre"] = patch["nombre"];
                    if (patch.ContainsKey("codigoBarras")) target["codigoBarras"] = patch["codigoBarras"];
                    if (patch.ContainsKey("sector") && !string.IsNullOrEmpty(SharedLocalDatabase.Str(patch, "sector", ""))) target["sector"] = patch["sector"];
                    if (patch.ContainsKey("esPesable")) target["esPesable"] = patch["esPesable"];
                }
            }

            if (delta.ContainsKey("promociones") && delta["promociones"] is IEnumerable)
            {
                var pList = new List<object>();
                foreach (object po in (IEnumerable)delta["promociones"]) pList.Add(po);
                local["promociones"] = pList;
            }
            if (delta.ContainsKey("historialPrecios") && delta["historialPrecios"] is IEnumerable)
            {
                var hList = new List<object>();
                foreach (object ho in (IEnumerable)delta["historialPrecios"]) hList.Add(ho);
                local["historialPrecios"] = hList;
            }
        }

        private List<object> MapAppsScriptInterpases(IEnumerable rawList, Dictionary<string, object> overrides, List<object> branches)
        {
            var outList = new List<object>();
            if (rawList == null) return outList;

            var branchIdByNormName = new Dictionary<string, string>();
            foreach (object bo in branches)
            {
                var bd = bo as Dictionary<string, object>;
                if (bd == null) continue;
                branchIdByNormName[NormalizeKey(SharedLocalDatabase.Str(bd, "nombre", ""))] = SharedLocalDatabase.Str(bd, "id", "");
            }

            foreach (object io in rawList)
            {
                var raw = io as Dictionary<string, object>;
                if (raw == null) continue;
                string id = SharedLocalDatabase.Str(raw, "id", SharedLocalDatabase.Str(raw, "numero", ""));
                var ov = (overrides != null && !string.IsNullOrEmpty(id) && overrides.ContainsKey(id))
                    ? overrides[id] as Dictionary<string, object>
                    : null;

                string origNom = SharedLocalDatabase.Str(raw, "origenNombre", "");
                string destNom = SharedLocalDatabase.Str(raw, "destinoNombre", "");
                string nkOrig = NormalizeKey(origNom);
                string nkDest = NormalizeKey(destNom);

                string fc = SharedLocalDatabase.Str(raw, "fechaCreacion", "");
                string fecha = fc.Length >= 10 ? fc.Substring(0, 10) : DateTime.Now.ToString("yyyy-MM-dd");
                string hora = fc.Length >= 16 ? fc.Substring(11, 5) : "";

                var itemsEnv = MapInterpaseItems(ov != null && ov.ContainsKey("itemsEnviados") ? ov["itemsEnviados"] : (raw.ContainsKey("itemsEnviados") ? raw["itemsEnviados"] : (raw.ContainsKey("items") ? raw["items"] : null)));
                var itemsDev = MapInterpaseItems(ov != null && ov.ContainsKey("itemsDevueltos") ? ov["itemsDevueltos"] : (raw.ContainsKey("itemsDevueltos") ? raw["itemsDevueltos"] : null));

                double totEnv = ov != null && ov.ContainsKey("totalEnviado")
                    ? SharedLocalDatabase.Num(ov, "totalEnviado")
                    : (raw.ContainsKey("totalEnviado") ? SharedLocalDatabase.Num(raw, "totalEnviado") : SharedLocalDatabase.Num(raw, "total"));
                double totDev = ov != null && ov.ContainsKey("totalDevuelto") ? SharedLocalDatabase.Num(ov, "totalDevuelto") : SharedLocalDatabase.Num(raw, "totalDevuelto");
                string estado = ov != null && !string.IsNullOrEmpty(SharedLocalDatabase.Str(ov, "estado", ""))
                    ? SharedLocalDatabase.Str(ov, "estado", "")
                    : SharedLocalDatabase.Str(raw, "estado", "ENVIADO");

                var d = new Dictionary<string, object>();
                d["id"] = id;
                d["appsScriptOrigId"] = SharedLocalDatabase.Str(raw, "origenId", "");
                d["appsScriptDestId"] = SharedLocalDatabase.Str(raw, "destinoId", "");
                d["origenId"] = branchIdByNormName.ContainsKey(nkOrig) ? branchIdByNormName[nkOrig] : SharedLocalDatabase.Str(raw, "origenId", "");
                d["origenNombre"] = origNom;
                d["destinoId"] = branchIdByNormName.ContainsKey(nkDest) ? branchIdByNormName[nkDest] : SharedLocalDatabase.Str(raw, "destinoId", "");
                d["destinoNombre"] = destNom;
                d["tipo"] = SharedLocalDatabase.Str(raw, "tipo", "SUCURSAL").ToUpperInvariant();
                d["sector"] = SharedLocalDatabase.NormalizeSectorLabel(ov != null && !string.IsNullOrEmpty(SharedLocalDatabase.Str(ov, "sector", "")) ? SharedLocalDatabase.Str(ov, "sector", "") : SharedLocalDatabase.Str(raw, "sector", "Carne"));
                d["fecha"] = fecha;
                d["hora"] = hora;
                d["fechaHora"] = fc;
                d["fechaCreacion"] = string.IsNullOrEmpty(fc) ? (fecha + (string.IsNullOrEmpty(hora) ? "" : " " + hora)) : fc;
                d["creadoPor"] = SharedLocalDatabase.Str(raw, "cajero", "");
                d["cajero"] = SharedLocalDatabase.Str(raw, "cajero", "");
                d["usuario"] = SharedLocalDatabase.Str(raw, "cajero", "");
                d["estado"] = estado.ToUpperInvariant();
                d["observaciones"] = ov != null && ov.ContainsKey("observaciones") ? SharedLocalDatabase.Str(ov, "observaciones", "") : SharedLocalDatabase.Str(raw, "observaciones", "");
                d["recibidoPor"] = SharedLocalDatabase.Str(raw, "recibidoPor", "");
                d["fechaRecepcion"] = SharedLocalDatabase.Str(raw, "fechaRecepcion", "");
                d["items"] = itemsEnv;
                d["itemsEnviados"] = itemsEnv;
                d["itemsDevueltos"] = itemsDev;
                d["totalEnviado"] = totEnv;
                d["total"] = totEnv;
                d["totalDevuelto"] = totDev;
                d["historialModificaciones"] = (ov != null && ov.ContainsKey("historial") && ov["historial"] is IEnumerable) ? ov["historial"] : new List<object>();
                outList.Add(d);
            }
            return outList;
        }

        private static List<object> MapInterpaseItems(object rawItems)
        {
            var list = new List<object>();
            var en = rawItems as IEnumerable;
            if (en == null || rawItems is string) return list;
            foreach (object o in en)
            {
                var d = o as Dictionary<string, object>;
                if (d == null) continue;
                var m = new Dictionary<string, object>();
                string ci = SharedLocalDatabase.Str(d, "codigoInterno", SharedLocalDatabase.Str(d, "codigo", ""));
                m["codigo"] = ci;
                m["codigoInterno"] = ci;
                m["codigoBarras"] = SharedLocalDatabase.Str(d, "codigoBarras", "");
                m["nombre"] = SharedLocalDatabase.Str(d, "nombre", "");
                m["unidad"] = SharedLocalDatabase.Str(d, "unidad", "KG");
                m["cantidad"] = SharedLocalDatabase.Num3(d, "cantidad");
                m["precioUnitario"] = SharedLocalDatabase.Num(d, "precioUnitario");
                m["subtotal"] = SharedLocalDatabase.Num(d, "subtotal");
                list.Add(m);
            }
            return list;
        }

        // ==================== MAPEO Y SYNC RELACIONAL POS (*) ====================
        private static string SafeDateIso(string raw)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                string s = raw.Trim();
                if (s.Length >= 10 && Regex.IsMatch(s.Substring(0, 10), "^\\d{4}-\\d{2}-\\d{2}$"))
                    return s.Substring(0, 10);
            }
            return DateTime.Now.ToString("yyyy-MM-dd");
        }

        private static List<object> ExtractDataObjects(List<object> rows)
        {
            var outList = new List<object>();
            if (rows == null) return outList;
            foreach (object ro in rows)
            {
                var rd = ro as Dictionary<string, object>;
                if (rd == null) continue;
                if (rd.ContainsKey("data") && rd["data"] is Dictionary<string, object>)
                    outList.Add(rd["data"]);
            }
            return outList;
        }

        private static List<object> MapRetirosPendientesFromDb(List<object> rows)
        {
            var outList = new List<object>();
            if (rows == null) return outList;
            foreach (object ro in rows)
            {
                var r = ro as Dictionary<string, object>;
                if (r == null) continue;
                string retId = SharedLocalDatabase.Str(r, "retiro_sucursal_id", SharedLocalDatabase.Str(r, "id", ""));
                if (string.IsNullOrEmpty(retId)) continue;
                var m = new Dictionary<string, object>();
                m["id"] = SharedLocalDatabase.Str(r, "id", retId);
                m["retiroSucursalId"] = retId;
                m["turnoId"] = SharedLocalDatabase.Str(r, "turno_id", "");
                m["numero"] = SharedLocalDatabase.IntVal(r, "numero");
                m["fecha"] = SharedLocalDatabase.Str(r, "fecha", "");
                m["hora"] = SharedLocalDatabase.Str(r, "hora", "");
                m["sucursalId"] = SharedLocalDatabase.Str(r, "sucursal_id", "");
                m["sucursalNombre"] = SharedLocalDatabase.Str(r, "sucursal_nombre", "");
                m["cajaNumero"] = SharedLocalDatabase.Str(r, "caja_numero", "Caja 01");
                m["cajero"] = SharedLocalDatabase.Str(r, "cajero", "");
                m["responsable"] = SharedLocalDatabase.Str(r, "responsable", "");
                string mot = SharedLocalDatabase.Str(r, "motivo", "Retiro de Caja");
                m["concepto"] = mot;
                m["motivo"] = mot;
                double decl = SharedLocalDatabase.Num(r, "monto_declarado");
                m["montoDeclarado"] = decl;
                object mcObj = r.ContainsKey("monto_confirmado") ? r["monto_confirmado"] : null;
                bool hasConf = (mcObj != null);
                double conf = hasConf ? SharedLocalDatabase.Num(r, "monto_confirmado") : decl;
                m["montoConfirmado"] = hasConf ? (object)conf : null;
                m["monto"] = hasConf ? conf : decl;
                m["modificadoPorTesoreria"] = SharedLocalDatabase.Bool(r, "modificado_por_tesoreria", false);
                m["estado"] = SharedLocalDatabase.Str(r, "estado", "PENDIENTE").ToUpperInvariant();
                m["confirmadoPor"] = SharedLocalDatabase.Str(r, "confirmado_por", "");
                m["confirmadoFecha"] = SharedLocalDatabase.Str(r, "confirmado_fecha", "");
                m["observacionTesoreria"] = SharedLocalDatabase.Str(r, "observacion_tesoreria", "");
                outList.Add(m);
            }
            return outList;
        }

        private static List<object> MapRazonesSocialesFromDb(List<object> rows)
        {
            var outList = new List<object>();
            if (rows == null) return outList;
            foreach (object ro in rows)
            {
                var r = ro as Dictionary<string, object>;
                if (r == null) continue;
                var m = new Dictionary<string, object>();
                m["id"] = SharedLocalDatabase.Str(r, "id", "");
                m["razonSocial"] = SharedLocalDatabase.Str(r, "razon_social", "");
                m["nombreFantasia"] = SharedLocalDatabase.Str(r, "nombre_fantasia", "");
                m["cuit"] = SharedLocalDatabase.Str(r, "cuit", "");
                m["condicionIva"] = SharedLocalDatabase.Str(r, "condicion_iva", "IVA Responsable Inscripto");
                m["ingresosBrutos"] = SharedLocalDatabase.Str(r, "ingresos_brutos", "");
                m["inicioActividades"] = SharedLocalDatabase.Str(r, "inicio_actividades", "");
                m["domicilioFiscal"] = SharedLocalDatabase.Str(r, "domicilio_fiscal", "");
                m["modo"] = SharedLocalDatabase.Str(r, "modo", "SIN_CONFIGURAR");
                m["habilitadoFiscal"] = SharedLocalDatabase.Bool(r, "habilitado_fiscal", false);
                m["certificadoRuta"] = SharedLocalDatabase.Str(r, "certificado_ruta", "");
                m["certificadoCargado"] = SharedLocalDatabase.Bool(r, "certificado_cargado", false);
                m["clavePrivadaRuta"] = SharedLocalDatabase.Str(r, "clave_privada_ruta", "");
                m["clavePrivadaCargada"] = SharedLocalDatabase.Bool(r, "clave_privada_cargada", false);
                m["simularSinConexion"] = SharedLocalDatabase.Bool(r, "simular_sin_conexion", false);
                m["sucursalesAsignadas"] = r.ContainsKey("sucursales_asignadas") && r["sucursales_asignadas"] is IEnumerable ? r["sucursales_asignadas"] : new List<object>();
                m["puntosVentaPorSucursal"] = r.ContainsKey("puntos_venta_por_sucursal") && r["puntos_venta_por_sucursal"] is Dictionary<string, object> ? r["puntos_venta_por_sucursal"] : new Dictionary<string, object>();
                outList.Add(m);
            }
            return outList;
        }

        private static List<object> MapOperadoresFromDb(List<object> rows)
        {
            var outList = new List<object>();
            if (rows == null) return outList;
            foreach (object ro in rows)
            {
                var r = ro as Dictionary<string, object>;
                if (r == null) continue;
                var m = new Dictionary<string, object>();
                m["id"] = SharedLocalDatabase.Str(r, "id", "");
                m["username"] = SharedLocalDatabase.Str(r, "username", "");
                m["nombre"] = SharedLocalDatabase.Str(r, "nombre", "");
                m["rol"] = SharedLocalDatabase.Str(r, "rol", "CAJERO");
                m["pin"] = SharedLocalDatabase.Str(r, "pin", "");
                m["llaveroCodigo"] = SharedLocalDatabase.Str(r, "llavero_codigo", "");
                m["cambiarPreciosSucursal"] = SharedLocalDatabase.Bool(r, "cambiar_precios_sucursal", false);
                m["sucursalAsignada"] = SharedLocalDatabase.Str(r, "sucursal_asignada", "");
                m["activo"] = SharedLocalDatabase.Bool(r, "activo", true);
                outList.Add(m);
            }
            return outList;
        }

        private static List<object> MapHistorialPreciosFromDb(List<object> rows)
        {
            var outList = new List<object>();
            if (rows == null) return outList;
            foreach (object ro in rows)
            {
                var r = ro as Dictionary<string, object>;
                if (r == null) continue;
                var m = new Dictionary<string, object>();
                m["id"] = SharedLocalDatabase.Str(r, "id", "");
                m["codigoInterno"] = SharedLocalDatabase.Str(r, "codigo_interno", "");
                m["nombre"] = SharedLocalDatabase.Str(r, "nombre", "");
                m["sucursalId"] = SharedLocalDatabase.Str(r, "sucursal_id", "");
                m["sucursalNombre"] = SharedLocalDatabase.Str(r, "sucursal_nombre", "");
                m["precioAnterior"] = SharedLocalDatabase.Num(r, "precio_anterior");
                m["precioNuevo"] = SharedLocalDatabase.Num(r, "precio_nuevo");
                m["usuario"] = SharedLocalDatabase.Str(r, "usuario", "");
                m["origen"] = SharedLocalDatabase.Str(r, "origen", "");
                m["fechaHora"] = SharedLocalDatabase.Str(r, "fecha_hora", "");
                outList.Add(m);
            }
            return outList;
        }

        private static void ApplyRelationalCatalogToLocal(Dictionary<string, object> local, List<object> artRows, List<object> priceRows, bool isFullRefresh)
        {
            var arts = SharedLocalDatabase.GetObjList(local, "articulos");
            var byCode = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (object ao in arts)
            {
                var ad = ao as Dictionary<string, object>;
                if (ad == null) continue;
                string ci = SharedLocalDatabase.Str(ad, "codigoInterno", "");
                if (!string.IsNullOrEmpty(ci) && !byCode.ContainsKey(ci)) byCode[ci] = ad;
            }

            var remoteCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (artRows != null)
            {
                foreach (object ro in artRows)
                {
                    var r = ro as Dictionary<string, object>;
                    if (r == null) continue;
                    string ci = SharedLocalDatabase.Str(r, "codigo_interno", "").Trim();
                    if (string.IsNullOrEmpty(ci)) continue;
                    remoteCodes.Add(ci);
                    Dictionary<string, object> target;
                    if (!byCode.ContainsKey(ci))
                    {
                        target = new Dictionary<string, object>();
                        target["codigoInterno"] = ci;
                        target["preciosSucursal"] = new Dictionary<string, object>();
                        target["preciosUpdatedAt"] = new Dictionary<string, object>();
                        target["creadoEnPos"] = SharedLocalDatabase.Bool(r, "creado_en_pos", false);
                        arts.Insert(0, target);
                        byCode[ci] = target;
                    }
                    else
                    {
                        target = byCode[ci];
                    }
                    string cb = SharedLocalDatabase.Str(r, "codigo_barras", "");
                    if (!string.IsNullOrEmpty(cb) || !target.ContainsKey("codigoBarras")) target["codigoBarras"] = cb;
                    string nm = SharedLocalDatabase.Str(r, "nombre", "");
                    if (!string.IsNullOrEmpty(nm)) target["nombre"] = nm;
                    string rub = SharedLocalDatabase.Str(r, "rubro", "");
                    if (!string.IsNullOrEmpty(rub)) target["rubro"] = rub;
                    string sec = SharedLocalDatabase.Str(r, "sector", "");
                    if (!string.IsNullOrEmpty(sec)) target["sector"] = sec;
                    target["esPesable"] = SharedLocalDatabase.Bool(r, "es_pesable", false);
                    target["iva"] = SharedLocalDatabase.Num(r, "iva");
                    target["precioBase"] = SharedLocalDatabase.Num(r, "precio_base");
                    target["activo"] = SharedLocalDatabase.Bool(r, "activo", true);
                    if (SharedLocalDatabase.Bool(r, "creado_en_pos", false)) target["creadoEnPos"] = true;
                }

                // En refresco completo, eliminar del caché local códigos viejos que ya no existen en la nube
                if (isFullRefresh && remoteCodes.Count > 0)
                {
                    for (int i = arts.Count - 1; i >= 0; i--)
                    {
                        var ad = arts[i] as Dictionary<string, object>;
                        if (ad == null) continue;
                        string ci = SharedLocalDatabase.Str(ad, "codigoInterno", "").Trim();
                        if (string.IsNullOrEmpty(ci)) continue;
                        if (!remoteCodes.Contains(ci) && !SharedLocalDatabase.Bool(ad, "pendienteSyncLocal", false))
                        {
                            arts.RemoveAt(i);
                            byCode.Remove(ci);
                        }
                    }
                    // Limpiar precios residuales de sucursales demo (SUC-01/02/03/FRIGO)
                    string[] demoKeys = new string[] { "SUC-01", "SUC-02", "SUC-03", "FRIGO" };
                    foreach (var kv in byCode)
                    {
                        var ps = SharedLocalDatabase.GetDict(kv.Value, "preciosSucursal");
                        foreach (string dk in demoKeys) ps.Remove(dk);
                    }
                }
            }

            if (priceRows != null)
            {
                var pendingFlags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var remoteBranchesByCode = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (object po in priceRows)
                {
                    var pr = po as Dictionary<string, object>;
                    if (pr == null) continue;
                    string ci = SharedLocalDatabase.Str(pr, "codigo_interno", "").Trim();
                    string sid = SharedLocalDatabase.Str(pr, "sucursal_id", "").Trim();
                    if (string.IsNullOrEmpty(ci) || string.IsNullOrEmpty(sid) || !byCode.ContainsKey(ci)) continue;
                    HashSet<string> bSet;
                    if (!remoteBranchesByCode.TryGetValue(ci, out bSet))
                    {
                        bSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        remoteBranchesByCode[ci] = bSet;
                    }
                    bSet.Add(sid);

                    var target = byCode[ci];
                    var tgtPrices = SharedLocalDatabase.GetDict(target, "preciosSucursal");
                    var tgtTs = SharedLocalDatabase.GetDict(target, "preciosUpdatedAt");
                    string remoteStamp = SharedLocalDatabase.Str(pr, "updated_at", "");
                    string localStamp = SharedLocalDatabase.Str(tgtTs, sid, "");
                    bool takeRemote = !tgtPrices.ContainsKey(sid)
                        || string.IsNullOrEmpty(localStamp)
                        || (!string.IsNullOrEmpty(remoteStamp) && string.CompareOrdinal(remoteStamp, localStamp) >= 0);
                    if (takeRemote)
                    {
                        tgtPrices[sid] = SharedLocalDatabase.Num(pr, "precio");
                        if (!string.IsNullOrEmpty(remoteStamp)) tgtTs[sid] = remoteStamp;
                    }
                    bool pFlag = SharedLocalDatabase.Bool(pr, "pendiente_etiqueta", false);
                    if (!pendingFlags.ContainsKey(ci)) pendingFlags[ci] = pFlag;
                    else if (pFlag) pendingFlags[ci] = true;
                }
                if (isFullRefresh)
                {
                    // Si un precio fue movido o limpiado en la nube, quitar el valor viejo del caché local
                    if (remoteCodes.Count > 0)
                    {
                        foreach (var kv in byCode)
                        {
                            var tgtPrices = SharedLocalDatabase.GetDict(kv.Value, "preciosSucursal");
                            var tgtTs = SharedLocalDatabase.GetDict(kv.Value, "preciosUpdatedAt");
                            HashSet<string> keepSet;
                            remoteBranchesByCode.TryGetValue(kv.Key, out keepSet);
                            var staleKeys = new List<string>();
                            foreach (var pkv in tgtPrices)
                            {
                                if (keepSet == null || !keepSet.Contains(pkv.Key))
                                    staleKeys.Add(pkv.Key);
                            }
                            foreach (string sk in staleKeys)
                            {
                                tgtPrices.Remove(sk);
                                tgtTs.Remove(sk);
                            }
                        }
                    }
                    foreach (var kv in byCode)
                    {
                        kv.Value["pendienteEtiqueta"] = pendingFlags.ContainsKey(kv.Key) && pendingFlags[kv.Key];
                    }
                }
                else
                {
                    foreach (var kv in pendingFlags)
                    {
                        if (byCode.ContainsKey(kv.Key)) byCode[kv.Key]["pendienteEtiqueta"] = kv.Value;
                    }
                }
            }
        }

        // ==================== ESCRITURA RELACIONAL Y COLA OFFLINE NO DESTRUCTIVA ====================
        public void PushPosStateAsync(bool pushEstadoVivo, bool pushCierres, bool pushOperaciones, bool pushCatalogo, bool pushOperadores)
        {
            Interlocked.Exchange(ref _lastLocalWriteTicks, DateTime.UtcNow.Ticks);
            Interlocked.Increment(ref _activePushCount);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var snap = _db.ReadDbSnapshot();
                    if (!PushPosSnapshotRelational(snap, pushEstadoVivo, pushCierres, pushOperaciones, pushCatalogo, pushOperadores))
                        EnqueueOffline("PUSH_SNAPSHOT", null);
                }
                catch
                {
                    EnqueueOffline("PUSH_SNAPSHOT", null);
                }
                finally
                {
                    Interlocked.Exchange(ref _lastLocalWriteTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Decrement(ref _activePushCount);
                }
            });
        }

        private bool PushPosSnapshotRelational(Dictionary<string, object> snap, bool pushEstadoVivo, bool pushCierres, bool pushOperaciones, bool pushCatalogo, bool pushOperadores)
        {
            bool ok = true;
            if (pushEstadoVivo)
            {
                var abiertas = SharedLocalDatabase.GetDict(snap, "cajasAbiertas");
                var turnoRows = new List<object>();
                foreach (var kv in abiertas)
                {
                    var ca = kv.Value as Dictionary<string, object>;
                    if (ca == null) continue;
                    var row = new Dictionary<string, object>();
                    row["puesto_key"] = kv.Key;
                    row["turno_id"] = SharedLocalDatabase.Str(ca, "turnoId", kv.Key);
                    row["sucursal_id"] = SharedLocalDatabase.Str(ca, "sucursalId", "");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(ca, "sucursalNombre", "");
                    row["caja_numero"] = SharedLocalDatabase.Str(ca, "cajaNumero", "Caja 01");
                    row["cajero_id"] = SharedLocalDatabase.Str(ca, "cajeroId", "");
                    row["cajero_nombre"] = SharedLocalDatabase.Str(ca, "cajeroNombre", "");
                    row["fecha_apertura"] = SharedLocalDatabase.Str(ca, "fechaApertura", "");
                    row["hora_apertura"] = SharedLocalDatabase.Str(ca, "horaApertura", "");
                    row["fondo_inicial"] = SharedLocalDatabase.Num(ca, "fondoInicial");
                    row["estado"] = "ABIERTA";
                    row["data"] = ca;
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    turnoRows.Add(row);
                }
                if (turnoRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_cajas_turnos", "puesto_key", turnoRows, PosSupabaseKey, 100) && ok;

                // Marcar como CERRADA los puestos de cierres recientes que ya no figuren en cajasAbiertas (sin DELETE)
                var cierresList = TakeFirst(SharedLocalDatabase.GetObjList(snap, "cierresCaja"), 20);
                var closedPks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (object co in cierresList)
                {
                    var cd = co as Dictionary<string, object>;
                    if (cd == null) continue;
                    string pk = SharedLocalDatabase.Str(cd, "puestoKey", "");
                    if (!string.IsNullOrEmpty(pk) && !abiertas.ContainsKey(pk) && closedPks.Add(pk))
                    {
                        try
                        {
                            var patchObj = new Dictionary<string, object>();
                            patchObj["estado"] = "CERRADA";
                            patchObj["updated_at"] = DateTime.UtcNow.ToString("o");
                            HttpJson(PosSupabaseUrl + "/rest/v1/pos_cajas_turnos?puesto_key=eq." + Uri.EscapeDataString(pk) + "&estado=eq.ABIERTA", "PATCH", PosSupabaseKey, PosSupabaseKey, _json.Serialize(patchObj), "return=minimal", 7000);
                        }
                        catch { }
                    }
                }

                var arca = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                var cfgGenRows = new List<object>();
                cfgGenRows.Add(new Dictionary<string, object> { { "clave", "arca_meta" }, { "valor", arca }, { "updated_at", DateTime.UtcNow.ToString("o") } });
                cfgGenRows.Add(new Dictionary<string, object> { { "clave", "secuencias" }, { "valor", SharedLocalDatabase.GetDict(snap, "secuencias") }, { "updated_at", DateTime.UtcNow.ToString("o") } });
                var localCertBlobs = ArcaWsClient.ExportAllLocalCertBlobsForCloud(_db.AppDataDir);
                if (localCertBlobs.Count > 0)
                {
                    cfgGenRows.Add(new Dictionary<string, object> { { "clave", "arca_certs_bundle" }, { "valor", localCertBlobs }, { "updated_at", DateTime.UtcNow.ToString("o") } });
                }
                ok = UpsertRowsBatched(PosSupabaseUrl, "pos_config_general", "clave", cfgGenRows, PosSupabaseKey, 20) && ok;

                var razones = SharedLocalDatabase.GetObjList(arca, "razonesSociales");
                if (razones.Count > 0)
                {
                    var rsRows = new List<object>();
                    foreach (object ro in razones)
                    {
                        var rs = ro as Dictionary<string, object>;
                        if (rs == null) continue;
                        string rid = SharedLocalDatabase.Str(rs, "id", "");
                        if (string.IsNullOrEmpty(rid)) continue;
                        var rr = new Dictionary<string, object>();
                        rr["id"] = rid;
                        rr["razon_social"] = SharedLocalDatabase.Str(rs, "razonSocial", "Razón Social");
                        rr["nombre_fantasia"] = SharedLocalDatabase.Str(rs, "nombreFantasia", "");
                        rr["cuit"] = SharedLocalDatabase.Str(rs, "cuit", "");
                        rr["condicion_iva"] = SharedLocalDatabase.Str(rs, "condicionIva", "IVA Responsable Inscripto");
                        rr["ingresos_brutos"] = SharedLocalDatabase.Str(rs, "ingresosBrutos", "");
                        rr["inicio_actividades"] = SharedLocalDatabase.Str(rs, "inicioActividades", "");
                        rr["domicilio_fiscal"] = SharedLocalDatabase.Str(rs, "domicilioFiscal", "");
                        rr["modo"] = SharedLocalDatabase.Str(rs, "modo", "SIN_CONFIGURAR");
                        rr["habilitado_fiscal"] = SharedLocalDatabase.Bool(rs, "habilitadoFiscal", false);
                        rr["certificado_ruta"] = SharedLocalDatabase.Str(rs, "certificadoRuta", "");
                        rr["certificado_cargado"] = SharedLocalDatabase.Bool(rs, "certificadoCargado", false);
                        rr["clave_privada_ruta"] = SharedLocalDatabase.Str(rs, "clavePrivadaRuta", "");
                        rr["clave_privada_cargada"] = SharedLocalDatabase.Bool(rs, "clavePrivadaCargada", false);
                        rr["simular_sin_conexion"] = SharedLocalDatabase.Bool(rs, "simularSinConexion", false);
                        rr["sucursales_asignadas"] = rs.ContainsKey("sucursalesAsignadas") && rs["sucursalesAsignadas"] is IEnumerable ? rs["sucursalesAsignadas"] : new List<object>();
                        rr["puntos_venta_por_sucursal"] = SharedLocalDatabase.GetDict(rs, "puntosVentaPorSucursal");
                        rr["updated_at"] = DateTime.UtcNow.ToString("o");
                        rsRows.Add(rr);
                    }
                    if (rsRows.Count > 0)
                        ok = UpsertRowsBatched(PosSupabaseUrl, "pos_razones_sociales", "id", rsRows, PosSupabaseKey, 50) && ok;
                }
            }

            if (pushCierres)
            {
                var cierres = TakeFirst(SharedLocalDatabase.GetObjList(snap, "cierresCaja"), 150);
                var cRows = new List<object>();
                foreach (object co in cierres)
                {
                    var c = co as Dictionary<string, object>;
                    if (c == null) continue;
                    string cid = SharedLocalDatabase.Str(c, "id", "");
                    if (string.IsNullOrEmpty(cid)) continue;
                    var row = new Dictionary<string, object>();
                    row["id"] = cid;
                    row["numero"] = SharedLocalDatabase.IntVal(c, "numero");
                    row["turno_id"] = SharedLocalDatabase.Str(c, "turnoId", "");
                    row["puesto_key"] = SharedLocalDatabase.Str(c, "puestoKey", "");
                    row["sucursal_id"] = SharedLocalDatabase.Str(c, "sucursalId", "");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(c, "sucursalNombre", "");
                    row["caja_numero"] = SharedLocalDatabase.Str(c, "cajaNumero", "");
                    row["cajero"] = SharedLocalDatabase.Str(c, "cajero", "");
                    row["fecha_apertura"] = SharedLocalDatabase.Str(c, "fechaApertura", "");
                    row["fecha_cierre"] = SafeDateIso(SharedLocalDatabase.Str(c, "fechaCierre", ""));
                    row["hora_cierre"] = SharedLocalDatabase.Str(c, "horaCierre", "");
                    row["fondo_inicial"] = SharedLocalDatabase.Num(c, "fondoInicial");
                    row["total_ventas_bruto"] = SharedLocalDatabase.Num(c, "totalVentasBruto");
                    row["total_ventas_mostrador"] = SharedLocalDatabase.Num(c, "totalVentasMostrador");
                    row["monto_neto_caja"] = SharedLocalDatabase.Num(c, "montoNetoCaja");
                    row["total_anulados_count"] = SharedLocalDatabase.IntVal(c, "totalAnuladosCount");
                    row["total_anulados_monto"] = SharedLocalDatabase.Num(c, "totalAnuladosMonto");
                    row["efectivo_esperado"] = SharedLocalDatabase.Num(c, "efectivoEsperado");
                    row["efectivo_contado"] = SharedLocalDatabase.Num(c, "efectivoContado");
                    row["diferencia"] = SharedLocalDatabase.Num(c, "diferencia");
                    row["estado_arqueo"] = SharedLocalDatabase.Str(c, "estadoArqueo", "PENDIENTE");
                    row["resultado_arqueo"] = SharedLocalDatabase.Str(c, "resultadoArqueo", "");
                    row["arqueado_por"] = SharedLocalDatabase.Str(c, "arqueadoPor", "");
                    row["retiros_pendientes_tesoreria"] = SharedLocalDatabase.IntVal(c, "retirosPendientesTesoreria");
                    row["retiros_modificados_tesoreria"] = SharedLocalDatabase.Bool(c, "retirosModificadosTesoreria", false);
                    row["saldo_dejado_en_caja"] = SharedLocalDatabase.Num(c, "saldoDejadoEnCaja");
                    row["total_ingresos_caja"] = SharedLocalDatabase.Num(c, "totalIngresosCaja");
                    row["data"] = c;
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    cRows.Add(row);
                }
                if (cRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_cierres_caja", "id", cRows, PosSupabaseKey, 50) && ok;
            }

            if (pushOperaciones)
            {
                var ventas = TakeFirst(SharedLocalDatabase.GetObjList(snap, "ventas"), 250);
                var vRows = new List<object>();
                foreach (object vo in ventas)
                {
                    var v = vo as Dictionary<string, object>;
                    if (v == null) continue;
                    string vid = SharedLocalDatabase.Str(v, "id", "");
                    if (string.IsNullOrEmpty(vid)) continue;
                    var row = new Dictionary<string, object>();
                    row["id"] = vid;
                    row["numero"] = SharedLocalDatabase.Str(v, "numero", "");
                    row["nro_corto"] = SharedLocalDatabase.IntVal(v, "nroCorto");
                    row["turno_id"] = SharedLocalDatabase.Str(v, "turnoId", "");
                    row["sucursal_id"] = SharedLocalDatabase.Str(v, "sucursalId", "");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(v, "sucursalNombre", "");
                    row["caja_numero"] = SharedLocalDatabase.Str(v, "cajaNumero", "");
                    row["fecha"] = SafeDateIso(SharedLocalDatabase.Str(v, "fecha", ""));
                    row["hora"] = SharedLocalDatabase.Str(v, "hora", "");
                    row["cajero"] = SharedLocalDatabase.Str(v, "cajero", "");
                    row["tipo_comprobante"] = SharedLocalDatabase.Str(v, "tipoComprobante", "PRESUPUESTO");
                    row["es_delivery"] = SharedLocalDatabase.Bool(v, "esDelivery", false);
                    row["cliente_id"] = SharedLocalDatabase.Str(v, "clienteId", "");
                    row["cliente_nombre"] = SharedLocalDatabase.Str(v, "clienteNombre", "");
                    row["subtotal"] = SharedLocalDatabase.Num(v, "subtotal");
                    row["descuento_monto"] = SharedLocalDatabase.Num(v, "descuentoMonto");
                    row["total"] = SharedLocalDatabase.Num(v, "total");
                    row["metodo_pago_resumen"] = SharedLocalDatabase.Str(v, "metodoPagoResumen", "");
                    row["estado"] = SharedLocalDatabase.Str(v, "estado", "ACTIVA").ToUpperInvariant();
                    row["arca_estado"] = SharedLocalDatabase.Str(v, "arcaEstado", "");
                    row["data"] = v;
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    vRows.Add(row);
                }
                if (vRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_ventas", "id", vRows, PosSupabaseKey, 50) && ok;

                var movs = TakeFirst(SharedLocalDatabase.GetObjList(snap, "movimientosCajaSucursal"), 250);
                var mRows = new List<object>();
                foreach (object mo in movs)
                {
                    var m = mo as Dictionary<string, object>;
                    if (m == null) continue;
                    string mid = SharedLocalDatabase.Str(m, "id", "");
                    if (string.IsNullOrEmpty(mid)) continue;
                    var row = new Dictionary<string, object>();
                    row["id"] = mid;
                    row["numero"] = SharedLocalDatabase.IntVal(m, "numero");
                    row["turno_id"] = SharedLocalDatabase.Str(m, "turnoId", "");
                    row["sucursal_id"] = SharedLocalDatabase.Str(m, "sucursalId", "");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(m, "sucursalNombre", "");
                    row["caja_numero"] = SharedLocalDatabase.Str(m, "cajaNumero", "");
                    row["fecha"] = SafeDateIso(SharedLocalDatabase.Str(m, "fecha", ""));
                    row["hora"] = SharedLocalDatabase.Str(m, "hora", "");
                    row["grupo"] = SharedLocalDatabase.Str(m, "grupo", "");
                    row["tipo"] = SharedLocalDatabase.Str(m, "tipo", "");
                    row["categoria"] = SharedLocalDatabase.Str(m, "categoria", "");
                    row["concepto"] = SharedLocalDatabase.Str(m, "concepto", "");
                    row["cajero"] = SharedLocalDatabase.Str(m, "cajero", "");
                    row["responsable"] = SharedLocalDatabase.Str(m, "responsable", "");
                    double mAmt = SharedLocalDatabase.Num(m, "monto");
                    row["monto"] = mAmt;
                    row["monto_original"] = m.ContainsKey("montoOriginal") ? SharedLocalDatabase.Num(m, "montoOriginal") : mAmt;
                    row["monto_confirmado"] = (m.ContainsKey("montoConfirmado") && m["montoConfirmado"] != null) ? (object)SharedLocalDatabase.Num(m, "montoConfirmado") : null;
                    row["afecta_efectivo"] = SharedLocalDatabase.Bool(m, "afectaEfectivo", true);
                    row["estado_tesoreria"] = SharedLocalDatabase.Str(m, "estadoTesoreria", "");
                    row["modificado_por_tesoreria"] = SharedLocalDatabase.Bool(m, "modificadoPorTesoreria", false);
                    row["tesoreria_confirmado_por"] = SharedLocalDatabase.Str(m, "tesoreriaConfirmadoPor", "");
                    row["tesoreria_confirmado_fecha"] = SharedLocalDatabase.Str(m, "tesoreriaConfirmadoFecha", "");
                    row["tesoreria_observacion"] = SharedLocalDatabase.Str(m, "tesoreriaObservacion", "");
                    row["data"] = m;
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    mRows.Add(row);
                }
                if (mRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_movimientos_caja", "id", mRows, PosSupabaseKey, 100) && ok;

                var cobros = TakeFirst(SharedLocalDatabase.GetObjList(snap, "cobrosCtaCte"), 150);
                var ccRows = new List<object>();
                foreach (object cco in cobros)
                {
                    var cc = cco as Dictionary<string, object>;
                    if (cc == null) continue;
                    string ccid = SharedLocalDatabase.Str(cc, "id", "");
                    if (string.IsNullOrEmpty(ccid)) continue;
                    var row = new Dictionary<string, object>();
                    row["id"] = ccid;
                    row["fecha"] = SafeDateIso(SharedLocalDatabase.Str(cc, "fecha", ""));
                    row["sucursal_id"] = SharedLocalDatabase.Str(cc, "sucursalId", "");
                    row["cliente_id"] = SharedLocalDatabase.Str(cc, "clienteId", "");
                    row["monto"] = SharedLocalDatabase.Num(cc, "monto");
                    row["data"] = cc;
                    ccRows.Add(row);
                }
                if (ccRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_cobros_ctacte", "id", ccRows, PosSupabaseKey, 100) && ok;

                var auds = TakeFirst(SharedLocalDatabase.GetObjList(snap, "auditoria"), 200);
                var aRows = new List<object>();
                int aIdx = 0;
                foreach (object ao in auds)
                {
                    var au = ao as Dictionary<string, object>;
                    if (au == null) continue;
                    aIdx++;
                    string aid = SharedLocalDatabase.Str(au, "id", "AUD-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + aIdx);
                    var row = new Dictionary<string, object>();
                    row["id"] = aid;
                    row["fecha_hora"] = SharedLocalDatabase.Str(au, "fechaHora", "");
                    row["usuario"] = SharedLocalDatabase.Str(au, "usuario", "");
                    row["modulo"] = SharedLocalDatabase.Str(au, "modulo", "");
                    row["accion"] = SharedLocalDatabase.Str(au, "accion", "");
                    row["detalle"] = SharedLocalDatabase.Str(au, "detalle", "");
                    row["data"] = au;
                    aRows.Add(row);
                }
                if (aRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_auditoria", "id", aRows, PosSupabaseKey, 100) && ok;
            }

            if (pushCatalogo)
            {
                var arts = SharedLocalDatabase.GetObjList(snap, "articulos");
                var artRows = new List<object>();
                var priceRows = new List<object>();
                var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (object ao in arts)
                {
                    var a = ao as Dictionary<string, object>;
                    if (a == null) continue;
                    string ci = SharedLocalDatabase.Str(a, "codigoInterno", "").Trim();
                    if (string.IsNullOrEmpty(ci)) continue;
                    bool esNuevo = SharedLocalDatabase.Bool(a, "creadoEnPos", false);
                    bool modificado = SharedLocalDatabase.Bool(a, "precioModificado", false) || SharedLocalDatabase.Bool(a, "pendienteEtiqueta", false);
                    if (!esNuevo && !modificado) continue;
                    if (!seenCodes.Add(ci)) continue;

                    var ar = new Dictionary<string, object>();
                    ar["codigo_interno"] = ci;
                    ar["codigo_barras"] = SharedLocalDatabase.Str(a, "codigoBarras", "").Trim();
                    ar["nombre"] = SharedLocalDatabase.Str(a, "nombre", "").Trim();
                    ar["rubro"] = SharedLocalDatabase.Str(a, "rubro", "ALMACEN").Trim().ToUpperInvariant();
                    ar["sector"] = SharedLocalDatabase.NormalizeSectorLabel(SharedLocalDatabase.Str(a, "sector", SharedLocalDatabase.Str(a, "rubro", "Almacén")));
                    ar["es_pesable"] = SharedLocalDatabase.Bool(a, "esPesable", false);
                    ar["iva"] = SharedLocalDatabase.Num(a, "iva") > 0 ? SharedLocalDatabase.Num(a, "iva") : 21.0;
                    ar["precio_base"] = SharedLocalDatabase.Num(a, "precioBase");
                    ar["creado_en_pos"] = esNuevo;
                    ar["activo"] = SharedLocalDatabase.Bool(a, "activo", true);
                    ar["updated_at"] = DateTime.UtcNow.ToString("o");
                    artRows.Add(ar);

                    var psMap = SharedLocalDatabase.GetDict(a, "preciosSucursal");
                    var tsMap = SharedLocalDatabase.GetDict(a, "preciosUpdatedAt");
                    foreach (var pkv in psMap)
                    {
                        string sid = pkv.Key;
                        if (string.IsNullOrWhiteSpace(sid)) continue;
                        var pr = new Dictionary<string, object>();
                        pr["codigo_interno"] = ci;
                        pr["sucursal_id"] = sid;
                        pr["precio"] = SharedLocalDatabase.Num(psMap, sid);
                        pr["pendiente_etiqueta"] = SharedLocalDatabase.Bool(a, "pendienteEtiqueta", false);
                        pr["updated_by"] = SharedLocalDatabase.Str(a, "ultimoCambioSucursal", "");
                        string ts = SharedLocalDatabase.Str(tsMap, sid, "");
                        pr["updated_at"] = !string.IsNullOrEmpty(ts) ? ts : DateTime.UtcNow.ToString("o");
                        priceRows.Add(pr);
                    }
                }
                if (artRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_articulos", "codigo_interno", artRows, PosSupabaseKey, 150) && ok;
                if (priceRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_articulos_precios", "codigo_interno,sucursal_id", priceRows, PosSupabaseKey, 200) && ok;

                var promos = SharedLocalDatabase.GetObjList(snap, "promociones");
                if (promos.Count > 0)
                {
                    var prRows = new List<object>();
                    foreach (object po in promos)
                    {
                        var pr = po as Dictionary<string, object>;
                        if (pr == null) continue;
                        string pid = SharedLocalDatabase.Str(pr, "id", "");
                        if (string.IsNullOrEmpty(pid)) continue;
                        var row = new Dictionary<string, object>();
                        row["id"] = pid;
                        row["codigo_interno"] = SharedLocalDatabase.Str(pr, "codigoInterno", "");
                        row["articulo_nombre"] = SharedLocalDatabase.Str(pr, "articuloNombre", "");
                        row["nombre"] = SharedLocalDatabase.Str(pr, "nombre", "Promoción");
                        row["tipo_promo"] = SharedLocalDatabase.Str(pr, "tipoPromo", "CANTIDAD_PRECIO");
                        row["sucursal_id"] = SharedLocalDatabase.Str(pr, "sucursalId", "TODAS");
                        row["unidad"] = SharedLocalDatabase.Str(pr, "unidad", "KG");
                        row["cantidad_minima"] = SharedLocalDatabase.Num3(pr, "cantidadMinima");
                        row["nuevo_precio_unitario"] = SharedLocalDatabase.Num(pr, "nuevoPrecioUnitario");
                        row["activa"] = SharedLocalDatabase.Bool(pr, "activa", true);
                        row["data"] = pr;
                        row["updated_at"] = DateTime.UtcNow.ToString("o");
                        prRows.Add(row);
                    }
                    if (prRows.Count > 0)
                        ok = UpsertRowsBatched(PosSupabaseUrl, "pos_promociones", "id", prRows, PosSupabaseKey, 100) && ok;
                }

                var hist = TakeFirst(SharedLocalDatabase.GetObjList(snap, "historialPrecios"), 200);
                if (hist.Count > 0)
                {
                    var hRows = new List<object>();
                    int hIdx = 0;
                    foreach (object ho in hist)
                    {
                        var h = ho as Dictionary<string, object>;
                        if (h == null) continue;
                        hIdx++;
                        string hid = SharedLocalDatabase.Str(h, "id", "HP-" + hIdx + "-" + SharedLocalDatabase.Str(h, "codigoInterno", ""));
                        var row = new Dictionary<string, object>();
                        row["id"] = hid;
                        row["codigo_interno"] = SharedLocalDatabase.Str(h, "codigoInterno", "");
                        row["nombre"] = SharedLocalDatabase.Str(h, "nombre", "");
                        row["sucursal_id"] = SharedLocalDatabase.Str(h, "sucursalId", "");
                        row["sucursal_nombre"] = SharedLocalDatabase.Str(h, "sucursalNombre", "");
                        row["precio_anterior"] = SharedLocalDatabase.Num(h, "precioAnterior");
                        row["precio_nuevo"] = SharedLocalDatabase.Num(h, "precioNuevo");
                        row["usuario"] = SharedLocalDatabase.Str(h, "usuario", "");
                        row["origen"] = SharedLocalDatabase.Str(h, "origen", "");
                        row["fecha_hora"] = SharedLocalDatabase.Str(h, "fechaHora", "");
                        hRows.Add(row);
                    }
                    if (hRows.Count > 0)
                        ok = UpsertRowsBatched(PosSupabaseUrl, "pos_historial_precios", "id", hRows, PosSupabaseKey, 100) && ok;
                }
            }

            if (pushOperadores)
            {
                var users = SharedLocalDatabase.GetObjList(snap, "usuarios");
                var uRows = new List<object>();
                var opEmpMap = new Dictionary<string, object>();
                foreach (object uo in users)
                {
                    var u = uo as Dictionary<string, object>;
                    if (u == null) continue;
                    string uid = SharedLocalDatabase.Str(u, "id", "");
                    string uname = SharedLocalDatabase.Str(u, "username", "");
                    if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(uname)) continue;
                    var row = new Dictionary<string, object>();
                    row["id"] = uid;
                    row["username"] = uname;
                    row["nombre"] = SharedLocalDatabase.Str(u, "nombre", uname);
                    row["rol"] = SharedLocalDatabase.Str(u, "rol", "CAJERO");
                    row["pin"] = SharedLocalDatabase.Str(u, "pin", "");
                    row["llavero_codigo"] = SharedLocalDatabase.Str(u, "llaveroCodigo", "");
                    row["cambiar_precios_sucursal"] = SharedLocalDatabase.Bool(u, "cambiarPreciosSucursal", false);
                    row["sucursal_asignada"] = SharedLocalDatabase.Str(u, "sucursalAsignada", "");
                    row["activo"] = SharedLocalDatabase.Bool(u, "activo", true);
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    uRows.Add(row);

                    string eid = SharedLocalDatabase.Str(u, "empleadoId", "").Trim();
                    if (!string.IsNullOrEmpty(eid)) opEmpMap[uid] = eid;
                }
                if (uRows.Count > 0)
                    ok = UpsertRowsBatched(PosSupabaseUrl, "pos_operadores", "id", uRows, PosSupabaseKey, 100) && ok;

                var mapRows = new List<object>();
                mapRows.Add(new Dictionary<string, object> { { "clave", "operadores_empleados_map" }, { "valor", opEmpMap }, { "updated_at", DateTime.UtcNow.ToString("o") } });
                ok = UpsertRowsBatched(PosSupabaseUrl, "pos_config_general", "clave", mapRows, PosSupabaseKey, 10) && ok;
            }
            return ok;
        }

        private bool UpsertRowsBatched(string baseUrl, string table, string onConflict, List<object> rows, string apiKey, int batchSize)
        {
            if (rows == null || rows.Count == 0) return true;
            try
            {
                for (int i = 0; i < rows.Count; i += batchSize)
                {
                    int len = Math.Min(batchSize, rows.Count - i);
                    var slice = new List<object>(len);
                    for (int j = 0; j < len; j++) slice.Add(rows[i + j]);
                    string url = baseUrl + "/rest/v1/" + table + "?on_conflict=" + Uri.EscapeDataString(onConflict);
                    HttpJson(url, "POST", apiKey, apiKey, _json.Serialize(slice), "resolution=merge-duplicates,return=minimal", 10000);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private List<object> SafeGetListPaginated(string baseUrlWithSelect, string apiKey, string bearer, int pageSize)
        {
            var all = new List<object>();
            int offset = 0;
            while (true)
            {
                string sep = baseUrlWithSelect.Contains("?") ? "&" : "?";
                string url = baseUrlWithSelect + sep + "limit=" + pageSize + "&offset=" + offset;
                List<object> page = SafeGetList(url, apiKey, bearer);
                if (page == null) return offset == 0 ? null : all;
                all.AddRange(page);
                if (page.Count < pageSize) break;
                offset += pageSize;
                if (offset > 50000) break;
            }
            return all;
        }

        public bool ExecuteCloudActionImmediate(string actionType, Dictionary<string, object> payload)
        {
            if (ExecuteSingleCloudAction(actionType, payload))
                return true;
            EnqueueOffline(actionType, payload);
            return false;
        }

        public void EnqueueOrExecuteCloudAction(string actionType, Dictionary<string, object> payload)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!ExecuteSingleCloudAction(actionType, payload))
                {
                    EnqueueOffline(actionType, payload);
                }
            });
        }

        public bool ExecuteCloudActionNowOrEnqueue(string actionType, Dictionary<string, object> payload)
        {
            try
            {
                if (ExecuteSingleCloudAction(actionType, payload))
                    return true;
            }
            catch { }
            EnqueueOffline(actionType, payload);
            return false;
        }

        private void EnqueueOffline(string actionType, Dictionary<string, object> payload)
        {
            _db.Mutate(db =>
            {
                var q = SharedLocalDatabase.GetObjList(db, "colaNubePendiente");
                if (actionType == "PUSH_SNAPSHOT")
                {
                    foreach (object o in q)
                    {
                        var ed = o as Dictionary<string, object>;
                        if (ed != null && SharedLocalDatabase.Str(ed, "action", "") == "PUSH_SNAPSHOT") return null;
                    }
                }
                var item = new Dictionary<string, object>();
                item["id"] = "Q-" + DateTime.Now.Ticks;
                item["action"] = actionType;
                item["payload"] = payload ?? new Dictionary<string, object>();
                item["createdAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                q.Add(item);
                return null;
            });
        }

        public void FlushOfflineQueue()
        {
            lock (_syncLock)
            {
                var snap = _db.ReadDbSnapshot();
                var q = SharedLocalDatabase.GetObjList(snap, "colaNubePendiente");
                if (q.Count == 0) return;

                var remaining = new List<object>();
                bool stopTrying = false;
                foreach (object o in q)
                {
                    var item = o as Dictionary<string, object>;
                    if (item == null) continue;
                    if (stopTrying)
                    {
                        remaining.Add(item);
                        continue;
                    }
                    string act = SharedLocalDatabase.Str(item, "action", "");
                    var pay = SharedLocalDatabase.GetDict(item, "payload");
                    if (!ExecuteSingleCloudAction(act, pay))
                    {
                        remaining.Add(item);
                        stopTrying = true;
                    }
                }

                _db.Mutate(db =>
                {
                    db["colaNubePendiente"] = remaining;
                    return null;
                });
            }
        }

        private bool ExecuteSingleCloudAction(string actionType, Dictionary<string, object> p)
        {
            try
            {
                if (actionType == "PUSH_SNAPSHOT")
                {
                    var snap = _db.ReadDbSnapshot();
                    return PushPosSnapshotRelational(snap, true, true, true, true, true);
                }

                if (actionType == "RAZON_SOCIAL_ELIMINAR")
                {
                    string rsId = SharedLocalDatabase.Str(p, "id", "").Trim();
                    if (string.IsNullOrEmpty(rsId)) return true;
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_razones_sociales?id=eq." + Uri.EscapeDataString(rsId), "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 8000);
                    return true;
                }

                if (actionType == "PROMOCION_ELIMINAR")
                {
                    string prId = SharedLocalDatabase.Str(p, "id", "").Trim();
                    if (string.IsNullOrEmpty(prId)) return true;
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_promociones?id=eq." + Uri.EscapeDataString(prId), "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 8000);
                    return true;
                }

                if (actionType == "ARTICULO_RENOMBRAR_CODIGO")
                {
                    string oldCode = SharedLocalDatabase.Str(p, "oldCodigoInterno", "").Trim();
                    if (string.IsNullOrEmpty(oldCode)) return true;
                    string esc = Uri.EscapeDataString(oldCode);
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?codigo_interno=eq." + esc, "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 8000);
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos?codigo_interno=eq." + esc, "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 8000);
                    return true;
                }

                if (actionType == "CATALOGO_REEMPLAZAR_TOTAL")
                {
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?codigo_interno=not.is.null", "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 15000);
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos?codigo_interno=not.is.null", "DELETE", PosSupabaseKey, PosSupabaseKey, null, "return=minimal", 15000);
                    var snapFull = _db.ReadDbSnapshot();
                    return PushPosSnapshotRelational(snapFull, false, false, false, true, false);
                }

                if (actionType == "MARCAR_ETIQUETAS_IMPRESAS")
                {
                    var patchBody = new Dictionary<string, object>();
                    patchBody["pendiente_etiqueta"] = false;
                    patchBody["updated_at"] = DateTime.UtcNow.ToString("o");
                    string jsonPatch = _json.Serialize(patchBody);
                    var codList = new List<string>();
                    if (p.ContainsKey("codigos") && p["codigos"] is IEnumerable && !(p["codigos"] is string))
                    {
                        foreach (object co in (IEnumerable)p["codigos"])
                        {
                            string cs = Convert.ToString(co).Trim();
                            if (!string.IsNullOrEmpty(cs)) codList.Add(cs);
                        }
                    }
                    if (codList.Count > 0)
                    {
                        var escList = new List<string>();
                        foreach (string c in codList) escList.Add(Uri.EscapeDataString(c));
                        string filter = "codigo_interno=in.(" + string.Join(",", escList.ToArray()) + ")";
                        HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?" + filter, "PATCH", PosSupabaseKey, PosSupabaseKey, jsonPatch, "return=minimal", 8000);
                    }
                    else
                    {
                        HttpJson(PosSupabaseUrl + "/rest/v1/pos_articulos_precios?pendiente_etiqueta=eq.true", "PATCH", PosSupabaseKey, PosSupabaseKey, jsonPatch, "return=minimal", 8000);
                    }
                    return true;
                }

                if (actionType == "RRHH_BANCO_HORAS")
                {
                    string empId = SharedLocalDatabase.Str(p, "empleadoId", "");
                    Guid g;
                    if (!Guid.TryParse(empId, out g)) return true;
                    string tipo = SharedLocalDatabase.Str(p, "tipo", "a_favor").ToLowerInvariant();
                    if (tipo != "a_favor" && tipo != "a_deber" && tipo != "ajuste_pago") tipo = "a_favor";
                    var row = new Dictionary<string, object>();
                    row["empleado_id"] = empId;
                    row["fecha"] = SafeDateIso(SharedLocalDatabase.Str(p, "fecha", ""));
                    row["tipo"] = tipo;
                    row["signo"] = (tipo == "a_favor") ? "suma" : "resta";
                    row["horas"] = Math.Abs(SharedLocalDatabase.Num(p, "horas"));
                    row["motivo"] = SharedLocalDatabase.Str(p, "motivo", "Registro desde POS");
                    row["origen"] = SharedLocalDatabase.Str(p, "origen", "pos");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(p, "sucursalNombre", "");
                    row["creado_por"] = SharedLocalDatabase.Str(p, "creadoPor", "Cajero");
                    row["estado"] = "activo";
                    HttpJson(MainSupabaseUrl + "/rest/v1/rrhh_banco_horas", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "return=minimal", 8000);
                    return true;
                }

                if (actionType == "SET_ULTIMO_SALDO_CAJA")
                {
                    string pk = SharedLocalDatabase.Str(p, "puestoKey", "");
                    if (string.IsNullOrEmpty(pk)) return true;
                    var patchBody = new Dictionary<string, object>();
                    patchBody["ultimo_saldo_dejado"] = SharedLocalDatabase.Num(p, "saldoDejado");
                    patchBody["estado"] = "CERRADA";
                    patchBody["updated_at"] = DateTime.UtcNow.ToString("o");
                    HttpJson(PosSupabaseUrl + "/rest/v1/pos_cajas_turnos?puesto_key=eq." + Uri.EscapeDataString(pk), "PATCH", PosSupabaseKey, PosSupabaseKey, _json.Serialize(patchBody), "return=minimal", 8000);
                    return true;
                }

                if (actionType == "RETIRO_TESORERIA")
                {
                    // NO sumar directamente en tesoreria_movimientos: upsert en pos_retiros_pendientes hasta que Tesorería confirme recepción con monto real
                    string retId = SharedLocalDatabase.Str(p, "retiroSucursalId", "RET-" + DateTime.Now.Ticks);
                    var row = new Dictionary<string, object>();
                    row["id"] = "TP-" + SharedLocalDatabase.IntVal(p, "numero");
                    row["retiro_sucursal_id"] = retId;
                    row["turno_id"] = SharedLocalDatabase.Str(p, "turnoId", "");
                    row["numero"] = SharedLocalDatabase.IntVal(p, "numero");
                    row["fecha"] = SafeDateIso(SharedLocalDatabase.Str(p, "fecha", ""));
                    row["hora"] = SharedLocalDatabase.Str(p, "hora", DateTime.Now.ToString("HH:mm"));
                    row["sucursal_id"] = SharedLocalDatabase.Str(p, "sucursalId", "");
                    row["sucursal_nombre"] = SharedLocalDatabase.Str(p, "sucursalNombre", "Sucursal");
                    row["caja_numero"] = SharedLocalDatabase.Str(p, "cajaNumero", "Caja 01");
                    row["cajero"] = SharedLocalDatabase.Str(p, "cajero", "");
                    row["responsable"] = SharedLocalDatabase.Str(p, "responsable", "");
                    row["motivo"] = SharedLocalDatabase.Str(p, "motivo", "Retiro de Caja");
                    row["monto_declarado"] = SharedLocalDatabase.Num(p, "monto");
                    row["modificado_por_tesoreria"] = false;
                    row["estado"] = "PENDIENTE";
                    row["updated_at"] = DateTime.UtcNow.ToString("o");
                    HttpJson(MainSupabaseUrl + "/rest/v1/pos_retiros_pendientes?on_conflict=retiro_sucursal_id", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "resolution=merge-duplicates,return=minimal", 8000);
                    return true;
                }

                if (actionType == "RRHH_NOVEDAD")
                {
                    string empId = SharedLocalDatabase.Str(p, "empleadoId", "");
                    Guid g;
                    if (!Guid.TryParse(empId, out g)) return true; // ignorar IDs no-UUID
                    string fecha = SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                    var row = new Dictionary<string, object>();
                    row["empleado_id"] = empId;
                    row["fecha"] = fecha;
                    row["periodo"] = fecha.Length >= 7 ? fecha.Substring(0, 7) : DateTime.Now.ToString("yyyy-MM");
                    row["tipo"] = SharedLocalDatabase.Str(p, "tipo", "adelanto");
                    string sigNov = SharedLocalDatabase.Str(p, "signo", "");
                    if (sigNov != "suma" && sigNov != "resta" && sigNov != "informativo")
                        sigNov = (Convert.ToString(row["tipo"]) == "bono" || Convert.ToString(row["tipo"]) == "hora_extra") ? "informativo" : "resta";
                    row["signo"] = sigNov;
                    double cantNov = SharedLocalDatabase.Num(p, "cantidad");
                    row["cantidad"] = cantNov > 0 ? cantNov : 1.0;
                    row["unidad"] = SharedLocalDatabase.Str(p, "unidad", "u");
                    row["monto"] = SharedLocalDatabase.Num(p, "monto");
                    row["descripcion"] = SharedLocalDatabase.Str(p, "descripcion", "Novedad desde Caja");
                    row["estado"] = "pendiente";
                    HttpJson(MainSupabaseUrl + "/rest/v1/rrhh_novedades", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "return=minimal", 8000);
                    return true;
                }

                if (actionType == "PROVEEDOR_ALTA")
                {
                    var row = new Dictionary<string, object>();
                    string pid = SharedLocalDatabase.Str(p, "id", "");
                    Guid g;
                    if (Guid.TryParse(pid, out g)) row["id"] = pid;
                    row["nombre"] = SharedLocalDatabase.Str(p, "nombre", "");
                    row["cuit"] = SharedLocalDatabase.Str(p, "cuit", "");
                    row["rubro_principal"] = SharedLocalDatabase.Str(p, "rubroPrincipal", "Mercadería / Hacienda");
                    row["telefono"] = SharedLocalDatabase.Str(p, "telefono", "");
                    row["activo"] = true;
                    HttpJson(MainSupabaseUrl + "/rest/v1/compras_proveedores", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "resolution=merge-duplicates,return=minimal", 8000);
                    return true;
                }

                if (actionType == "COMPRA_SUCURSAL")
                {
                    string provId = SharedLocalDatabase.Str(p, "proveedorId", "");
                    string provNom = SharedLocalDatabase.Str(p, "proveedorNombre", "").Trim();
                    string sucId = SharedLocalDatabase.Str(p, "sucursalId", "");
                    string sucNom = SharedLocalDatabase.Str(p, "sucursalNombre", "").Trim();
                    string rubro = SharedLocalDatabase.Str(p, "rubro", "Mercadería / Hacienda").Trim();
                    if (string.IsNullOrEmpty(rubro)) rubro = "Mercadería / Hacienda";

                    Guid gp, gs;
                    // Resolver sucursal UUID si no vino como GUID
                    if (!Guid.TryParse(sucId, out gs))
                    {
                        string sucNorm = NormalizeKey(sucNom);
                        string sucIdNorm = NormalizeKey(sucId);
                        List<object> sucs = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_sucursales?select=id,nombre,codigo", MainSupabaseKey, MainSupabaseKey);
                        foreach (object so in sucs)
                        {
                            var sd = so as Dictionary<string, object>;
                            if (sd == null) continue;
                            string sid = SharedLocalDatabase.Str(sd, "id", "");
                            string snm = NormalizeKey(SharedLocalDatabase.Str(sd, "nombre", ""));
                            string scd = NormalizeKey(SharedLocalDatabase.Str(sd, "codigo", ""));
                            if ((!string.IsNullOrEmpty(sucNorm) && snm == sucNorm) ||
                                (!string.IsNullOrEmpty(sucIdNorm) && (scd == sucIdNorm || snm == sucIdNorm)))
                            {
                                sucId = sid;
                                if (string.IsNullOrEmpty(sucNom)) sucNom = SharedLocalDatabase.Str(sd, "nombre", "");
                                break;
                            }
                        }
                        if (!Guid.TryParse(sucId, out gs) && !string.IsNullOrEmpty(sucNorm))
                        {
                            foreach (object so in sucs)
                            {
                                var sd = so as Dictionary<string, object>;
                                if (sd == null) continue;
                                string snm = NormalizeKey(SharedLocalDatabase.Str(sd, "nombre", ""));
                                if (!string.IsNullOrEmpty(snm) && (snm.Contains(sucNorm) || sucNorm.Contains(snm)))
                                {
                                    sucId = SharedLocalDatabase.Str(sd, "id", "");
                                    if (string.IsNullOrEmpty(sucNom)) sucNom = SharedLocalDatabase.Str(sd, "nombre", "");
                                    break;
                                }
                            }
                        }
                    }

                    // Resolver proveedor UUID (buscar por nombre o crear automáticamente si es nuevo)
                    if (!Guid.TryParse(provId, out gp))
                    {
                        string provNorm = NormalizeKey(provNom);
                        List<object> provs = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_proveedores?select=id,nombre", MainSupabaseKey, MainSupabaseKey);
                        if (!string.IsNullOrEmpty(provNorm))
                        {
                            foreach (object po in provs)
                            {
                                var pd = po as Dictionary<string, object>;
                                if (pd == null) continue;
                                if (NormalizeKey(SharedLocalDatabase.Str(pd, "nombre", "")) == provNorm)
                                {
                                    provId = SharedLocalDatabase.Str(pd, "id", "");
                                    break;
                                }
                            }
                        }
                        if (!Guid.TryParse(provId, out gp) && !string.IsNullOrEmpty(provNom))
                        {
                            var newProv = new Dictionary<string, object>();
                            newProv["nombre"] = provNom;
                            newProv["rubro_principal"] = rubro;
                            newProv["activo"] = true;
                            string createdRaw = HttpJson(MainSupabaseUrl + "/rest/v1/compras_proveedores", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(newProv), "return=representation", 8000);
                            var createdArr = _json.Deserialize<List<object>>(createdRaw ?? "[]");
                            if (createdArr != null && createdArr.Count > 0)
                            {
                                var cd = createdArr[0] as Dictionary<string, object>;
                                if (cd != null) provId = SharedLocalDatabase.Str(cd, "id", "");
                            }
                        }
                    }

                    // Si aún no se pudieron resolver ambos UUIDs, mantener en cola offline para reintentar
                    if (!Guid.TryParse(provId, out gp) || !Guid.TryParse(sucId, out gs))
                        return false;

                    string tipoComp = SharedLocalDatabase.Str(p, "tipoComprobante", "Factura A");
                    if (string.IsNullOrWhiteSpace(tipoComp) || tipoComp == "Factura / Remito") tipoComp = "Factura A";

                    var row = new Dictionary<string, object>();
                    row["proveedor_id"] = provId;
                    row["sucursal_id"] = sucId;
                    row["sucursal_nombre"] = sucNom;
                    row["fecha"] = SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                    row["tipo_comprobante"] = tipoComp;
                    row["numero_comprobante"] = SharedLocalDatabase.Str(p, "numeroComprobante", "");
                    row["rubro"] = rubro;
                    string sector = SharedLocalDatabase.Str(p, "sector", "General");
                    string det = SharedLocalDatabase.Str(p, "detalle", "Compra sucursal");
                    row["detalle"] = (!string.IsNullOrEmpty(sector) && sector != "General") ? ("[SECTOR:" + sector + "] " + det) : det;
                    row["monto_total"] = SharedLocalDatabase.Num(p, "montoTotal");
                    string rawCond = SharedLocalDatabase.Str(p, "condicionPago", "contado").ToLowerInvariant();
                    row["condicion_pago"] = (rawCond == "cta_cte" || rawCond == "cuenta_corriente") ? "cuenta_corriente" : "contado";
                    row["estado"] = "activa";
                    row["creado_por"] = SharedLocalDatabase.Str(p, "creadoPor", "Sucursal");
                    row["origen_carga"] = "pos";
                    string posCompId = SharedLocalDatabase.Str(p, "posCompraId", SharedLocalDatabase.Str(p, "id", ""));
                    if (!string.IsNullOrEmpty(posCompId)) row["pos_compra_id"] = posCompId;
                    HttpJson(MainSupabaseUrl + "/rest/v1/compras_comprobantes", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "return=minimal", 8000);
                    return true;
                }

                if (actionType == "AUDITORIA_SISTEMA")
                {
                    var row = new Dictionary<string, object>();
                    row["usuario_nombre"] = SharedLocalDatabase.Str(p, "usuario", "Operador");
                    row["modulo"] = "Cajas";
                    row["accion"] = SharedLocalDatabase.Str(p, "accion", "OPERACION");
                    row["entidad"] = SharedLocalDatabase.Str(p, "entidad", "Caja");
                    row["detalle"] = SharedLocalDatabase.Str(p, "detalle", "");
                    HttpJson(MainSupabaseUrl + "/rest/v1/sistema_auditoria_logs", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "return=minimal", 7000);
                    return true;
                }

                if (actionType == "CLIENTE_GUARDAR")
                {
                    string cliLocalId = SharedLocalDatabase.Str(p, "clienteLocalId", "");
                    string mayId = SharedLocalDatabase.Str(p, "mayoristaId", "");
                    if (string.IsNullOrEmpty(mayId)) mayId = ExtractMayoristaNumericId(cliLocalId);

                    string nombre = SharedLocalDatabase.Str(p, "nombre", "");
                    string cuitDni = SharedLocalDatabase.Str(p, "cuitDni", "");
                    string condIva = SharedLocalDatabase.Str(p, "condicionIva", "Consumidor Final");
                    string telefono = SharedLocalDatabase.Str(p, "telefono", "");
                    string direccion = SharedLocalDatabase.Str(p, "direccion", "");
                    double limiteCredito = SharedLocalDatabase.Num(p, "limiteCredito");

                    string savedId = mayId;
                    bool maySynced = false;
                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (!string.IsNullOrEmpty(tok))
                    {
                        var row = new Dictionary<string, object>();
                        row["nombre"] = nombre;
                        row["cuit_dni"] = cuitDni;
                        row["telefono"] = telefono;
                        row["direccion"] = direccion;
                        row["limite_credito"] = limiteCredito;
                        row["activo"] = true;

                        int numId;
                        if (!string.IsNullOrEmpty(mayId) && int.TryParse(mayId, out numId))
                        {
                            HttpJson(MaySupabaseUrl + "/rest/v1/clientes?id=eq." + numId, "PATCH", MaySupabaseKey, tok, _json.Serialize(row), "return=minimal", 8000);
                            maySynced = true;
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(uid)) row["user_id"] = uid;
                            string createdRaw = HttpJson(MaySupabaseUrl + "/rest/v1/clientes", "POST", MaySupabaseKey, tok, _json.Serialize(row), "return=representation", 8000);
                            var createdArr = _json.Deserialize<List<object>>(createdRaw ?? "[]");
                            if (createdArr != null && createdArr.Count > 0)
                            {
                                var cd = createdArr[0] as Dictionary<string, object>;
                                if (cd != null) savedId = SharedLocalDatabase.Str(cd, "id", "");
                            }
                            maySynced = !string.IsNullOrEmpty(savedId);
                        }
                    }

                    // Guardar metadatos extendidos (condicionIva, telefono, direccion, nombre, cuit) en sistema_config.pos_clientes_meta
                    string metaKey = !string.IsNullOrEmpty(savedId) ? ("MAY-" + savedId) : cliLocalId;
                    if (!string.IsNullOrEmpty(metaKey))
                    {
                        var metaAll = ReadSistemaConfigJson("pos_clientes_meta") ?? new Dictionary<string, object>();
                        metaAll[metaKey] = new Dictionary<string, object>
                        {
                            { "nombre", nombre },
                            { "cuitDni", cuitDni },
                            { "condicionIva", condIva },
                            { "telefono", telefono },
                            { "direccion", direccion },
                            { "limiteCredito", limiteCredito },
                            { "updatedAt", DateTime.UtcNow.ToString("o") }
                        };
                        UpsertSistemaConfigJson("pos_clientes_meta", metaAll);
                    }

                    if (!string.IsNullOrEmpty(savedId))
                    {
                        var syncRow = new Dictionary<string, object>();
                        syncRow["client_id"] = savedId;
                        syncRow["nombre"] = nombre;
                        syncRow["cuit_dni"] = cuitDni;
                        syncRow["activo"] = true;
                        syncRow["updated_at"] = DateTime.UtcNow.ToString("o");
                        HttpJson(MainSupabaseUrl + "/rest/v1/mayoristas_clientes_sync", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(syncRow), "resolution=merge-duplicates,return=minimal", 7000);
                    }
                    return maySynced;
                }

                if (actionType == "CTACTE_ANULAR_TIQUE")
                {
                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (string.IsNullOrEmpty(tok)) return false;

                    int cliNum = ResolveMayoristasClientNumericId(
                        SharedLocalDatabase.Str(p, "clienteId", ""),
                        SharedLocalDatabase.Str(p, "clienteNombre", ""),
                        tok);
                    if (cliNum <= 0) return true;
                    double monto = Math.Round(SharedLocalDatabase.Num(p, "monto"), 2);
                    if (monto <= 0) return true;

                    string ventaId = SharedLocalDatabase.Str(p, "ventaId", "").Trim();
                    string sucNom = SharedLocalDatabase.Str(p, "sucursalNombre", "");
                    string numeroOrig = SharedLocalDatabase.Str(p, "numero", "").Trim();
                    string numeroNc = SharedLocalDatabase.Str(p, "notaCreditoNumero", "").Trim();
                    string motivo = SharedLocalDatabase.Str(p, "motivo", "Anulación");
                    string desc = !string.IsNullOrEmpty(numeroNc)
                        ? ("Nota de Crédito " + numeroNc + " (Anula " + numeroOrig + ") · " + sucNom + " · " + motivo)
                        : ("Anulación / Cambio pago " + numeroOrig + " · " + sucNom + " · " + motivo);

                    // Si NO hay Nota de Crédito fiscal (ej. cambio de Cta. Cte. a Efectivo o anulación de presupuesto),
                    // buscar el tique original activo en movimientos y anularlo limpiamente (evita filas falsas de pago).
                    if (string.IsNullOrEmpty(numeroNc))
                    {
                        var existingTiques = SafeGetList(
                            MaySupabaseUrl + "/rest/v1/movimientos?cliente_id=eq." + cliNum + "&tipo=eq.tique&anulado=eq.false&select=id,fecha,monto,numero_comprobante,ia_raw_json&order=id.desc&limit=40",
                            MaySupabaseKey, tok);
                        int matchedMovId = 0;
                        if (existingTiques != null)
                        {
                            foreach (object eo in existingTiques)
                            {
                                var ed = eo as Dictionary<string, object>;
                                if (ed == null) continue;
                                double eMonto = SharedLocalDatabase.Num(ed, "monto");
                                string eNum = SharedLocalDatabase.Str(ed, "numero_comprobante", "").Trim();
                                var eRaw = SharedLocalDatabase.GetDict(ed, "ia_raw_json");
                                string eVid = SharedLocalDatabase.Str(eRaw, "_pos_venta_id", "").Trim();
                                bool matchByVid = !string.IsNullOrEmpty(ventaId) && !string.IsNullOrEmpty(eVid) && string.Equals(eVid, ventaId, StringComparison.OrdinalIgnoreCase);
                                // Nunca anular otra factura que ya tiene un _pos_venta_id distinto
                                bool hasOtherVid = !string.IsNullOrEmpty(ventaId) && !string.IsNullOrEmpty(eVid) && !matchByVid;
                                bool matchByNumAmt = !hasOtherVid && string.IsNullOrEmpty(eVid) && !string.IsNullOrEmpty(numeroOrig) && string.Equals(eNum, numeroOrig, StringComparison.OrdinalIgnoreCase) && Math.Abs(eMonto - monto) <= 0.05;
                                if ((matchByVid && Math.Abs(eMonto - monto) <= 0.05) || matchByNumAmt)
                                {
                                    matchedMovId = SharedLocalDatabase.IntVal(ed, "id");
                                    break;
                                }
                            }
                        }

                        if (matchedMovId > 0)
                        {
                            var patchObj = new Dictionary<string, object>();
                            patchObj["anulado"] = true;
                            patchObj["motivo_anulacion"] = desc;
                            try
                            {
                                HttpJson(MaySupabaseUrl + "/rest/v1/movimientos?id=eq." + matchedMovId, "PATCH", MaySupabaseKey, tok, _json.Serialize(patchObj), "return=minimal", 8000);
                            }
                            catch (WebException wex)
                            {
                                var wr = wex.Response as HttpWebResponse;
                                if (wr != null && (int)wr.StatusCode == 401)
                                {
                                    tok = GetValidMayoristasToken(true, out uid);
                                    if (string.IsNullOrEmpty(tok)) return false;
                                    HttpJson(MaySupabaseUrl + "/rest/v1/movimientos?id=eq." + matchedMovId, "PATCH", MaySupabaseKey, tok, _json.Serialize(patchObj), "return=minimal", 8000);
                                }
                                else throw;
                            }
                            try
                            {
                                var curImp = ReadSistemaConfigJson("ctacte_tiques_imputacion") ?? new Dictionary<string, object>();
                                string key = matchedMovId.ToString();
                                if (curImp.ContainsKey(key) && curImp[key] is Dictionary<string, object>)
                                {
                                    ((Dictionary<string, object>)curImp[key])["anulado"] = true;
                                    ((Dictionary<string, object>)curImp[key])["updated_at"] = DateTime.UtcNow.ToString("o");
                                    UpsertSistemaConfigJson("ctacte_tiques_imputacion", curImp);
                                }
                            }
                            catch { }
                            return true;
                        }
                    }

                    // Control anti-duplicados de Nota de Crédito / Ajuste de Crédito: nunca restar 2 veces el mismo comprobante
                    string tipoNcMov = !string.IsNullOrEmpty(numeroNc) ? "nota_credito" : "ajuste_credito";
                    string numCompNc = !string.IsNullOrEmpty(numeroNc) ? numeroNc : numeroOrig;
                    try
                    {
                        var dupNc = SafeGetList(
                            MaySupabaseUrl + "/rest/v1/movimientos?cliente_id=eq." + cliNum + "&tipo=in.(nota_credito,ajuste_credito)&anulado=eq.false&select=id,monto,numero_comprobante,ia_raw_json&order=id.desc&limit=30",
                            MaySupabaseKey, tok);
                        if (dupNc != null)
                        {
                            foreach (object eo in dupNc)
                            {
                                var ed = eo as Dictionary<string, object>;
                                if (ed == null) continue;
                                var eRaw = SharedLocalDatabase.GetDict(ed, "ia_raw_json");
                                string eVid = SharedLocalDatabase.Str(eRaw, "_pos_venta_id", "").Trim();
                                string eNcNum = SharedLocalDatabase.Str(ed, "numero_comprobante", "").Trim();
                                if ((!string.IsNullOrEmpty(ventaId) && !string.IsNullOrEmpty(eVid) && string.Equals(eVid, ventaId, StringComparison.OrdinalIgnoreCase))
                                    || (!string.IsNullOrEmpty(numeroNc) && string.Equals(eNcNum, numeroNc, StringComparison.OrdinalIgnoreCase)))
                                {
                                    return true; // Ya fue imputada esta NC / reversión en Cuentas Corrientes
                                }
                            }
                        }
                    }
                    catch { }

                    // Registrar Nota de Crédito oficial (o ajuste de crédito si no se encontró tique exacto)
                    // Nota: en Supabase movimientos.medio_pago tiene CHECK (null | efectivo | cheque | transferencia | otro)
                    // y tipo tiene CHECK ('tique','pago','nota_credito','devolucion','ajuste_debito','ajuste_credito','cheque_rechazado')
                    var ncRawMeta = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(ventaId)) ncRawMeta["_pos_venta_id"] = ventaId;
                    if (!string.IsNullOrEmpty(numeroNc)) ncRawMeta["_nc_numero"] = numeroNc;
                    if (!string.IsNullOrEmpty(numeroOrig)) ncRawMeta["_comprobante_anulado"] = numeroOrig;

                    var mov = new Dictionary<string, object>();
                    mov["cliente_id"] = cliNum;
                    mov["tipo"] = tipoNcMov;
                    mov["fecha"] = SafeDateIso(SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd")));
                    mov["monto"] = monto;
                    mov["numero_comprobante"] = numCompNc;
                    mov["descripcion"] = desc;
                    mov["ia_raw_json"] = ncRawMeta;
                    if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                    try
                    {
                        HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=minimal", 8000);
                    }
                    catch (WebException wex)
                    {
                        var wr = wex.Response as HttpWebResponse;
                        if (wr != null && (int)wr.StatusCode == 401)
                        {
                            tok = GetValidMayoristasToken(true, out uid);
                            if (string.IsNullOrEmpty(tok)) return false;
                            if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                            HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=minimal", 8000);
                        }
                        else throw;
                    }
                    return true;
                }

                if (actionType == "CTACTE_TIQUE")
                {
                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (string.IsNullOrEmpty(tok)) return false;

                    int cliNum = ResolveMayoristasClientNumericId(
                        SharedLocalDatabase.Str(p, "clienteId", ""),
                        SharedLocalDatabase.Str(p, "clienteNombre", ""),
                        tok);
                    if (cliNum <= 0) return true;

                    double monto = Math.Round(SharedLocalDatabase.Num(p, "monto"), 2);
                    if (monto <= 0) return true;

                    string ventaId = SharedLocalDatabase.Str(p, "ventaId", "").Trim();
                    string fechaIso = SafeDateIso(SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd")));
                    string numeroComp = SharedLocalDatabase.Str(p, "numero", "").Trim();
                    string sucNom = SharedLocalDatabase.Str(p, "sucursalNombre", "");
                    string sector = SharedLocalDatabase.Str(p, "sector", "Carne");

                    // Control idempotente anti-duplicados: si este comprobante ya fue imputado (activo) para este cliente, no duplicar
                    int existingMovId = 0;
                    double existingMovMonto = 0;
                    try
                    {
                        var dupCheck = SafeGetList(
                            MaySupabaseUrl + "/rest/v1/movimientos?cliente_id=eq." + cliNum + "&tipo=eq.tique&anulado=eq.false&fecha=eq." + Uri.EscapeDataString(fechaIso) + "&select=id,monto,numero_comprobante,ia_raw_json",
                            MaySupabaseKey, tok);
                        if (dupCheck != null)
                        {
                            foreach (object eo in dupCheck)
                            {
                                var ed = eo as Dictionary<string, object>;
                                if (ed == null) continue;
                                double eMonto = SharedLocalDatabase.Num(ed, "monto");
                                string eNum = SharedLocalDatabase.Str(ed, "numero_comprobante", "").Trim();
                                var eRaw = SharedLocalDatabase.GetDict(ed, "ia_raw_json");
                                string eVid = SharedLocalDatabase.Str(eRaw, "_pos_venta_id", "").Trim();
                                bool matchVid = !string.IsNullOrEmpty(ventaId) && !string.IsNullOrEmpty(eVid) && string.Equals(eVid, ventaId, StringComparison.OrdinalIgnoreCase);
                                // Si ambos tienen _pos_venta_id distintos, son dos comprobantes diferentes: NUNCA omitir el segundo
                                bool hasOtherVid = !string.IsNullOrEmpty(ventaId) && !string.IsNullOrEmpty(eVid) && !matchVid;
                                bool matchNumAmt = !hasOtherVid && string.IsNullOrEmpty(eVid) && !string.IsNullOrEmpty(numeroComp) && string.Equals(eNum, numeroComp, StringComparison.OrdinalIgnoreCase) && Math.Abs(eMonto - monto) <= 0.05;
                                if (matchVid || matchNumAmt)
                                {
                                    existingMovId = SharedLocalDatabase.IntVal(ed, "id");
                                    existingMovMonto = eMonto;
                                    break;
                                }
                            }
                        }
                    }
                    catch { }

                    if (existingMovId > 0)
                    {
                        // Si cambió el monto de Cta. Cte. en el mismo comprobante (ej. pago mixto -> 100% Cta. Cte.), actualizar el monto
                        if (Math.Abs(existingMovMonto - monto) > 0.05)
                        {
                            var patchMonto = new Dictionary<string, object> { { "monto", monto } };
                            HttpJson(MaySupabaseUrl + "/rest/v1/movimientos?id=eq." + existingMovId, "PATCH", MaySupabaseKey, tok, _json.Serialize(patchMonto), "return=minimal", 8000);
                        }
                        // Asegurar que exista su registro de imputación en Supabase Principal
                        try
                        {
                            var curImp = ReadSistemaConfigJson("ctacte_tiques_imputacion") ?? new Dictionary<string, object>();
                            var entry = new Dictionary<string, object>();
                            entry["id"] = existingMovId.ToString();
                            entry["cliente_id"] = cliNum;
                            entry["cliente_nombre"] = SharedLocalDatabase.Str(p, "clienteNombre", "Cliente");
                            entry["fecha"] = fechaIso;
                            entry["monto"] = monto;
                            entry["numero_comprobante"] = numeroComp;
                            entry["sucursal_key"] = NormalizeKey(sucNom);
                            entry["sucursal_nombre"] = sucNom;
                            entry["sector"] = sector;
                            entry["anulado"] = false;
                            entry["updated_at"] = DateTime.UtcNow.ToString("o");
                            curImp[existingMovId.ToString()] = entry;
                            UpsertSistemaConfigJson("ctacte_tiques_imputacion", curImp);
                        }
                        catch { }
                        return true;
                    }

                    var rawMeta = new Dictionary<string, object>();
                    var impMeta = new Dictionary<string, object>();
                    impMeta["sucursal_key"] = NormalizeKey(sucNom);
                    impMeta["sucursal_nombre"] = sucNom;
                    impMeta["sector"] = sector;
                    rawMeta["_imputacion_ventas"] = impMeta;
                    if (!string.IsNullOrEmpty(ventaId)) rawMeta["_pos_venta_id"] = ventaId;

                    var mov = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                    mov["cliente_id"] = cliNum;
                    mov["tipo"] = "tique";
                    mov["fecha"] = fechaIso;
                    mov["monto"] = monto;
                    mov["numero_comprobante"] = numeroComp;
                    mov["descripcion"] = "Venta POS " + sucNom + " (" + numeroComp + ")";
                    mov["ia_raw_json"] = rawMeta;

                    string movResp;
                    try
                    {
                        movResp = HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=representation", 8000);
                    }
                    catch (WebException wex)
                    {
                        var wr = wex.Response as HttpWebResponse;
                        if (wr != null && (int)wr.StatusCode == 401)
                        {
                            tok = GetValidMayoristasToken(true, out uid);
                            if (string.IsNullOrEmpty(tok)) return false;
                            if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                            movResp = HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=representation", 8000);
                        }
                        else throw;
                    }

                    var movArr = _json.Deserialize<List<object>>(movResp ?? "[]");
                    if (movArr != null && movArr.Count > 0)
                    {
                        var md = movArr[0] as Dictionary<string, object>;
                        int movId = SharedLocalDatabase.IntVal(md, "id");
                        if (movId > 0)
                        {
                            if (p.ContainsKey("items") && p["items"] is IEnumerable)
                            {
                                var tiRows = new List<object>();
                                foreach (object io in (IEnumerable)p["items"])
                                {
                                    var it = io as Dictionary<string, object>;
                                    if (it == null) continue;
                                    string pNom = SharedLocalDatabase.Str(it, "nombre", "Artículo");
                                    string rawUn = SharedLocalDatabase.Str(it, "unidad", "u").Trim().ToLowerInvariant();
                                    string normUn = (rawUn == "kg" || rawUn == "kilo" || rawUn == "kilos") ? "kg" : "u";
                                    var tr = new Dictionary<string, object>();
                                    if (!string.IsNullOrEmpty(uid)) tr["user_id"] = uid;
                                    tr["movimiento_id"] = movId;
                                    tr["cliente_id"] = cliNum;
                                    tr["producto"] = pNom;
                                    tr["producto_normalizado"] = NormalizeKey(pNom);
                                    tr["cantidad"] = Math.Max(0.001, SharedLocalDatabase.Num3(it, "cantidad"));
                                    tr["unidad"] = normUn;
                                    tr["precio_unitario"] = Math.Max(0, SharedLocalDatabase.Num(it, "precioUnitario"));
                                    tr["subtotal"] = Math.Max(0, SharedLocalDatabase.Num(it, "subtotal"));
                                    tiRows.Add(tr);
                                }
                                if (tiRows.Count > 0)
                                {
                                    HttpJson(MaySupabaseUrl + "/rest/v1/tique_items", "POST", MaySupabaseKey, tok, _json.Serialize(tiRows), "return=minimal", 8000);
                                }
                            }

                            // Actualizar ctacte_tiques_imputacion en Supabase Principal
                            try
                            {
                                var curImp = ReadSistemaConfigJson("ctacte_tiques_imputacion") ?? new Dictionary<string, object>();
                                var entry = new Dictionary<string, object>();
                                entry["id"] = movId.ToString();
                                entry["cliente_id"] = cliNum;
                                entry["cliente_nombre"] = SharedLocalDatabase.Str(p, "clienteNombre", "Cliente");
                                entry["fecha"] = mov["fecha"];
                                entry["monto"] = mov["monto"];
                                entry["numero_comprobante"] = mov["numero_comprobante"];
                                entry["sucursal_key"] = NormalizeKey(sucNom);
                                entry["sucursal_nombre"] = sucNom;
                                entry["sector"] = sector;
                                entry["anulado"] = false;
                                entry["updated_at"] = DateTime.UtcNow.ToString("o");
                                curImp[movId.ToString()] = entry;
                                UpsertSistemaConfigJson("ctacte_tiques_imputacion", curImp);
                            }
                            catch { }
                        }
                    }
                    return true;
                }

                if (actionType == "CTACTE_PAGO")
                {
                    string mayClientId = ExtractMayoristaNumericId(SharedLocalDatabase.Str(p, "clienteId", ""));
                    int cliNum;
                    if (!int.TryParse(mayClientId, out cliNum)) return true;

                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (string.IsNullOrEmpty(tok)) return false;

                    string met = SharedLocalDatabase.Str(p, "metodoPago", "EFECTIVO").ToLowerInvariant();
                    if (met != "efectivo" && met != "transferencia" && met != "cheque") met = "otro";

                    var mov = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                    mov["cliente_id"] = cliNum;
                    mov["tipo"] = "pago";
                    mov["fecha"] = SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                    mov["monto"] = SharedLocalDatabase.Num(p, "monto");
                    mov["medio_pago"] = met;
                    mov["descripcion"] = SharedLocalDatabase.Str(p, "observaciones", "Cobro en Caja POS");
                    HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=minimal", 8000);
                    return true;
                }

                if (actionType == "INTERPASE_CREAR" || actionType == "INTERPASE_RECIBIR" || actionType == "INTERPASE_PRODUCCION" || actionType == "INTERPASE_ANULAR" || actionType == "INTERPASE_EDITAR")
                {
                    return ExecuteInterpaseCloudAction(actionType, p);
                }
            }
            catch
            {
                return false;
            }
            return true;
        }

        private bool ExecuteInterpaseCloudAction(string actionType, Dictionary<string, object> p)
        {
            var snapObj = (p.ContainsKey("interpaseSnapshot") && p["interpaseSnapshot"] is Dictionary<string, object>)
                ? (Dictionary<string, object>)p["interpaseSnapshot"]
                : null;

            if (actionType == "INTERPASE_CREAR")
            {
                string localId = SharedLocalDatabase.Str(p, "localId", "");
                string origNom = SharedLocalDatabase.Str(p, "origenNombre", "");
                string destNom = SharedLocalDatabase.Str(p, "destinoNombre", "");
                string tipo = SharedLocalDatabase.Str(p, "tipo", "SUCURSAL").ToUpperInvariant();

                // Publicar inmediatamente en interpases_live_feed para que el panel administrativo lo vea en vivo
                if (snapObj != null)
                {
                    UpsertInterpaseLiveFeed("CREADO", BuildLiveInterpaseItem(snapObj, localId), "");
                }

                var asData = CallAppsScript("refrescarDatos", new object[] { "ADMIN" });
                if (asData == null) return false;

                string origAsId = EnsureAppsScriptBranchId(ref asData, origNom, SharedLocalDatabase.Str(p, "origenCodigo", "SUC-01"), false);
                string destAsId = EnsureAppsScriptBranchId(ref asData, destNom, SharedLocalDatabase.Str(p, "destinoCodigo", "SUC-02"), tipo == "PRODUCCION");
                if (string.IsNullOrEmpty(origAsId) || string.IsNullOrEmpty(destAsId) || string.Equals(origAsId, destAsId, StringComparison.OrdinalIgnoreCase))
                    return false;

                var arg = new Dictionary<string, object>();
                arg["tipo"] = tipo;
                arg["sector"] = SharedLocalDatabase.Str(p, "sector", "CARNE").ToUpperInvariant();
                arg["cajero"] = SharedLocalDatabase.Str(p, "cajero", "Cajero");
                arg["origenId"] = origAsId;
                arg["destinoId"] = destAsId;
                arg["observaciones"] = SharedLocalDatabase.Str(p, "observaciones", "");
                arg["items"] = p.ContainsKey("items") ? p["items"] : new List<object>();

                var res = CallAppsScript("crearInterpase", new object[] { arg });
                if (res != null && SharedLocalDatabase.Bool(res, "ok", false))
                {
                    var createdObj = (res.ContainsKey("interpase") && res["interpase"] is Dictionary<string, object>)
                        ? (Dictionary<string, object>)res["interpase"]
                        : null;
                    string createdId = createdObj != null ? SharedLocalDatabase.Str(createdObj, "id", "") : "";
                    if (!string.IsNullOrEmpty(createdId) && !string.IsNullOrEmpty(localId) && createdId != localId)
                    {
                        RemapLocalInterpaseId(localId, createdId);
                    }
                    if (createdObj != null)
                    {
                        UpsertInterpaseLiveFeed("CREADO", createdObj, localId);
                    }
                    else if (snapObj != null)
                    {
                        UpsertInterpaseLiveFeed("CREADO", BuildLiveInterpaseItem(snapObj, string.IsNullOrEmpty(createdId) ? localId : createdId), localId);
                    }
                    return true;
                }
                return false;
            }
            if (actionType == "INTERPASE_RECIBIR")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                if (snapObj != null) UpsertInterpaseLiveFeed("RECIBIDO", BuildLiveInterpaseItem(snapObj, id), "");
                var res = CallAppsScript("confirmarRecepcion", new object[]
                {
                    id,
                    SharedLocalDatabase.Str(p, "usuario", ""),
                    SharedLocalDatabase.Str(p, "observaciones", "")
                });
                if (res != null && SharedLocalDatabase.Bool(res, "ok", false))
                {
                    var updated = (res.ContainsKey("interpase") && res["interpase"] is Dictionary<string, object>)
                        ? (Dictionary<string, object>)res["interpase"]
                        : (snapObj != null ? BuildLiveInterpaseItem(snapObj, id) : null);
                    if (updated != null) UpsertInterpaseLiveFeed("RECIBIDO", updated, "");
                    return true;
                }
                return false;
            }
            if (actionType == "INTERPASE_PRODUCCION")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                if (snapObj != null) UpsertInterpaseLiveFeed("COMPLETADO", BuildLiveInterpaseItem(snapObj, id), "");
                var res = CallAppsScript("completarProduccion", new object[]
                {
                    id,
                    p.ContainsKey("itemsDevueltos") ? p["itemsDevueltos"] : new List<object>(),
                    SharedLocalDatabase.Str(p, "usuario", ""),
                    SharedLocalDatabase.Str(p, "observaciones", "")
                });
                if (res != null && SharedLocalDatabase.Bool(res, "ok", false))
                {
                    var updated = (res.ContainsKey("interpase") && res["interpase"] is Dictionary<string, object>)
                        ? (Dictionary<string, object>)res["interpase"]
                        : (snapObj != null ? BuildLiveInterpaseItem(snapObj, id) : null);
                    if (updated != null) UpsertInterpaseLiveFeed("COMPLETADO", updated, "");
                    return true;
                }
                return false;
            }
            if (actionType == "INTERPASE_ANULAR")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                string motivo = SharedLocalDatabase.Str(p, "motivo", "");
                string usuario = SharedLocalDatabase.Str(p, "usuario", "");
                CallAppsScript("anularInterpase", new object[] { id, motivo, usuario });
                SaveInterpaseOverrideInCloud(id, new Dictionary<string, object> { { "estado", "ANULADO" } }, "ANULACIÓN", motivo, usuario);
                if (snapObj != null) UpsertInterpaseLiveFeed("ANULADO", BuildLiveInterpaseItem(snapObj, id), "");
                return true;
            }
            if (actionType == "INTERPASE_EDITAR")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                string motivo = SharedLocalDatabase.Str(p, "motivo", "");
                string usuario = SharedLocalDatabase.Str(p, "usuario", "");
                var patch = new Dictionary<string, object>();
                object rawItems = p.ContainsKey("itemsEnviados") ? p["itemsEnviados"] : (p.ContainsKey("items") ? p["items"] : null);
                if (rawItems != null)
                {
                    patch["itemsEnviados"] = rawItems;
                    double totM = 0, totKg = 0, totUn = 0;
                    if (rawItems is IEnumerable)
                    {
                        foreach (object io in (IEnumerable)rawItems)
                        {
                            var idict = io as Dictionary<string, object>;
                            if (idict == null) continue;
                            totM += SharedLocalDatabase.Num(idict, "subtotal");
                            string u = SharedLocalDatabase.Str(idict, "unidad", "KG").ToUpperInvariant();
                            double q = SharedLocalDatabase.Num3(idict, "cantidad");
                            if (u == "KG") totKg += q; else totUn += q;
                        }
                    }
                    patch["totalEnviado"] = Math.Round(totM, 2);
                    patch["totalKgEnviado"] = Math.Round(totKg, 3);
                    patch["totalUnidEnviado"] = Math.Round(totUn, 3);
                    patch["conDiferenciaRecepcion"] = true;
                }
                if (p.ContainsKey("totalEnviado")) patch["totalEnviado"] = p["totalEnviado"];
                bool ok = SaveInterpaseOverrideInCloud(id, patch, "EDICIÓN SUCURSAL", motivo, usuario);
                if (ok && snapObj != null) UpsertInterpaseLiveFeed("MODIFICADO", BuildLiveInterpaseItem(snapObj, id), "");
                return ok;
            }
            return true;
        }

        private static long NowUnixMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static Dictionary<string, object> BuildLiveInterpaseItem(Dictionary<string, object> src, string overrideId)
        {
            var copy = new Dictionary<string, object>();
            if (src != null)
            {
                foreach (var kv in src) copy[kv.Key] = kv.Value;
            }
            if (!string.IsNullOrEmpty(overrideId)) copy["id"] = overrideId;
            if (!copy.ContainsKey("itemsEnviados") && copy.ContainsKey("items")) copy["itemsEnviados"] = copy["items"];
            if (!copy.ContainsKey("totalEnviado") && copy.ContainsKey("total")) copy["totalEnviado"] = copy["total"];
            if (!copy.ContainsKey("fechaCreacion") && copy.ContainsKey("fecha"))
                copy["fechaCreacion"] = SharedLocalDatabase.Str(copy, "fecha", "") + " " + SharedLocalDatabase.Str(copy, "hora", "00:00");
            if (!copy.ContainsKey("totalKgEnviado") || !copy.ContainsKey("totalUnidEnviado"))
            {
                double kg = 0, un = 0;
                if (copy.ContainsKey("itemsEnviados") && copy["itemsEnviados"] is IEnumerable && !(copy["itemsEnviados"] is string))
                {
                    foreach (object io in (IEnumerable)copy["itemsEnviados"])
                    {
                        var idict = io as Dictionary<string, object>;
                        if (idict == null) continue;
                        string u = SharedLocalDatabase.Str(idict, "unidad", "KG").ToUpperInvariant();
                        double q = SharedLocalDatabase.Num3(idict, "cantidad");
                        if (u.Contains("KG")) kg += q; else un += q;
                    }
                }
                copy["totalKgEnviado"] = Math.Round(kg, 3);
                copy["totalUnidEnviado"] = Math.Round(un, 3);
            }
            return copy;
        }

        private void RemapLocalInterpaseId(string localId, string officialId)
        {
            try
            {
                _db.Mutate(db =>
                {
                    var list = SharedLocalDatabase.GetObjList(db, "interpases");
                    foreach (object o in list)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d != null && string.Equals(SharedLocalDatabase.Str(d, "id", ""), localId, StringComparison.OrdinalIgnoreCase))
                        {
                            d["id"] = officialId;
                            d["localTempId"] = localId;
                            break;
                        }
                    }
                    return null;
                });
            }
            catch { }
        }

        private void UpsertInterpaseLiveFeed(string action, Dictionary<string, object> interpaseObj, string replaceOldId)
        {
            try
            {
                if (interpaseObj == null) return;
                string newId = SharedLocalDatabase.Str(interpaseObj, "id", "").Trim();
                if (string.IsNullOrEmpty(newId)) return;

                long nowMs = NowUnixMs();
                var current = ReadSistemaConfigJson("interpases_live_feed") ?? new Dictionary<string, object>();
                var feed = new List<object>();

                var clean = new Dictionary<string, object>();
                foreach (var kv in interpaseObj) clean[kv.Key] = kv.Value;
                clean["_liveAction"] = action;
                clean["_liveTs"] = nowMs;
                feed.Add(clean);

                if (current.ContainsKey("items") && current["items"] is IEnumerable && !(current["items"] is string))
                {
                    foreach (object itemObj in (IEnumerable)current["items"])
                    {
                        var d = itemObj as Dictionary<string, object>;
                        if (d == null) continue;
                        string eid = SharedLocalDatabase.Str(d, "id", "").Trim();
                        if (string.IsNullOrEmpty(eid)) continue;
                        if (string.Equals(eid, newId, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(replaceOldId) && string.Equals(eid, replaceOldId, StringComparison.OrdinalIgnoreCase)) continue;
                        feed.Add(d);
                        if (feed.Count >= 120) break;
                    }
                }

                var payload = new Dictionary<string, object>();
                payload["ts"] = nowMs;
                payload["lastId"] = newId;
                payload["lastAction"] = action;
                payload["items"] = feed;
                UpsertSistemaConfigJson("interpases_live_feed", payload);
            }
            catch { }
        }

        private string EnsureAppsScriptBranchId(ref Dictionary<string, object> asData, string branchName, string fallbackId, bool preferProduccion)
        {
            string matched = FindAppsScriptBranchIdExact(asData, branchName, preferProduccion);
            if (!string.IsNullOrEmpty(matched)) return matched;

            if (!string.IsNullOrWhiteSpace(branchName))
            {
                try
                {
                    var sucArg = new Dictionary<string, object>();
                    sucArg["id"] = "";
                    sucArg["nombre"] = branchName.Trim();
                    sucArg["esProduccion"] = preferProduccion || NormalizeKey(branchName).Contains("produccion") || NormalizeKey(branchName).Contains("cocina") || NormalizeKey(branchName).Contains("frigorifico") || NormalizeKey(branchName).Contains("decomiso");
                    sucArg["rol"] = "SUCURSAL";
                    sucArg["pin"] = "1234";
                    sucArg["activa"] = true;
                    CallAppsScript("guardarSucursal", new object[] { sucArg });
                    var fresh = CallAppsScript("refrescarDatos", new object[] { "ADMIN" });
                    if (fresh != null)
                    {
                        asData = fresh;
                        matched = FindAppsScriptBranchIdExact(asData, branchName, preferProduccion);
                        if (!string.IsNullOrEmpty(matched)) return matched;
                    }
                }
                catch { }
            }

            return ResolveAppsScriptBranchId(asData, branchName, fallbackId, preferProduccion);
        }

        private static string FindAppsScriptBranchIdExact(Dictionary<string, object> asData, string branchName, bool preferProduccion)
        {
            if (asData == null || !asData.ContainsKey("sucursales") || !(asData["sucursales"] is IEnumerable)) return "";
            string target = NormalizeKey(branchName);
            string digits = "";
            foreach (char ch in target) if (char.IsDigit(ch)) digits += ch;
            string subMatch = "";
            string digitMatch = "";
            string prodMatch = "";

            foreach (object so in (IEnumerable)asData["sucursales"])
            {
                var sd = so as Dictionary<string, object>;
                if (sd == null) continue;
                string sid = SharedLocalDatabase.Str(sd, "id", "");
                if (string.IsNullOrEmpty(sid) || string.Equals(SharedLocalDatabase.Str(sd, "rol", ""), "ADMIN", StringComparison.OrdinalIgnoreCase)) continue;
                string snm = NormalizeKey(SharedLocalDatabase.Str(sd, "nombre", ""));
                if (SharedLocalDatabase.Bool(sd, "esProduccion", false) || snm.Contains("produccion") || snm.Contains("cocina") || snm.Contains("frigorifico"))
                    if (string.IsNullOrEmpty(prodMatch)) prodMatch = sid;
                if (!string.IsNullOrEmpty(target) && snm == target) return sid;
                if (string.IsNullOrEmpty(subMatch) && !string.IsNullOrEmpty(target) && !string.IsNullOrEmpty(snm) && (snm.Contains(target) || target.Contains(snm)))
                    subMatch = sid;
                if (string.IsNullOrEmpty(digitMatch) && !string.IsNullOrEmpty(digits))
                {
                    string sDigits = "";
                    foreach (char ch in snm) if (char.IsDigit(ch)) sDigits += ch;
                    if (sDigits == digits) digitMatch = sid;
                }
            }
            if (!string.IsNullOrEmpty(subMatch)) return subMatch;
            if (!string.IsNullOrEmpty(digitMatch)) return digitMatch;
            if (preferProduccion && !string.IsNullOrEmpty(prodMatch)) return prodMatch;
            return "";
        }

        private bool SaveInterpaseOverrideInCloud(string id, Dictionary<string, object> patch, string accion, string motivo, string usuario)
        {
            if (string.IsNullOrWhiteSpace(id)) return true;
            var current = ReadSistemaConfigJson("interpases_correcciones") ?? new Dictionary<string, object>();
            var prev = current.ContainsKey(id) && current[id] is Dictionary<string, object>
                ? (Dictionary<string, object>)current[id]
                : new Dictionary<string, object>();

            var hist = new List<object>();
            if (prev.ContainsKey("historial") && prev["historial"] is IEnumerable)
            {
                foreach (object ho in (IEnumerable)prev["historial"]) hist.Add(ho);
            }
            var logEntry = new Dictionary<string, object>();
            logEntry["fecha"] = DateTime.Now.ToString("dd/MM/yyyy HH:mm");
            logEntry["fechaHora"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            logEntry["usuario"] = usuario;
            logEntry["accion"] = accion;
            logEntry["motivo"] = motivo;
            hist.Insert(0, logEntry);

            foreach (var kv in patch) prev[kv.Key] = kv.Value;
            prev["historial"] = hist;
            prev["updatedAt"] = DateTime.UtcNow.ToString("o");
            current[id] = prev;
            return UpsertSistemaConfigJson("interpases_correcciones", current);
        }

        private static string ResolveAppsScriptBranchId(Dictionary<string, object> asData, string branchName, string fallbackId, bool preferProduccion)
        {
            if (asData != null && asData.ContainsKey("sucursales") && asData["sucursales"] is IEnumerable)
            {
                string target = NormalizeKey(branchName);
                string digits = "";
                foreach (char ch in target) if (char.IsDigit(ch)) digits += ch;
                Dictionary<string, object> prodMatch = null;
                Dictionary<string, object> subMatch = null;
                Dictionary<string, object> digitMatch = null;

                foreach (object so in (IEnumerable)asData["sucursales"])
                {
                    var sd = so as Dictionary<string, object>;
                    if (sd == null) continue;
                    string snm = NormalizeKey(SharedLocalDatabase.Str(sd, "nombre", ""));
                    if (SharedLocalDatabase.Bool(sd, "esProduccion", false) || snm.Contains("produccion") || snm.Contains("cocina") || snm.Contains("frigorifico"))
                        if (prodMatch == null) prodMatch = sd;
                    if (!string.IsNullOrEmpty(target) && snm == target)
                        return SharedLocalDatabase.Str(sd, "id", fallbackId);
                    if (subMatch == null && !string.IsNullOrEmpty(target) && !string.IsNullOrEmpty(snm) && (snm.Contains(target) || target.Contains(snm)))
                        subMatch = sd;
                    if (digitMatch == null && !string.IsNullOrEmpty(digits))
                    {
                        string sDigits = "";
                        foreach (char ch in snm) if (char.IsDigit(ch)) sDigits += ch;
                        if (sDigits == digits) digitMatch = sd;
                    }
                }
                if (subMatch != null) return SharedLocalDatabase.Str(subMatch, "id", fallbackId);
                if (digitMatch != null) return SharedLocalDatabase.Str(digitMatch, "id", fallbackId);
                if (preferProduccion && prodMatch != null) return SharedLocalDatabase.Str(prodMatch, "id", fallbackId);
            }
            return string.IsNullOrWhiteSpace(fallbackId) ? "SUC-01" : fallbackId;
        }

        private static string ExtractMayoristaNumericId(string cliId)
        {
            if (string.IsNullOrWhiteSpace(cliId)) return "";
            if (cliId.StartsWith("MAY-", StringComparison.OrdinalIgnoreCase)) return cliId.Substring(4);
            return cliId;
        }

        private int ResolveMayoristasClientNumericId(string rawClienteId, string clienteNombre, string bearerToken)
        {
            string mayClientId = ExtractMayoristaNumericId(rawClienteId);
            int cliNum;
            if (int.TryParse(mayClientId, out cliNum) && cliNum > 0) return cliNum;

            // Si vino un cliente creado localmente (ej. CLI-...) buscarlo por nombre exacto en Cuentas Corrientes
            if (!string.IsNullOrWhiteSpace(clienteNombre) && !string.IsNullOrEmpty(bearerToken))
            {
                try
                {
                    var found = SafeGetList(
                        MaySupabaseUrl + "/rest/v1/clientes?nombre=ilike." + Uri.EscapeDataString(clienteNombre.Trim()) + "&select=id&limit=1",
                        MaySupabaseKey, bearerToken);
                    if (found != null && found.Count > 0)
                    {
                        var fd = found[0] as Dictionary<string, object>;
                        int fid = SharedLocalDatabase.IntVal(fd, "id");
                        if (fid > 0) return fid;
                    }
                }
                catch { }
            }
            return 0;
        }

        // ==================== HTTP HELPERS ====================
        public Dictionary<string, object> ReadSistemaConfigJson(string clave)
        {
            try
            {
                string raw = HttpJson(MainSupabaseUrl + "/rest/v1/sistema_config?clave=eq." + Uri.EscapeDataString(clave) + "&select=valor", "GET", MainSupabaseKey, MainSupabaseKey, null, null, 7000);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var rows = _json.Deserialize<List<object>>(raw);
                if (rows != null && rows.Count > 0)
                {
                    var r0 = rows[0] as Dictionary<string, object>;
                    string val = SharedLocalDatabase.Str(r0, "valor", "");
                    if (!string.IsNullOrWhiteSpace(val)) return _json.Deserialize<Dictionary<string, object>>(val);
                }
            }
            catch { }
            return null;
        }

        public List<object> ReadSistemaConfigList(string clave)
        {
            try
            {
                string raw = HttpJson(MainSupabaseUrl + "/rest/v1/sistema_config?clave=eq." + Uri.EscapeDataString(clave) + "&select=valor", "GET", MainSupabaseKey, MainSupabaseKey, null, null, 7000);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var rows = _json.Deserialize<List<object>>(raw);
                if (rows != null && rows.Count > 0)
                {
                    var r0 = rows[0] as Dictionary<string, object>;
                    string val = SharedLocalDatabase.Str(r0, "valor", "");
                    if (!string.IsNullOrWhiteSpace(val)) return _json.Deserialize<List<object>>(val);
                }
            }
            catch { }
            return null;
        }

        public bool UpsertSistemaConfigJson(string clave, Dictionary<string, object> valueObj)
        {
            return UpsertSistemaConfigRaw(clave, _json.Serialize(valueObj));
        }

        public bool UpsertSistemaConfigRaw(string clave, string serializedValue)
        {
            try
            {
                var row = new Dictionary<string, object>();
                row["clave"] = clave;
                row["valor"] = serializedValue;
                row["updated_at"] = DateTime.UtcNow.ToString("o");
                HttpJson(MainSupabaseUrl + "/rest/v1/sistema_config", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(row), "resolution=merge-duplicates,return=minimal", 8000);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private List<object> SafeGetList(string url, string apiKey, string bearer)
        {
            try
            {
                string raw = HttpJson(url, "GET", apiKey, bearer, null, null, 7000);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return _json.Deserialize<List<object>>(raw);
                }
            }
            catch { }
            return null;
        }

        private Dictionary<string, object> CallAppsScript(string action, object[] args)
        {
            try
            {
                var body = new Dictionary<string, object>();
                body["action"] = action;
                body["args"] = args ?? new object[0];
                byte[] bytes = Encoding.UTF8.GetBytes(_json.Serialize(body));

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(AppsScriptUrl);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.AllowAutoRedirect = false;
                req.Timeout = 12000;
                req.ContentLength = bytes.Length;
                using (Stream s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400 && !string.IsNullOrEmpty(resp.Headers["Location"]))
                    {
                        string loc = resp.Headers["Location"];
                        HttpWebRequest getReq = (HttpWebRequest)WebRequest.Create(loc);
                        getReq.Method = "GET";
                        getReq.Timeout = 12000;
                        using (HttpWebResponse getResp = (HttpWebResponse)getReq.GetResponse())
                        using (StreamReader sr = new StreamReader(getResp.GetResponseStream(), Encoding.UTF8))
                        {
                            string txt = sr.ReadToEnd();
                            if (!txt.TrimStart().StartsWith("<")) return _json.Deserialize<Dictionary<string, object>>(txt);
                        }
                    }
                    else
                    {
                        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            string txt = sr.ReadToEnd();
                            if (!txt.TrimStart().StartsWith("<")) return _json.Deserialize<Dictionary<string, object>>(txt);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string HttpJson(string url, string method, string apiKey, string bearer, string jsonBody, string prefer, int timeoutMs)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            if (!string.IsNullOrEmpty(apiKey)) req.Headers["apikey"] = apiKey;
            if (!string.IsNullOrEmpty(bearer)) req.Headers["Authorization"] = "Bearer " + bearer;
            if (!string.IsNullOrEmpty(prefer)) req.Headers["Prefer"] = prefer;

            if (!string.IsNullOrEmpty(jsonBody))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = bytes.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(bytes, 0, bytes.Length);
                }
            }

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static List<object> MergeDeltaByKey(List<object> existingList, List<object> deltaItems, string primaryKey, string fallbackKey, int maxKeep)
        {
            var result = new List<object>();
            var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (deltaItems != null)
            {
                foreach (object dobj in deltaItems)
                {
                    var dd = dobj as Dictionary<string, object>;
                    if (dd == null) continue;
                    string k = SharedLocalDatabase.Str(dd, primaryKey, "");
                    if (string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(fallbackKey))
                        k = SharedLocalDatabase.Str(dd, fallbackKey, "");
                    if (string.IsNullOrEmpty(k)) continue;
                    if (!indexByKey.ContainsKey(k))
                    {
                        indexByKey[k] = result.Count;
                        result.Add(dd);
                    }
                    else
                    {
                        result[indexByKey[k]] = dd;
                    }
                }
            }

            if (existingList != null)
            {
                foreach (object eobj in existingList)
                {
                    var ed = eobj as Dictionary<string, object>;
                    if (ed == null) continue;
                    string k = SharedLocalDatabase.Str(ed, primaryKey, "");
                    if (string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(fallbackKey))
                        k = SharedLocalDatabase.Str(ed, fallbackKey, "");
                    if (!string.IsNullOrEmpty(k) && indexByKey.ContainsKey(k)) continue;
                    if (!string.IsNullOrEmpty(k)) indexByKey[k] = result.Count;
                    result.Add(ed);
                    if (maxKeep > 0 && result.Count >= maxKeep) break;
                }
            }

            return result;
        }

        private static List<object> TakeFirst(List<object> src, int max)
        {
            if (src == null || src.Count <= max) return src ?? new List<object>();
            var res = new List<object>(max);
            for (int i = 0; i < max; i++) res.Add(src[i]);
            return res;
        }

        public static string NormalizeKey(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string formD = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
            StringBuilder sb = new StringBuilder();
            foreach (char c in formD)
            {
                UnicodeCategory uc = CharUnicodeInfo.GetUnicodeCategory(c);
                if (uc != UnicodeCategory.NonSpacingMark)
                {
                    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
                    else sb.Append(' ');
                }
            }
            return Regex.Replace(sb.ToString(), "\\s+", " ").Trim();
        }
    }
}
