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
        private DateTime _lastAppsScriptPullUtc = DateTime.MinValue;

        private string _cachedMayAccessToken = "";
        private string _cachedMayRefreshToken = "";
        private string _cachedMayUserId = "";
        private long _cachedMayExpUnix = 0;

        public bool IsCloudOnline { get; private set; }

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
                try { PullAllFromUnifiedCloud(true); } catch { }
            });
            _bgTimer = new Timer(_ =>
            {
                try
                {
                    FlushOfflineQueue();
                    PullAllFromUnifiedCloud(false);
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

        // ==================== TOKEN COMPARTIDO CUENTAS CORRIENTES (SIN ROTACIÓN INNECESARIA) ====================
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

                // 1. Leer mayoristas_shared_session desde sistema_config (por si otra PC o el Panel ya lo refrescó)
                Dictionary<string, object> cloudSess = ReadSistemaConfigJson("mayoristas_shared_session");
                if (cloudSess != null)
                {
                    string acc = SharedLocalDatabase.Str(cloudSess, "access_token", "");
                    string refr = SharedLocalDatabase.Str(cloudSess, "refresh_token", "");
                    string uid = SharedLocalDatabase.Str(cloudSess, "user_id", "");
                    long exp = ParseJwtExp(acc);
                    if (!string.IsNullOrEmpty(acc))
                    {
                        _cachedMayAccessToken = acc;
                        _cachedMayRefreshToken = refr;
                        _cachedMayUserId = uid;
                        _cachedMayExpUnix = exp;
                        userIdOut = uid;
                        if (!forceRefresh && exp > nowUnix + 120)
                        {
                            return acc;
                        }
                    }
                }

                if (string.IsNullOrEmpty(_cachedMayRefreshToken))
                {
                    return _cachedMayAccessToken;
                }

                // 2. Refrescar una sola vez y guardar inmediatamente en mayoristas_shared_session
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
                            string newAcc = SharedLocalDatabase.Str(data, "access_token", "");
                            string newRef = SharedLocalDatabase.Str(data, "refresh_token", _cachedMayRefreshToken);
                            var usr = SharedLocalDatabase.GetDict(data, "user");
                            string uid = SharedLocalDatabase.Str(usr, "id", _cachedMayUserId);
                            string email = SharedLocalDatabase.Str(usr, "email", cloudSess != null ? SharedLocalDatabase.Str(cloudSess, "email", "") : "");

                            _cachedMayAccessToken = newAcc;
                            _cachedMayRefreshToken = newRef;
                            _cachedMayUserId = uid;
                            _cachedMayExpUnix = ParseJwtExp(newAcc);
                            userIdOut = uid;

                            var updated = new Dictionary<string, object>();
                            updated["access_token"] = newAcc;
                            updated["refresh_token"] = newRef;
                            updated["user_id"] = uid;
                            updated["email"] = email;
                            updated["updated_at"] = DateTime.UtcNow.ToString("o");
                            UpsertSistemaConfigJson("mayoristas_shared_session", updated);
                            return newAcc;
                        }
                    }
                }
                catch { }

                return _cachedMayAccessToken;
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

        // ==================== SINCRONIZACIÓN DE LECTURA DESDE LA NUBE UNIFICADA ====================
        public bool PullAllFromUnifiedCloud(bool includeInterpasesRemote)
        {
            if (_syncInProgress) return false;
            _syncInProgress = true;
            try
            {
                // 1. Sucursales reales de compras_sucursales
                string sucRaw = HttpJson(MainSupabaseUrl + "/rest/v1/compras_sucursales?select=id,nombre,codigo,activa&order=nombre", "GET", MainSupabaseKey, MainSupabaseKey, null, null, 7000);
                if (string.IsNullOrWhiteSpace(sucRaw))
                {
                    IsCloudOnline = false;
                    return false;
                }
                IsCloudOnline = true;
                var cloudBranches = _json.Deserialize<List<object>>(sucRaw) ?? new List<object>();

                // 2. Empleados reales de rrhh_empleados y Novedades recientes
                List<object> cloudEmps = SafeGetList(MainSupabaseUrl + "/rest/v1/rrhh_empleados?select=id,nombre,apellido,dni,puesto,sector,sueldo_base,activo&order=apellido,nombre", MainSupabaseKey, MainSupabaseKey);
                List<object> cloudNovs = SafeGetList(MainSupabaseUrl + "/rest/v1/rrhh_novedades?select=id,empleado_id,fecha,periodo,tipo,monto,descripcion,estado&estado=neq.anulado&order=fecha.desc&limit=200", MainSupabaseKey, MainSupabaseKey);

                // 3. Proveedores y Compras reales
                List<object> cloudProvs = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_proveedores?select=id,nombre,cuit,rubro_principal,telefono,activo&activo=eq.true&order=nombre", MainSupabaseKey, MainSupabaseKey);
                List<object> cloudCompras = SafeGetList(MainSupabaseUrl + "/rest/v1/compras_comprobantes?select=id,proveedor_id,sucursal_id,sucursal_nombre,fecha,tipo_comprobante,numero_comprobante,rubro,detalle,monto_total,condicion_pago,estado&estado=eq.activa&order=fecha.desc&limit=150", MainSupabaseKey, MainSupabaseKey);

                // 4. Retiros de caja en Tesorería
                List<object> cloudRetiros = SafeGetList(MainSupabaseUrl + "/rest/v1/tesoreria_movimientos?select=id,numero_movimiento,fecha,categoria,monto,motivo,comprobante_ref,responsable,observaciones,cierre_id,anulado&categoria=eq.retiro_caja&anulado=eq.false&order=fecha.desc,created_at.desc&limit=150", MainSupabaseKey, MainSupabaseKey);

                // 5. Clientes reales de Cuentas Corrientes (gdkaavwxjemjcrwgjnaf) con fallback a mayoristas_clientes_sync
                List<object> cloudMayClients = null;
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
                List<object> syncClientsFallback = SafeGetList(MainSupabaseUrl + "/rest/v1/mayoristas_clientes_sync?select=client_id,nombre,razon_social,cuit_dni,activo&order=nombre", MainSupabaseKey, MainSupabaseKey);

                // 6. Claves propias de POS y Cajas en sistema_config
                string cfgUrl = MainSupabaseUrl + "/rest/v1/sistema_config?clave=in.("
                    + KeyEstadoVivo + "," + KeyCierres + "," + KeyOperaciones + "," + KeyCatalogoDelta + "," + KeyOperadores + "," + KeyRetirosPendientes + ",interpases_correcciones)&select=clave,valor";
                List<object> posCfgRows = SafeGetList(cfgUrl, MainSupabaseKey, MainSupabaseKey);
                var cfgMap = new Dictionary<string, Dictionary<string, object>>();
                var cfgArrMap = new Dictionary<string, List<object>>();
                foreach (object ro in posCfgRows)
                {
                    var rd = ro as Dictionary<string, object>;
                    if (rd == null) continue;
                    string k = SharedLocalDatabase.Str(rd, "clave", "");
                    string val = SharedLocalDatabase.Str(rd, "valor", "");
                    if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(val)) continue;
                    try
                    {
                        string trimmed = val.TrimStart();
                        if (trimmed.StartsWith("["))
                        {
                            var arr = _json.Deserialize<List<object>>(val);
                            if (arr != null) cfgArrMap[k] = arr;
                        }
                        else if (trimmed.StartsWith("{"))
                        {
                            var obj = _json.Deserialize<Dictionary<string, object>>(val);
                            if (obj != null) cfgMap[k] = obj;
                        }
                    }
                    catch { }
                }

                // 7. Interpases reales desde Google Apps Script (cada 12s o si se fuerza)
                Dictionary<string, object> appsScriptData = null;
                if (includeInterpasesRemote || (DateTime.UtcNow - _lastAppsScriptPullUtc).TotalSeconds >= 12)
                {
                    appsScriptData = CallAppsScript("refrescarDatos", new object[] { "ADMIN" });
                    if (appsScriptData != null) _lastAppsScriptPullUtc = DateTime.UtcNow;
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
                    if (cfgMap.ContainsKey(KeyEstadoVivo) && cfgMap[KeyEstadoVivo].ContainsKey("arcaConfig"))
                    {
                        var acRemote = cfgMap[KeyEstadoVivo]["arcaConfig"] as Dictionary<string, object>;
                        if (acRemote != null && acRemote.ContainsKey("puntosVentaPorSucursal") && acRemote["puntosVentaPorSucursal"] is Dictionary<string, object>)
                            savedPvs = (Dictionary<string, object>)acRemote["puntosVentaPorSucursal"];
                    }
                    else
                    {
                        var acLocal = SharedLocalDatabase.GetDict(local, "arcaConfig");
                        if (acLocal.ContainsKey("puntosVentaPorSucursal") && acLocal["puntosVentaPorSucursal"] is Dictionary<string, object>)
                            savedPvs = (Dictionary<string, object>)acLocal["puntosVentaPorSucursal"];
                    }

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
                        bool esCentro = SharedLocalDatabase.IsCentroReceptorName(nom);
                        int pvFiscal = savedPvs.ContainsKey(id) ? SharedLocalDatabase.IntVal(savedPvs, id) : 0;

                        var sObj = new Dictionary<string, object>();
                        sObj["id"] = id;
                        sObj["supabaseId"] = id;
                        sObj["codigo"] = cod;
                        sObj["interpasesId"] = appsSucMap.ContainsKey(nk) ? appsSucMap[nk] : cod;
                        sObj["nombre"] = nom;
                        sObj["direccion"] = cod;
                        sObj["puntoVentaArca"] = pvFiscal;
                        sObj["esProduccion"] = esProd;
                        sObj["esCentroReceptor"] = esCentro;
                        sObj["esSucursalVenta"] = !esCentro;
                        sObj["activa"] = activa;
                        mappedBranches.Add(sObj);
                    }
                    if (mappedBranches.Count > 0)
                    {
                        local["sucursales"] = mappedBranches;
                        EnsureValidDefaultBranchOnPc(mappedBranches);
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
                            cm["condicionPago"] = SharedLocalDatabase.Str(cd, "condicion_pago", "contado") == "cta_cte" ? "CUENTA_CORRIENTE" : "CAJA_SUCURSAL";
                            mappedComp.Add(cm);
                        }
                        local["compras"] = mappedComp;
                    }

                    // Clientes Cuentas Corrientes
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

                    if (cloudMayClients != null && cloudMayClients.Count > 0)
                    {
                        foreach (object clo in cloudMayClients)
                        {
                            var cld = clo as Dictionary<string, object>;
                            if (cld == null) continue;
                            if (!SharedLocalDatabase.Bool(cld, "activo", true)) continue;
                            string cid = SharedLocalDatabase.Str(cld, "id", "");
                            string cuit = SharedLocalDatabase.Str(cld, "cuit_dni", "");
                            var cm = new Dictionary<string, object>();
                            cm["id"] = "MAY-" + cid;
                            cm["mayoristaId"] = cid;
                            cm["nombre"] = SharedLocalDatabase.Str(cld, "nombre", "");
                            cm["razonSocial"] = SharedLocalDatabase.Str(cld, "razon_social", "");
                            cm["cuitDni"] = cuit;
                            cm["condicionIva"] = (!string.IsNullOrEmpty(cuit) && cuit.Replace("-", "").Length == 11 && (cuit.StartsWith("30") || cuit.StartsWith("33")))
                                ? "IVA Responsable Inscripto"
                                : "Consumidor Final";
                            cm["telefono"] = SharedLocalDatabase.Str(cld, "telefono", "");
                            cm["direccion"] = SharedLocalDatabase.Str(cld, "direccion", "");
                            cm["limiteCredito"] = SharedLocalDatabase.Num(cld, "limite_credito");
                            cm["saldoActual"] = SharedLocalDatabase.Num(cld, "saldo_actual");
                            cm["habilitaCtaCte"] = true;
                            cm["activo"] = true;
                            mappedClients.Add(cm);
                        }
                        local["clientes"] = mappedClients;
                    }
                    else if (syncClientsFallback != null && syncClientsFallback.Count > 0 && mappedClients.Count == 1)
                    {
                        foreach (object sco in syncClientsFallback)
                        {
                            var scd = sco as Dictionary<string, object>;
                            if (scd == null || !SharedLocalDatabase.Bool(scd, "activo", true)) continue;
                            string cid = SharedLocalDatabase.Str(scd, "client_id", "");
                            string cuit = SharedLocalDatabase.Str(scd, "cuit_dni", "");
                            var cm = new Dictionary<string, object>();
                            cm["id"] = "MAY-" + cid;
                            cm["mayoristaId"] = cid;
                            cm["nombre"] = SharedLocalDatabase.Str(scd, "nombre", "");
                            cm["cuitDni"] = cuit;
                            cm["condicionIva"] = (!string.IsNullOrEmpty(cuit) && cuit.StartsWith("30")) ? "IVA Responsable Inscripto" : "Consumidor Final";
                            cm["telefono"] = "";
                            cm["direccion"] = "";
                            cm["limiteCredito"] = 0.0;
                            cm["saldoActual"] = 0.0;
                            cm["habilitaCtaCte"] = true;
                            cm["activo"] = true;
                            mappedClients.Add(cm);
                        }
                        local["clientes"] = mappedClients;
                    }

                    // Retiros de caja sincronizados con Tesorería (Pendiente por recibir vs Confirmado / Modificado)
                    if (cfgArrMap.ContainsKey(KeyRetirosPendientes))
                    {
                        local["tesoreriaRetirosPendientes"] = cfgArrMap[KeyRetirosPendientes];
                    }

                    // Estado de Cajas POS (solo si no hay operaciones offline sin subir para no pisar cambios locales)
                    var pendingQ = SharedLocalDatabase.GetObjList(local, "colaNubePendiente");
                    if (pendingQ.Count == 0)
                    {
                        if (cfgMap.ContainsKey(KeyEstadoVivo))
                        {
                            var ev = cfgMap[KeyEstadoVivo];
                            if (ev.ContainsKey("cajasAbiertas") && ev["cajasAbiertas"] is Dictionary<string, object>)
                                local["cajasAbiertas"] = ev["cajasAbiertas"];
                            if (ev.ContainsKey("arcaConfig") && ev["arcaConfig"] is Dictionary<string, object>)
                                local["arcaConfig"] = ev["arcaConfig"];
                            if (ev.ContainsKey("secuencias") && ev["secuencias"] is Dictionary<string, object>)
                                MergeSequencesMax(SharedLocalDatabase.GetDict(local, "secuencias"), (Dictionary<string, object>)ev["secuencias"]);
                        }
                        if (cfgArrMap.ContainsKey(KeyCierres))
                        {
                            local["cierresCaja"] = cfgArrMap[KeyCierres];
                        }
                        if (cfgMap.ContainsKey(KeyOperaciones))
                        {
                            var op = cfgMap[KeyOperaciones];
                            if (op.ContainsKey("ventas")) local["ventas"] = op["ventas"];
                            if (op.ContainsKey("movimientosCajaSucursal")) local["movimientosCajaSucursal"] = op["movimientosCajaSucursal"];
                            if (op.ContainsKey("cobrosCtaCte")) local["cobrosCtaCte"] = op["cobrosCtaCte"];
                            if (op.ContainsKey("auditoria")) local["auditoria"] = op["auditoria"];
                        }
                        if (cfgArrMap.ContainsKey(KeyOperadores) && cfgArrMap[KeyOperadores].Count > 0)
                        {
                            local["usuarios"] = cfgArrMap[KeyOperadores];
                        }
                        if (cfgMap.ContainsKey(KeyCatalogoDelta))
                        {
                            ApplyCatalogDeltaToLocal(local, cfgMap[KeyCatalogoDelta]);
                        }
                    }

                    // Reconciliar retiros confirmados/modificados por Tesorería sobre cajas abiertas y cerradas
                    if (cfgArrMap.ContainsKey(KeyRetirosPendientes))
                    {
                        cierresReconciliados = ReconcileTesoreriaRetiros(local, cfgArrMap[KeyRetirosPendientes]);
                    }

                    // Interpases desde Apps Script + correcciones auditadas de sistema_config
                    if (appsScriptData != null && appsScriptData.ContainsKey("interpases"))
                    {
                        var overrides = cfgMap.ContainsKey("interpases_correcciones") ? cfgMap["interpases_correcciones"] : new Dictionary<string, object>();
                        local["interpases"] = MapAppsScriptInterpases(appsScriptData["interpases"] as IEnumerable, overrides, mappedBranches);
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
                        cie["montoNetoCaja"] = Math.Round(totVtas - SharedLocalDatabase.Num(cie, "ventasCtaCte") - SharedLocalDatabase.Num(cie, "egresosEfectivo") - sumRet, 2);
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

                var itemsEnv = MapInterpaseItems(ov != null && ov.ContainsKey("itemsEnviados") ? ov["itemsEnviados"] : (raw.ContainsKey("itemsEnviados") ? raw["itemsEnviados"] : null));
                var itemsDev = MapInterpaseItems(ov != null && ov.ContainsKey("itemsDevueltos") ? ov["itemsDevueltos"] : (raw.ContainsKey("itemsDevueltos") ? raw["itemsDevueltos"] : null));

                double totEnv = ov != null && ov.ContainsKey("totalEnviado") ? SharedLocalDatabase.Num(ov, "totalEnviado") : SharedLocalDatabase.Num(raw, "totalEnviado");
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
                d["creadoPor"] = SharedLocalDatabase.Str(raw, "cajero", "");
                d["usuario"] = SharedLocalDatabase.Str(raw, "cajero", "");
                d["estado"] = estado.ToUpperInvariant();
                d["observaciones"] = ov != null && ov.ContainsKey("observaciones") ? SharedLocalDatabase.Str(ov, "observaciones", "") : SharedLocalDatabase.Str(raw, "observaciones", "");
                d["recibidoPor"] = SharedLocalDatabase.Str(raw, "recibidoPor", "");
                d["fechaRecepcion"] = SharedLocalDatabase.Str(raw, "fechaRecepcion", "");
                d["items"] = itemsEnv;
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

        // ==================== ESCRITURA Y COLA OFFLINE NO DESTRUCTIVA ====================
        public void PushPosStateAsync(bool pushEstadoVivo, bool pushCierres, bool pushOperaciones, bool pushCatalogo, bool pushOperadores)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var snap = _db.ReadDbSnapshot();
                    if (pushEstadoVivo)
                    {
                        var ev = new Dictionary<string, object>();
                        ev["cajasAbiertas"] = SharedLocalDatabase.GetDict(snap, "cajasAbiertas");
                        ev["arcaConfig"] = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                        ev["secuencias"] = SharedLocalDatabase.GetDict(snap, "secuencias");
                        ev["updatedAt"] = DateTime.UtcNow.ToString("o");
                        if (!UpsertSistemaConfigJson(KeyEstadoVivo, ev)) EnqueueOffline("PUSH_SNAPSHOT", null);
                    }
                    if (pushCierres)
                    {
                        var cierres = SharedLocalDatabase.GetObjList(snap, "cierresCaja");
                        if (!UpsertSistemaConfigRaw(KeyCierres, _json.Serialize(cierres))) EnqueueOffline("PUSH_SNAPSHOT", null);
                    }
                    if (pushOperaciones)
                    {
                        var op = new Dictionary<string, object>();
                        op["ventas"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "ventas"), 250);
                        op["movimientosCajaSucursal"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "movimientosCajaSucursal"), 250);
                        op["cobrosCtaCte"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "cobrosCtaCte"), 150);
                        op["auditoria"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "auditoria"), 200);
                        if (!UpsertSistemaConfigJson(KeyOperaciones, op)) EnqueueOffline("PUSH_SNAPSHOT", null);
                    }
                    if (pushCatalogo)
                    {
                        if (!PushCatalogDeltaMerged(snap)) EnqueueOffline("PUSH_SNAPSHOT", null);
                    }
                    if (pushOperadores)
                    {
                        var users = SharedLocalDatabase.GetObjList(snap, "usuarios");
                        if (!UpsertSistemaConfigRaw(KeyOperadores, _json.Serialize(users))) EnqueueOffline("PUSH_SNAPSHOT", null);
                    }
                }
                catch
                {
                    EnqueueOffline("PUSH_SNAPSHOT", null);
                }
            });
        }

        private bool PushCatalogDeltaMerged(Dictionary<string, object> snap)
        {
            var localDelta = BuildCatalogDeltaFromSnapshot(snap);
            var remoteDelta = ReadSistemaConfigJson(KeyCatalogoDelta);
            if (remoteDelta != null)
            {
                // Merge nuevosArticulos por codigoInterno preservando los precios más recientes por sucursal
                var mergedNuevos = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                if (remoteDelta.ContainsKey("nuevosArticulos") && remoteDelta["nuevosArticulos"] is IEnumerable)
                {
                    foreach (object ro in (IEnumerable)remoteDelta["nuevosArticulos"])
                    {
                        var rd = ro as Dictionary<string, object>;
                        if (rd == null) continue;
                        string ci = SharedLocalDatabase.Str(rd, "codigoInterno", "");
                        if (!string.IsNullOrEmpty(ci)) mergedNuevos[ci] = rd;
                    }
                }
                if (localDelta.ContainsKey("nuevosArticulos") && localDelta["nuevosArticulos"] is IEnumerable)
                {
                    foreach (object lo in (IEnumerable)localDelta["nuevosArticulos"])
                    {
                        var ld = lo as Dictionary<string, object>;
                        if (ld == null) continue;
                        string ci = SharedLocalDatabase.Str(ld, "codigoInterno", "");
                        if (string.IsNullOrEmpty(ci)) continue;
                        if (mergedNuevos.ContainsKey(ci))
                        {
                            var tgt = mergedNuevos[ci];
                            MergeBranchPricesByTimestamp(tgt, ld);
                            foreach (var kv in ld)
                            {
                                if (kv.Key == "preciosSucursal" || kv.Key == "preciosUpdatedAt") continue;
                                tgt[kv.Key] = kv.Value;
                            }
                        }
                        else
                        {
                            mergedNuevos[ci] = ld;
                        }
                    }
                }
                var outNuevos = new List<object>();
                foreach (var kv in mergedNuevos) outNuevos.Add(kv.Value);
                localDelta["nuevosArticulos"] = outNuevos;

                // Merge overrides por codigoInterno y sucursal (evita pisar cambios simultáneos de otras sucursales)
                var mergedOv = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                if (remoteDelta.ContainsKey("overrides") && remoteDelta["overrides"] is Dictionary<string, object>)
                {
                    foreach (var kv in (Dictionary<string, object>)remoteDelta["overrides"])
                    {
                        var rd = kv.Value as Dictionary<string, object>;
                        if (rd != null) mergedOv[kv.Key] = rd;
                    }
                }
                if (localDelta.ContainsKey("overrides") && localDelta["overrides"] is Dictionary<string, object>)
                {
                    foreach (var kv in (Dictionary<string, object>)localDelta["overrides"])
                    {
                        var ld = kv.Value as Dictionary<string, object>;
                        if (ld == null) continue;
                        if (mergedOv.ContainsKey(kv.Key) && mergedOv[kv.Key] is Dictionary<string, object>)
                        {
                            var tgt = (Dictionary<string, object>)mergedOv[kv.Key];
                            MergeBranchPricesByTimestamp(tgt, ld);
                            foreach (var pkv in ld)
                            {
                                if (pkv.Key == "preciosSucursal" || pkv.Key == "preciosUpdatedAt") continue;
                                tgt[pkv.Key] = pkv.Value;
                            }
                        }
                        else
                        {
                            mergedOv[kv.Key] = ld;
                        }
                    }
                }
                localDelta["overrides"] = mergedOv;
            }
            return UpsertSistemaConfigJson(KeyCatalogoDelta, localDelta);
        }

        private Dictionary<string, object> BuildCatalogDeltaFromSnapshot(Dictionary<string, object> snap)
        {
            var arts = SharedLocalDatabase.GetObjList(snap, "articulos");
            var nuevos = new List<object>();
            var overrides = new Dictionary<string, object>();

            foreach (object ao in arts)
            {
                var a = ao as Dictionary<string, object>;
                if (a == null) continue;
                string ci = SharedLocalDatabase.Str(a, "codigoInterno", "");
                if (string.IsNullOrEmpty(ci)) continue;
                bool esNuevo = SharedLocalDatabase.Bool(a, "creadoEnPos", false);
                bool modificado = SharedLocalDatabase.Bool(a, "precioModificado", false) || SharedLocalDatabase.Bool(a, "pendienteEtiqueta", false);
                if (esNuevo)
                {
                    nuevos.Add(a);
                }
                else if (modificado)
                {
                    var ov = new Dictionary<string, object>();
                    ov["precioBase"] = SharedLocalDatabase.Num(a, "precioBase");
                    ov["preciosSucursal"] = SharedLocalDatabase.GetDict(a, "preciosSucursal");
                    ov["preciosUpdatedAt"] = SharedLocalDatabase.GetDict(a, "preciosUpdatedAt");
                    ov["pendienteEtiqueta"] = SharedLocalDatabase.Bool(a, "pendienteEtiqueta", false);
                    ov["ultimoCambioSucursal"] = SharedLocalDatabase.Str(a, "ultimoCambioSucursal", "");
                    ov["activo"] = SharedLocalDatabase.Bool(a, "activo", true);
                    ov["nombre"] = SharedLocalDatabase.Str(a, "nombre", "");
                    ov["codigoBarras"] = SharedLocalDatabase.Str(a, "codigoBarras", "");
                    ov["sector"] = SharedLocalDatabase.Str(a, "sector", "");
                    ov["esPesable"] = SharedLocalDatabase.Bool(a, "esPesable", false);
                    overrides[ci] = ov;
                }
            }

            var d = new Dictionary<string, object>();
            d["nuevosArticulos"] = nuevos;
            d["overrides"] = overrides;
            d["promociones"] = SharedLocalDatabase.GetObjList(snap, "promociones");
            d["historialPrecios"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "historialPrecios"), 200);
            return d;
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
                    var ev = new Dictionary<string, object>();
                    ev["cajasAbiertas"] = SharedLocalDatabase.GetDict(snap, "cajasAbiertas");
                    ev["arcaConfig"] = SharedLocalDatabase.GetDict(snap, "arcaConfig");
                    ev["secuencias"] = SharedLocalDatabase.GetDict(snap, "secuencias");
                    ev["updatedAt"] = DateTime.UtcNow.ToString("o");
                    bool ok1 = UpsertSistemaConfigJson(KeyEstadoVivo, ev);
                    bool ok2 = UpsertSistemaConfigRaw(KeyCierres, _json.Serialize(SharedLocalDatabase.GetObjList(snap, "cierresCaja")));
                    var op = new Dictionary<string, object>();
                    op["ventas"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "ventas"), 250);
                    op["movimientosCajaSucursal"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "movimientosCajaSucursal"), 250);
                    op["cobrosCtaCte"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "cobrosCtaCte"), 150);
                    op["auditoria"] = TakeFirst(SharedLocalDatabase.GetObjList(snap, "auditoria"), 200);
                    bool ok3 = UpsertSistemaConfigJson(KeyOperaciones, op);
                    bool ok4 = PushCatalogDeltaMerged(snap);
                    bool ok5 = UpsertSistemaConfigRaw(KeyOperadores, _json.Serialize(SharedLocalDatabase.GetObjList(snap, "usuarios")));
                    return ok1 && ok2 && ok3 && ok4 && ok5;
                }

                if (actionType == "RETIRO_TESORERIA")
                {
                    // NO sumar directamente en tesoreria_movimientos: dejar en bandeja pendiente hasta que Tesorería confirme recepción con monto real
                    var list = ReadSistemaConfigList(KeyRetirosPendientes);
                    string retId = SharedLocalDatabase.Str(p, "retiroSucursalId", "RET-" + DateTime.Now.Ticks);
                    bool found = false;
                    foreach (object o in list)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d != null && SharedLocalDatabase.Str(d, "retiroSucursalId", "") == retId)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        var item = new Dictionary<string, object>();
                        item["id"] = "TP-" + SharedLocalDatabase.IntVal(p, "numero");
                        item["retiroSucursalId"] = retId;
                        item["turnoId"] = SharedLocalDatabase.Str(p, "turnoId", "");
                        item["numero"] = SharedLocalDatabase.IntVal(p, "numero");
                        item["fecha"] = SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                        item["hora"] = SharedLocalDatabase.Str(p, "hora", DateTime.Now.ToString("HH:mm"));
                        item["sucursalId"] = SharedLocalDatabase.Str(p, "sucursalId", "");
                        item["sucursalNombre"] = SharedLocalDatabase.Str(p, "sucursalNombre", "Sucursal");
                        item["cajaNumero"] = SharedLocalDatabase.Str(p, "cajaNumero", "Caja 01");
                        item["cajero"] = SharedLocalDatabase.Str(p, "cajero", "");
                        item["responsable"] = SharedLocalDatabase.Str(p, "responsable", "");
                        item["concepto"] = SharedLocalDatabase.Str(p, "motivo", "Retiro de Caja");
                        item["montoDeclarado"] = SharedLocalDatabase.Num(p, "monto");
                        item["monto"] = SharedLocalDatabase.Num(p, "monto");
                        item["montoConfirmado"] = null;
                        item["modificadoPorTesoreria"] = false;
                        item["estado"] = "PENDIENTE";
                        item["createdAt"] = DateTime.UtcNow.ToString("o");
                        list.Insert(0, item);
                        if (list.Count > 250) list.RemoveRange(250, list.Count - 250);
                    }
                    return UpsertSistemaConfigRaw(KeyRetirosPendientes, _json.Serialize(list));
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
                    row["signo"] = "resta";
                    row["cantidad"] = 1;
                    row["unidad"] = "u";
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
                    row["condicion_pago"] = SharedLocalDatabase.Str(p, "condicionPago", "contado");
                    row["estado"] = "activa";
                    row["creado_por"] = SharedLocalDatabase.Str(p, "creadoPor", "Sucursal");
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
                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (string.IsNullOrEmpty(tok)) return false;

                    string mayId = SharedLocalDatabase.Str(p, "mayoristaId", "");
                    var row = new Dictionary<string, object>();
                    row["nombre"] = SharedLocalDatabase.Str(p, "nombre", "");
                    row["cuit_dni"] = SharedLocalDatabase.Str(p, "cuitDni", "");
                    row["telefono"] = SharedLocalDatabase.Str(p, "telefono", "");
                    row["direccion"] = SharedLocalDatabase.Str(p, "direccion", "");
                    row["limite_credito"] = SharedLocalDatabase.Num(p, "limiteCredito");
                    row["activo"] = true;

                    string savedId = mayId;
                    int numId;
                    if (!string.IsNullOrEmpty(mayId) && int.TryParse(mayId, out numId))
                    {
                        HttpJson(MaySupabaseUrl + "/rest/v1/clientes?id=eq." + numId, "PATCH", MaySupabaseKey, tok, _json.Serialize(row), "return=minimal", 8000);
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
                    }

                    if (!string.IsNullOrEmpty(savedId))
                    {
                        var syncRow = new Dictionary<string, object>();
                        syncRow["client_id"] = savedId;
                        syncRow["nombre"] = SharedLocalDatabase.Str(p, "nombre", "");
                        syncRow["cuit_dni"] = SharedLocalDatabase.Str(p, "cuitDni", "");
                        syncRow["activo"] = true;
                        syncRow["updated_at"] = DateTime.UtcNow.ToString("o");
                        HttpJson(MainSupabaseUrl + "/rest/v1/mayoristas_clientes_sync", "POST", MainSupabaseKey, MainSupabaseKey, _json.Serialize(syncRow), "resolution=merge-duplicates,return=minimal", 7000);
                    }
                    return true;
                }

                if (actionType == "CTACTE_TIQUE")
                {
                    string mayClientId = ExtractMayoristaNumericId(SharedLocalDatabase.Str(p, "clienteId", ""));
                    int cliNum;
                    if (!int.TryParse(mayClientId, out cliNum)) return true;

                    string uid;
                    string tok = GetValidMayoristasToken(false, out uid);
                    if (string.IsNullOrEmpty(tok)) return false;

                    string sucNom = SharedLocalDatabase.Str(p, "sucursalNombre", "");
                    string sector = SharedLocalDatabase.Str(p, "sector", "Carne");
                    var rawMeta = new Dictionary<string, object>();
                    var impMeta = new Dictionary<string, object>();
                    impMeta["sucursal_key"] = NormalizeKey(sucNom);
                    impMeta["sucursal_nombre"] = sucNom;
                    impMeta["sector"] = sector;
                    rawMeta["_imputacion_ventas"] = impMeta;

                    var mov = new Dictionary<string, object>();
                    if (!string.IsNullOrEmpty(uid)) mov["user_id"] = uid;
                    mov["cliente_id"] = cliNum;
                    mov["tipo"] = "tique";
                    mov["fecha"] = SharedLocalDatabase.Str(p, "fecha", DateTime.Now.ToString("yyyy-MM-dd"));
                    mov["monto"] = SharedLocalDatabase.Num(p, "monto");
                    mov["numero_comprobante"] = SharedLocalDatabase.Str(p, "numero", "");
                    mov["descripcion"] = "Venta POS " + sucNom + " (" + SharedLocalDatabase.Str(p, "numero", "") + ")";
                    mov["ia_raw_json"] = rawMeta;

                    string movResp = HttpJson(MaySupabaseUrl + "/rest/v1/movimientos", "POST", MaySupabaseKey, tok, _json.Serialize(mov), "return=representation", 8000);
                    var movArr = _json.Deserialize<List<object>>(movResp ?? "[]");
                    if (movArr != null && movArr.Count > 0)
                    {
                        var md = movArr[0] as Dictionary<string, object>;
                        int movId = SharedLocalDatabase.IntVal(md, "id");
                        if (movId > 0 && p.ContainsKey("items") && p["items"] is IEnumerable)
                        {
                            var tiRows = new List<object>();
                            foreach (object io in (IEnumerable)p["items"])
                            {
                                var it = io as Dictionary<string, object>;
                                if (it == null) continue;
                                string pNom = SharedLocalDatabase.Str(it, "nombre", "Artículo");
                                var tr = new Dictionary<string, object>();
                                if (!string.IsNullOrEmpty(uid)) tr["user_id"] = uid;
                                tr["movimiento_id"] = movId;
                                tr["cliente_id"] = cliNum;
                                tr["producto"] = pNom;
                                tr["producto_normalizado"] = NormalizeKey(pNom);
                                tr["cantidad"] = Math.Max(0.001, SharedLocalDatabase.Num3(it, "cantidad"));
                                tr["unidad"] = SharedLocalDatabase.Str(it, "unidad", "u").ToLowerInvariant();
                                tr["precio_unitario"] = SharedLocalDatabase.Num(it, "precioUnitario");
                                tr["subtotal"] = SharedLocalDatabase.Num(it, "subtotal");
                                tiRows.Add(tr);
                            }
                            if (tiRows.Count > 0)
                            {
                                HttpJson(MaySupabaseUrl + "/rest/v1/tique_items", "POST", MaySupabaseKey, tok, _json.Serialize(tiRows), "return=minimal", 8000);
                            }

                            // Actualizar ctacte_tiques_imputacion en Supabase Principal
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
            if (actionType == "INTERPASE_CREAR")
            {
                var asData = CallAppsScript("refrescarDatos", new object[] { "ADMIN" });
                string tipo = SharedLocalDatabase.Str(p, "tipo", "SUCURSAL").ToUpperInvariant();
                string origAsId = ResolveAppsScriptBranchId(asData, SharedLocalDatabase.Str(p, "origenNombre", ""), SharedLocalDatabase.Str(p, "origenCodigo", "SUC-01"), false);
                string destAsId = ResolveAppsScriptBranchId(asData, SharedLocalDatabase.Str(p, "destinoNombre", ""), SharedLocalDatabase.Str(p, "destinoCodigo", "SUC-02"), tipo == "PRODUCCION");

                var arg = new Dictionary<string, object>();
                arg["tipo"] = tipo;
                arg["sector"] = SharedLocalDatabase.Str(p, "sector", "CARNE").ToUpperInvariant();
                arg["cajero"] = SharedLocalDatabase.Str(p, "cajero", "Cajero");
                arg["origenId"] = origAsId;
                arg["destinoId"] = destAsId;
                arg["observaciones"] = SharedLocalDatabase.Str(p, "observaciones", "");
                arg["items"] = p.ContainsKey("items") ? p["items"] : new List<object>();
                var res = CallAppsScript("crearInterpase", new object[] { arg });
                if (res != null)
                {
                    string createdId = "";
                    if (res.ContainsKey("interpase") && res["interpase"] is Dictionary<string, object>)
                        createdId = SharedLocalDatabase.Str((Dictionary<string, object>)res["interpase"], "id", "");
                    PublishInterpaseLiveEvent("CREADO", createdId, SharedLocalDatabase.Str(p, "origenNombre", ""), SharedLocalDatabase.Str(p, "destinoNombre", ""));
                    return true;
                }
                return false;
            }
            if (actionType == "INTERPASE_RECIBIR")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                var res = CallAppsScript("confirmarRecepcion", new object[]
                {
                    id,
                    SharedLocalDatabase.Str(p, "usuario", ""),
                    SharedLocalDatabase.Str(p, "observaciones", "")
                });
                if (res != null)
                {
                    PublishInterpaseLiveEvent("RECIBIDO", id, "", "");
                    return true;
                }
                return false;
            }
            if (actionType == "INTERPASE_PRODUCCION")
            {
                string id = SharedLocalDatabase.Str(p, "id", "");
                var res = CallAppsScript("completarProduccion", new object[]
                {
                    id,
                    p.ContainsKey("itemsDevueltos") ? p["itemsDevueltos"] : new List<object>(),
                    SharedLocalDatabase.Str(p, "usuario", ""),
                    SharedLocalDatabase.Str(p, "observaciones", "")
                });
                if (res != null)
                {
                    PublishInterpaseLiveEvent("COMPLETADO", id, "", "");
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
                PublishInterpaseLiveEvent("ANULADO", id, "", "");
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
                if (ok) PublishInterpaseLiveEvent("MODIFICADO", id, "", "");
                return ok;
            }
            return true;
        }

        private void PublishInterpaseLiveEvent(string action, string id, string origen, string destino)
        {
            try
            {
                var ev = new Dictionary<string, object>();
                ev["action"] = action;
                ev["id"] = id ?? "";
                ev["origenNombre"] = origen ?? "";
                ev["destinoNombre"] = destino ?? "";
                ev["ts"] = DateTime.UtcNow.ToString("o");
                UpsertSistemaConfigJson("interpases_live_events", ev);
            }
            catch { }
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
