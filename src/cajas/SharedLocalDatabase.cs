using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SistemaVentasPos
{
    public class SharedLocalDatabase
    {
        private readonly string _appDataDir;
        private readonly string _dbPath;
        private readonly string _pcSettingsPath;
        private readonly string _baseCatalogPath;
        private readonly string _appRole;
        private readonly object _memLock = new object();
        private readonly JavaScriptSerializer _json;

        private Dictionary<string, object> _cachedDb = null;
        private DateTime _lastDiskWriteUtc = DateTime.MinValue;

        public string AppDataDir { get { return _appDataDir; } }
        public bool WasFreshInstall { get; private set; }

        public SharedLocalDatabase(string appDataDir, string baseCatalogPath, string appRole)
        {
            _appDataDir = appDataDir;
            _baseCatalogPath = baseCatalogPath;
            _appRole = appRole ?? "APP";
            _dbPath = Path.Combine(_appDataDir, "db_compartida.json");
            _pcSettingsPath = Path.Combine(_appDataDir, "pc_settings_" + _appRole.ToLowerInvariant() + ".json");
            _json = new JavaScriptSerializer { MaxJsonLength = 80 * 1024 * 1024, RecursionLimit = 100 };

            EnsureInitialized();
        }

        private Mutex AcquireCrossProcessMutex(out bool acquired)
        {
            Mutex mtx = new Mutex(false, "Local\\SistemaVentasPosPruebas_DbMutex_v1");
            acquired = false;
            try
            {
                acquired = mtx.WaitOne(10000);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            return mtx;
        }

        private void ReleaseMutexSafe(Mutex mtx, bool acquired)
        {
            if (mtx == null) return;
            try { if (acquired) mtx.ReleaseMutex(); } catch { }
            try { mtx.Dispose(); } catch { }
        }

        public void EnsureInitialized()
        {
            bool acq;
            Mutex mtx = AcquireCrossProcessMutex(out acq);
            try
            {
                if (!File.Exists(_dbPath))
                {
                    WasFreshInstall = true;
                    var initial = BuildInitialDatabase(false);
                    initial["unifiedDbMigrated"] = true;
                    WriteDbUnsafe(initial);
                }
                else
                {
                    var cur = ReadDbUnsafe();
                    bool dirty = false;
                    if (cur != null && !cur.ContainsKey("promociones"))
                    {
                        cur["promociones"] = BuildInitialPromociones(GetObjList(cur, "articulos"));
                        dirty = true;
                    }
                    if (cur != null && !Bool(cur, "unifiedDbMigrated", false))
                    {
                        // Limpiar únicamente los datos semilla de demostración para migrar a la Base Unificada real
                        var cajas = GetDict(cur, "cajasAbiertas");
                        if (cajas.ContainsKey("SUC-01__CAJA-01"))
                        {
                            var ca = cajas["SUC-01__CAJA-01"] as Dictionary<string, object>;
                            if (ca != null && Str(ca, "turnoId", "") == "TURNO-SUC01-DEMO") cajas.Remove("SUC-01__CAJA-01");
                        }
                        RemoveByIds(GetObjList(cur, "cierresCaja"), new[] { "CIE-10", "CIE-9", "CIE-8" });
                        RemoveByIds(GetObjList(cur, "ventas"), new[] { "VTA-1001", "VTA-1000", "VTA-1002" });
                        RemoveByIds(GetObjList(cur, "movimientosCajaSucursal"), new[] { "RET-301", "EGR-501" });
                        RemoveByIds(GetObjList(cur, "tesoreriaRetirosPendientes"), new[] { "TP-301" });
                        cur["unifiedDbMigrated"] = true;
                        dirty = true;
                    }
                    if (dirty) WriteDbUnsafe(cur);
                }
            }
            finally
            {
                ReleaseMutexSafe(mtx, acq);
            }
        }

        public Dictionary<string, object> GetPcSettings()
        {
            lock (_memLock)
            {
                try
                {
                    if (File.Exists(_pcSettingsPath))
                    {
                        var d = _json.Deserialize<Dictionary<string, object>>(File.ReadAllText(_pcSettingsPath, Encoding.UTF8));
                        if (d != null) return d;
                    }
                }
                catch { }

                var def = new Dictionary<string, object>();
                def["printerName"] = "SIMULADOR_VIRTUAL";
                def["printerA4Name"] = "VISTA_PREVIA_A4";
                def["cierrePrintFormat"] = "A4";
                def["paperFormat"] = "80MM";
                def["escPosCut"] = true;
                def["openCashDrawer"] = false;
                def["sucursalDefault"] = "SUC-01";
                def["cajaNumero"] = "Caja 01";
                def["puestoAsignadoPorAdmin"] = true;
                def["formatoNoPesable"] = "UU000";
                return def;
            }
        }

        public Dictionary<string, object> SavePcSettings(Dictionary<string, object> incoming)
        {
            lock (_memLock)
            {
                var cur = GetPcSettings();
                if (incoming != null)
                {
                    foreach (var kv in incoming)
                    {
                        cur[kv.Key] = kv.Value;
                    }
                }
                File.WriteAllText(_pcSettingsPath, _json.Serialize(cur), new UTF8Encoding(false));
                return cur;
            }
        }

        public Dictionary<string, object> ReadDbSnapshot()
        {
            bool acq;
            Mutex mtx = AcquireCrossProcessMutex(out acq);
            try
            {
                return ReadDbUnsafe();
            }
            finally
            {
                ReleaseMutexSafe(mtx, acq);
            }
        }

        private Dictionary<string, object> ReadDbUnsafe()
        {
            lock (_memLock)
            {
                if (!File.Exists(_dbPath))
                {
                    var init = BuildInitialDatabase(false);
                    init["unifiedDbMigrated"] = true;
                    WriteDbUnsafe(init);
                    return init;
                }

                DateTime diskUtc = File.GetLastWriteTimeUtc(_dbPath);
                if (_cachedDb == null || diskUtc != _lastDiskWriteUtc)
                {
                    string raw = File.ReadAllText(_dbPath, Encoding.UTF8);
                    _cachedDb = _json.Deserialize<Dictionary<string, object>>(raw);
                    _lastDiskWriteUtc = diskUtc;
                }
                return _cachedDb;
            }
        }

        private void WriteDbUnsafe(Dictionary<string, object> db)
        {
            lock (_memLock)
            {
                int rev = IntVal(db, "revision") + 1;
                db["revision"] = rev;
                db["updatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string serialized = _json.Serialize(db);
                string tmp = _dbPath + ".tmp";
                File.WriteAllText(tmp, serialized, new UTF8Encoding(false));
                if (File.Exists(_dbPath))
                {
                    File.Copy(tmp, _dbPath, true);
                    File.Delete(tmp);
                }
                else
                {
                    File.Move(tmp, _dbPath);
                }
                _cachedDb = db;
                _lastDiskWriteUtc = File.GetLastWriteTimeUtc(_dbPath);
            }
        }

        public Dictionary<string, object> Mutate(Func<Dictionary<string, object>, Dictionary<string, object>> action)
        {
            bool acq;
            Mutex mtx = AcquireCrossProcessMutex(out acq);
            try
            {
                var db = ReadDbUnsafe();
                var response = action(db);
                WriteDbUnsafe(db);
                if (response != null)
                {
                    response["revision"] = db["revision"];
                    response["updatedAt"] = db["updatedAt"];
                }
                return response;
            }
            finally
            {
                ReleaseMutexSafe(mtx, acq);
            }
        }

        private static void RemoveByIds(List<object> list, string[] ids)
        {
            if (list == null || ids == null) return;
            var idSet = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var d = list[i] as Dictionary<string, object>;
                if (d != null && idSet.Contains(Str(d, "id", ""))) list.RemoveAt(i);
            }
        }

        public Dictionary<string, object> ResetDemoTransactions(bool keepPrices)
        {
            var r = new Dictionary<string, object>();
            r["ok"] = false;
            r["error"] = "Reinicio deshabilitado: el sistema opera conectado a la Base de Datos Unificada en producción (no se borran datos).";
            return r;
        }

        // ==================== HELPERS ====================
        public static string Str(Dictionary<string, object> d, string k, string defVal)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return defVal;
            return Convert.ToString(d[k]);
        }

        public static int IntVal(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return 0;
            int v;
            if (int.TryParse(Convert.ToString(d[k], CultureInfo.InvariantCulture), out v)) return v;
            double dv;
            if (double.TryParse(Convert.ToString(d[k], CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out dv))
                return (int)Math.Round(dv);
            return 0;
        }

        public static double Num(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return 0;
            if (d[k] is int) return (int)d[k];
            if (d[k] is long) return (long)d[k];
            if (d[k] is double) return (double)d[k];
            if (d[k] is decimal) return (double)(decimal)d[k];
            string s = Convert.ToString(d[k], CultureInfo.InvariantCulture).Trim();
            double v;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return Math.Round(v, 2);
            s = s.Replace(".", "").Replace(",", ".");
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return Math.Round(v, 2);
            return 0;
        }

        public static double Num3(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return 0;
            string s = Convert.ToString(d[k], CultureInfo.InvariantCulture).Trim().Replace(",", ".");
            double v;
            if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) return Math.Round(v, 3);
            return 0;
        }

        public static bool Bool(Dictionary<string, object> d, string k, bool defVal)
        {
            if (d == null || !d.ContainsKey(k) || d[k] == null) return defVal;
            if (d[k] is bool) return (bool)d[k];
            string s = Convert.ToString(d[k]).ToLowerInvariant();
            if (s == "true" || s == "1") return true;
            if (s == "false" || s == "0") return false;
            return defVal;
        }

        public static List<object> GetObjList(Dictionary<string, object> db, string key)
        {
            if (!db.ContainsKey(key) || db[key] == null)
            {
                var empty = new List<object>();
                db[key] = empty;
                return empty;
            }
            var list = db[key] as List<object>;
            if (list != null) return list;

            var converted = new List<object>();
            IEnumerable en = db[key] as IEnumerable;
            if (en != null && !(db[key] is string))
            {
                foreach (object o in en) converted.Add(o);
            }
            db[key] = converted;
            return converted;
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null)
            {
                var empty = new Dictionary<string, object>();
                if (d != null) d[key] = empty;
                return empty;
            }
            var sub = d[key] as Dictionary<string, object>;
            if (sub != null) return sub;
            var empty2 = new Dictionary<string, object>();
            d[key] = empty2;
            return empty2;
        }

        public static void AddAudit(Dictionary<string, object> db, string usuario, string accion, string modulo, string detalle, Dictionary<string, object> extra)
        {
            var list = GetObjList(db, "auditoria");
            var row = new Dictionary<string, object>();
            row["id"] = "AUD-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
            row["fechaHora"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            row["hora"] = DateTime.Now.ToString("HH:mm");
            row["usuario"] = string.IsNullOrWhiteSpace(usuario) ? "Sistema" : usuario;
            row["modulo"] = modulo;
            row["accion"] = accion;
            row["detalle"] = detalle;
            if (extra != null) row["extra"] = extra;
            list.Insert(0, row);
            if (list.Count > 500) list.RemoveRange(500, list.Count - 500);
        }

        public static int NextSeq(Dictionary<string, object> db, string seqName, int startAt)
        {
            var seqs = GetDict(db, "secuencias");
            int cur = IntVal(seqs, seqName);
            if (cur < startAt) cur = startAt;
            int next = cur + 1;
            seqs[seqName] = next;
            return next;
        }

        public static string GetSectorPrefix(string rubroOrSector)
        {
            string k = (rubroOrSector ?? "ALMACEN").Trim().ToUpperInvariant()
                .Replace("Á", "A").Replace("É", "E").Replace("Í", "I")
                .Replace("Ó", "O").Replace("Ú", "U").Replace("Ñ", "N");
            if (k.StartsWith("CARN")) return "C";
            if (k.StartsWith("FIAMB") || k.StartsWith("QUESO")) return "F";
            if (k.StartsWith("VERD") || k.StartsWith("FRUT")) return "V";
            if (k.StartsWith("PAN")) return "P";
            return "A";
        }

        public static string NextArticleCodeForSector(Dictionary<string, object> db, string rubroOrSector)
        {
            string pref = GetSectorPrefix(rubroOrSector);
            var used = new HashSet<int>();
            if (db != null)
            {
                var arts = GetObjList(db, "articulos");
                foreach (object o in arts)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string ci = Str(d, "codigoInterno", "").Trim().ToUpperInvariant();
                    if (ci.Length <= pref.Length || !ci.StartsWith(pref)) continue;
                    string rest = ci.Substring(pref.Length);
                    bool allDigits = true;
                    for (int i = 0; i < rest.Length; i++)
                    {
                        if (!char.IsDigit(rest[i])) { allDigits = false; break; }
                    }
                    if (!allDigits) continue;
                    int num;
                    if (int.TryParse(rest, out num) && num > 0) used.Add(num);
                }
            }
            // Buscar el menor número disponible >= 1 para rellenar huecos dejados por cambios de sector sin tocar otros artículos
            int candidate = 1;
            while (used.Contains(candidate)) candidate++;
            return pref + candidate.ToString("D4");
        }

        public static void GetBalanzaRangeForSector(string rubroOrSector, out int minPlu, out int maxPlu)
        {
            string k = (rubroOrSector ?? "ALMACEN").Trim().ToUpperInvariant()
                .Replace("Á", "A").Replace("É", "E").Replace("Í", "I")
                .Replace("Ó", "O").Replace("Ú", "U").Replace("Ñ", "N");
            if (k.StartsWith("CARN")) { minPlu = 1; maxPlu = 399; return; }
            if (k.StartsWith("FIAMB") || k.StartsWith("QUESO")) { minPlu = 400; maxPlu = 799; return; }
            if (k.StartsWith("VERD") || k.StartsWith("FRUT")) { minPlu = 800; maxPlu = 899; return; }
            if (k.StartsWith("PAN")) { minPlu = 900; maxPlu = 999; return; }
            minPlu = 1000; maxPlu = 1999;
        }

        public static string NextBalanzaCodeForSector(Dictionary<string, object> db, string rubroOrSector)
        {
            int minPlu, maxPlu;
            GetBalanzaRangeForSector(rubroOrSector, out minPlu, out maxPlu);
            var used = new HashSet<int>();
            int maxUsedInRange = minPlu - 1;
            if (db != null)
            {
                foreach (object o in GetObjList(db, "articulos"))
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string cb = Str(d, "codigoBarras", "").Trim();
                    if (string.IsNullOrEmpty(cb)) continue;
                    int val;
                    if (int.TryParse(cb, out val) && val > 0)
                    {
                        used.Add(val);
                        if (val >= minPlu && val <= maxPlu && val > maxUsedInRange)
                            maxUsedInRange = val;
                    }
                }
            }
            int next = maxUsedInRange + 1;
            if (next <= maxPlu && !used.Contains(next))
                return next.ToString(CultureInfo.InvariantCulture);
            for (int c = minPlu; c <= maxPlu; c++)
            {
                if (!used.Contains(c)) return c.ToString(CultureInfo.InvariantCulture);
            }
            int fallback = maxPlu + 1;
            while (used.Contains(fallback)) fallback++;
            return fallback.ToString(CultureInfo.InvariantCulture);
        }

        public static bool IsCentroReceptorName(string nombre)
        {
            if (string.IsNullOrWhiteSpace(nombre)) return false;
            string k = nombre.Trim().ToLowerInvariant()
                .Replace("á", "a").Replace("é", "e").Replace("í", "i")
                .Replace("ó", "o").Replace("ú", "u").Replace("ñ", "n");
            return k.Contains("casa central")
                || k.Contains("cocina")
                || k.Contains("decomiso")
                || k.Contains("frigorifico")
                || k.Contains("produccion")
                || k.Contains("planta");
        }

        public static List<object> GetRazonesSociales(Dictionary<string, object> db)
        {
            if (db == null) return new List<object>();
            var arca = GetDict(db, "arcaConfig");
            return GetObjList(arca, "razonesSociales");
        }

        public static Dictionary<string, object> GetRazonSocialForSucursal(Dictionary<string, object> db, string sucursalId)
        {
            if (db == null || string.IsNullOrWhiteSpace(sucursalId)) return null;
            var razones = GetRazonesSociales(db);
            foreach (object o in razones)
            {
                var rs = o as Dictionary<string, object>;
                if (rs == null) continue;
                var asig = GetStrList(rs, "sucursalesAsignadas");
                foreach (string s in asig)
                {
                    if (string.Equals(s, sucursalId, StringComparison.OrdinalIgnoreCase))
                        return rs;
                }
            }
            return null;
        }

        public static List<string> GetStrList(Dictionary<string, object> d, string key)
        {
            var res = new List<string>();
            if (d == null || !d.ContainsKey(key) || d[key] == null) return res;
            IEnumerable en = d[key] as IEnumerable;
            if (en == null || d[key] is string) return res;
            foreach (object item in en)
            {
                if (item != null) res.Add(Convert.ToString(item));
            }
            return res;
        }

        public static List<int> ParsePvList(object raw)
        {
            var res = new List<int>();
            if (raw == null) return res;
            var seen = new HashSet<int>();
            if (raw is IEnumerable && !(raw is string))
            {
                foreach (object item in (IEnumerable)raw)
                {
                    int n;
                    if (item != null && int.TryParse(Convert.ToString(item).Trim(), out n) && n > 0 && seen.Add(n))
                        res.Add(n);
                }
                return res;
            }
            string s = Convert.ToString(raw).Trim();
            if (string.IsNullOrEmpty(s)) return res;
            string[] parts = s.Split(new char[] { ',', ';', ' ', '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string pt in parts)
            {
                int n;
                if (int.TryParse(pt.Trim(), out n) && n > 0 && seen.Add(n))
                    res.Add(n);
            }
            return res;
        }

        public static List<int> GetPuntosVentaForSucursal(Dictionary<string, object> db, string sucursalId)
        {
            var res = new List<int>();
            if (db == null || string.IsNullOrWhiteSpace(sucursalId)) return res;
            var rs = GetRazonSocialForSucursal(db, sucursalId);
            if (rs != null)
            {
                var pvsRs = GetDict(rs, "puntosVentaPorSucursal");
                if (pvsRs.ContainsKey(sucursalId))
                {
                    var parsed = ParsePvList(pvsRs[sucursalId]);
                    if (parsed.Count > 0) return parsed;
                }
            }
            var arca = GetDict(db, "arcaConfig");
            var pvs = GetDict(arca, "puntosVentaPorSucursal");
            if (pvs.ContainsKey(sucursalId))
            {
                var parsed = ParsePvList(pvs[sucursalId]);
                if (parsed.Count > 0) return parsed;
            }
            foreach (object o in GetObjList(db, "sucursales"))
            {
                var s = o as Dictionary<string, object>;
                if (s != null && string.Equals(Str(s, "id", ""), sucursalId, StringComparison.OrdinalIgnoreCase))
                {
                    if (s.ContainsKey("puntosVentaArca"))
                    {
                        var parsed = ParsePvList(s["puntosVentaArca"]);
                        if (parsed.Count > 0) return parsed;
                    }
                    int single = IntVal(s, "puntoVentaArca");
                    if (single > 0) res.Add(single);
                    return res;
                }
            }
            return res;
        }

        public static int GetPuntoVentaForSucursal(Dictionary<string, object> db, string sucursalId, int preferredPcPv)
        {
            var list = GetPuntosVentaForSucursal(db, sucursalId);
            if (preferredPcPv > 0)
            {
                if (list.Count == 0 || list.Contains(preferredPcPv)) return preferredPcPv;
            }
            return list.Count > 0 ? list[0] : 0;
        }

        public static int GetPuntoVentaForSucursal(Dictionary<string, object> db, string sucursalId)
        {
            return GetPuntoVentaForSucursal(db, sucursalId, 0);
        }

        public static bool IsArcaConfigurada(Dictionary<string, object> db, string sucursalId, string appDataDir)
        {
            if (db == null) return false;
            var arca = GetDict(db, "arcaConfig");
            var razones = GetObjList(arca, "razonesSociales");
            if (razones.Count > 0)
            {
                Dictionary<string, object> rs = !string.IsNullOrWhiteSpace(sucursalId)
                    ? GetRazonSocialForSucursal(db, sucursalId)
                    : null;
                if (rs == null) return false;
                if (!Bool(rs, "habilitadoFiscal", false)) return false;
                string modoRs = Str(rs, "modo", "NO_CONFIGURADO").ToUpperInvariant();
                if (modoRs != "HOMOLOGACION" && modoRs != "PRODUCCION") return false;
                string cuitRs = Str(rs, "cuit", "").Replace("-", "").Trim();
                if (cuitRs.Length != 11) return false;
                bool hasCert = Bool(rs, "certificadoCargado", false) && Bool(rs, "clavePrivadaCargada", false);
                if (!hasCert && !string.IsNullOrEmpty(appDataDir))
                    hasCert = ArcaWsClient.HasUsableCertificate(appDataDir, rs);
                if (!hasCert) return false;
                return GetPuntosVentaForSucursal(db, sucursalId).Count > 0;
            }

            // Compatibilidad legacy cuando aún no se cargaron razonesSociales
            if (!Bool(arca, "habilitadoFiscal", false)) return false;
            string modo = Str(arca, "modo", "NO_CONFIGURADO").ToUpperInvariant();
            if (modo != "HOMOLOGACION" && modo != "PRODUCCION") return false;
            string cuit = Str(arca, "cuit", "").Replace("-", "").Trim();
            if (cuit.Length != 11) return false;
            string cert = Str(arca, "certificadoRuta", Str(arca, "certificadoAlias", "")).Trim();
            if (string.IsNullOrEmpty(cert)) return false;
            if (!Bool(arca, "clavePrivadaCargada", false)) return false;

            if (!string.IsNullOrEmpty(sucursalId))
            {
                if (GetPuntosVentaForSucursal(db, sucursalId).Count == 0) return false;
            }
            return true;
        }

        public static bool IsArcaConfigurada(Dictionary<string, object> db, string sucursalId)
        {
            return IsArcaConfigurada(db, sucursalId, null);
        }

        public static string HashSecretSha256(string username, string secret)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes("MIGNANI-OFFLINE-v4|" + (username ?? "").Trim().ToLowerInvariant() + "|" + (secret ?? ""));
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // ==================== SEED INITIAL DATABASE ====================
        private Dictionary<string, object> BuildInitialDatabase(bool includeDemoDayMovements)
        {
            var db = new Dictionary<string, object>();
            db["revision"] = 1;
            db["updatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

            var seqs = new Dictionary<string, object>();
            seqs["ticket_SUC-01"] = 1002;
            seqs["ticket_SUC-02"] = 2000;
            seqs["ticket_SUC-03"] = 3000;
            seqs["arca_FB_1"] = 450;
            seqs["arca_FA_1"] = 120;
            seqs["arca_NC_1"] = 15;
            seqs["retiro"] = 301;
            seqs["egreso"] = 501;
            seqs["cierre"] = 10;
            seqs["compra"] = 800;
            seqs["interpase"] = 900;
            db["secuencias"] = seqs;

            // Configuración ARCA (deshabilitada legalmente hasta cargar certificado, clave privada y punto de venta fiscal)
            var arca = new Dictionary<string, object>();
            arca["modo"] = "NO_CONFIGURADO";
            arca["habilitadoFiscal"] = false;
            arca["razonSocial"] = "CARNES MIGNANI S.R.L.";
            arca["nombreFantasia"] = "MIGNANI — Carnes Premiadas";
            arca["cuit"] = "";
            arca["condicionIva"] = "IVA Responsable Inscripto";
            arca["ingresosBrutos"] = "";
            arca["inicioActividades"] = "";
            arca["domicilioFiscal"] = "";
            arca["certificadoAlias"] = "";
            arca["certificadoRuta"] = "";
            arca["clavePrivadaRuta"] = "";
            arca["clavePrivadaCargada"] = false;
            arca["simularSinConexion"] = false;
            arca["puntosVentaPorSucursal"] = new Dictionary<string, object>();
            arca["razonesSociales"] = new List<object>();
            db["arcaConfig"] = arca;

            // Sucursales
            var sucursales = new List<object>();
            sucursales.Add(MakeSucursal("SUC-01", "Sucursal 1 — Centro", "Av. San Martín 1450", 1, false));
            sucursales.Add(MakeSucursal("SUC-02", "Sucursal 2 — Norte", "Av. Libertador 2890", 2, false));
            sucursales.Add(MakeSucursal("SUC-03", "Sucursal 3 — Sur", "Belgrano 620", 3, false));
            sucursales.Add(MakeSucursal("FRIGO", "Frigorífico / Producción", "Parque Industrial Ruta 6", 4, true));
            db["sucursales"] = sucursales;

            // Usuarios, Cajeros y Supervisores (con Llaveros Code128)
            var usuarios = new List<object>();
            usuarios.Add(MakeUser("u-admin", "admin", "Administrador General", "ADMIN", "1234", "SUP-ADMIN-9901", true, ""));
            usuarios.Add(MakeUser("u-sup1", "martin", "Martín Gómez (Supervisor Gral.)", "SUPERVISOR", "9999", "SUP-MG-4821", true, ""));
            usuarios.Add(MakeUser("u-enc1", "laura", "Laura Fernández (Encargada Suc. 1)", "SUPERVISOR", "5555", "SUP-LF-7734", true, "SUC-01"));
            usuarios.Add(MakeUser("u-caj1", "lucas", "Lucas Sosa (Cajero)", "CAJERO", "1111", "", false, "SUC-01"));
            usuarios.Add(MakeUser("u-caj2", "camila", "Camila Ruiz (Cajera)", "CAJERO", "2222", "", false, "SUC-02"));
            db["usuarios"] = usuarios;

            // Artículos desde catalogo_base.json (1595 productos reales) con precios por sucursal
            var articulos = LoadAndPriceCatalog();
            db["articulos"] = articulos;
            db["historialPrecios"] = new List<object>();
            db["promociones"] = BuildInitialPromociones(articulos);

            // Empleados RRHH
            var empleados = new List<object>();
            empleados.Add(MakeEmpleado("EMP-01", "Lucas", "Sosa", "38451220", "Cajero", "SUC-01", "Administración / Caja", 780000));
            empleados.Add(MakeEmpleado("EMP-02", "Diego", "Quiroga", "33910445", "Cortador Principal", "SUC-01", "Carne", 950000));
            empleados.Add(MakeEmpleado("EMP-03", "Camila", "Ruiz", "40112889", "Cajera", "SUC-02", "Administración / Caja", 780000));
            empleados.Add(MakeEmpleado("EMP-04", "Matías", "Benítez", "36778214", "Fiambrero", "SUC-01", "Fiambre", 810000));
            empleados.Add(MakeEmpleado("EMP-05", "Sofía", "Mendoza", "41552310", "Repositora / Verdulería", "SUC-01", "Verduras", 740000));
            empleados.Add(MakeEmpleado("EMP-06", "Hernán", "Paz", "35201998", "Repartidor Delivery", "SUC-01", "Reparto", 790000));
            db["empleados"] = empleados;

            // Clientes (Mostrador, Cuenta Corriente y Delivery)
            var clientes = new List<object>();
            clientes.Add(MakeCliente("CLI-CF", "Consumidor Final", "", "Consumidor Final", "", "", 0, 0, false));
            clientes.Add(MakeCliente("CLI-01", "Parrilla Don Julio S.R.L.", "30-71122334-9", "IVA Responsable Inscripto", "11-4582-9910", "Palermo 4680", 900000, 145000, true));
            clientes.Add(MakeCliente("CLI-02", "Restaurante El Buen Corte", "30-70998877-5", "IVA Responsable Inscripto", "11-5214-3302", "Av. Corrientes 3120", 500000, 488000, true));
            clientes.Add(MakeCliente("CLI-03", "Rotisería San Martín", "20-32456789-4", "Responsable Monotributo", "11-6011-7741", "San Martín 915", 400000, 54000, true));
            clientes.Add(MakeCliente("CLI-04", "Familia Pereyra (Delivery)", "28994112", "Consumidor Final", "11-5889-1204", "Belgrano 742 Piso 3B", 200000, 0, true));
            clientes.Add(MakeCliente("CLI-05", "Comedor Industrial Sur", "30-68991234-1", "IVA Responsable Inscripto", "11-4222-8100", "Hipólito Yrigoyen 2100", 1200000, 210000, true));
            db["clientes"] = clientes;

            // Proveedores (para Mini-Puesto Administrativo de Sucursal y Administración)
            var proveedores = new List<object>();
            proveedores.Add(MakeProveedor("PROV-01", "Abastecedora Mercado Central", "30-65443322-1", "Verduras", "11-4488-1002"));
            proveedores.Add(MakeProveedor("PROV-02", "Panificadora San José", "20-25884110-7", "Panadería", "11-4611-2930"));
            proveedores.Add(MakeProveedor("PROV-03", "Lácteos y Fiambres del Sur", "30-71002938-4", "Fiambre", "11-5032-4411"));
            proveedores.Add(MakeProveedor("PROV-04", "Distribuidora Mayorista Almacén", "30-69887123-8", "Almacén", "11-4755-9012"));
            proveedores.Add(MakeProveedor("PROV-05", "Papelera y Bolsas Express", "27-31224890-2", "Insumos", "11-5910-3321"));
            db["proveedores"] = proveedores;

            db["cajasAbiertas"] = new Dictionary<string, object>();
            db["cierresCaja"] = new List<object>();
            db["ventas"] = new List<object>();
            db["movimientosCajaSucursal"] = new List<object>();
            db["tesoreriaRetirosPendientes"] = new List<object>();
            db["tesoreriaMovimientos"] = new List<object>();
            db["rrhhNovedades"] = new List<object>();
            db["compras"] = new List<object>();
            db["interpases"] = new List<object>();
            db["auditoria"] = new List<object>();
            db["impresiones"] = new List<object>();

            if (includeDemoDayMovements)
            {
                SeedDemoDayOnSucursal1(db);
            }

            return db;
        }

        private void SeedDemoDayOnSucursal1(Dictionary<string, object> db)
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            string turnoId = "TURNO-SUC01-DEMO";
            var cajas = GetDict(db, "cajasAbiertas");

            var caja1 = new Dictionary<string, object>();
            caja1["turnoId"] = turnoId;
            caja1["puestoKey"] = "SUC-01__CAJA-01";
            caja1["cajaNumero"] = "Caja 01";
            caja1["sucursalId"] = "SUC-01";
            caja1["sucursalNombre"] = "Sucursal 1 — Centro";
            caja1["cajeroId"] = "u-caj1";
            caja1["cajeroNombre"] = "Lucas Sosa (Cajero)";
            caja1["fechaApertura"] = today;
            caja1["horaApertura"] = "08:00";
            caja1["fondoInicial"] = 50000.0;
            caja1["observaciones"] = "Turno Mañana";
            cajas["SUC-01__CAJA-01"] = caja1;

            // Semilla: 1 Cierre de Caja de Sucursal 2 pendiente de revisión para probar el Módulo de Arqueo en Admin
            var cierresDemo = GetObjList(db, "cierresCaja");
            var ciePend = new Dictionary<string, object>();
            ciePend["id"] = "CIE-10";
            ciePend["numero"] = 10;
            ciePend["turnoId"] = "TURNO-SUC02-AYER";
            ciePend["puestoKey"] = "SUC-02__CAJA-01";
            ciePend["cajaNumero"] = "Caja 01";
            ciePend["sucursalId"] = "SUC-02";
            ciePend["sucursalNombre"] = "Sucursal 2 — Norte";
            ciePend["cajero"] = "Camila Ruiz (Cajera)";
            ciePend["fechaApertura"] = today;
            ciePend["horaApertura"] = "07:30";
            ciePend["fechaCierre"] = today;
            ciePend["horaCierre"] = "13:30";
            ciePend["fondoInicial"] = 40000.0;
            ciePend["efectivoEsperado"] = 155000.0;
            ciePend["efectivoContado"] = 152500.0;
            ciePend["efectivoDeclaradoCajero"] = 152500.0;
            ciePend["diferenciaEfectivo"] = -2500.0;
            ciePend["tarjetaEsperada"] = 68000.0;
            ciePend["tarjetaContada"] = 66000.0;
            ciePend["tarjetaDeclaradaCajero"] = 66000.0;
            ciePend["diferenciaTarjeta"] = -2000.0;
            ciePend["transferenciaEsperada"] = 22000.0;
            ciePend["transferenciaContada"] = 22000.0;
            ciePend["ventasCtaCte"] = 15000.0;
            ciePend["cobrosCtaCteEfectivo"] = 0.0;
            ciePend["totalRetiros"] = 30000.0;
            ciePend["totalEgresos"] = 5000.0;
            ciePend["egresosEfectivo"] = 5000.0;
            ciePend["totalVentasMostrador"] = 255000.0;
            ciePend["totalJustificado"] = 250500.0;
            ciePend["diferencia"] = -4500.0;
            ciePend["diferenciaOriginalCajero"] = -4500.0;
            ciePend["totalVentasDelivery"] = 18400.0;
            ciePend["estadoArqueo"] = "PENDIENTE_REVISION";
            ciePend["resultadoArqueo"] = "PENDIENTE";
            var resDetDemo = new Dictionary<string, object>();
            var pmDemo = new Dictionary<string, object>();
            pmDemo["EFECTIVO"] = 150000.0; pmDemo["TARJETA"] = 68000.0; pmDemo["TRANSFERENCIA"] = 22000.0; pmDemo["CUENTA_CORRIENTE"] = 15000.0;
            resDetDemo["porMetodo"] = pmDemo;
            resDetDemo["retiros"] = new List<object> { "[11:15] #300 Camila Ruiz - Sobre mediodía: $ 30.000,00" };
            resDetDemo["egresos"] = new List<object> { "[10:20] Bolsas camiseta y rollos térmicos: $ 5.000,00" };
            resDetDemo["delivery"] = new List<object> { "[12:10] #0002-00002001 Comedor Industrial Sur: $ 18.400,00" };
            resDetDemo["anulados"] = new List<object> { "[11:42] #0002-00001998 ($ 9.200,00) · Motivo: Error de peso en etiqueta de balanza · Aut: Martín Gómez" };
            ciePend["totalAnuladosCount"] = 1;
            ciePend["totalAnuladosMonto"] = 9200.0;
            ciePend["resumenDetalle"] = resDetDemo;
            cierresDemo.Add(ciePend);

            // Semilla: 2 cierres históricos ya arqueados para visualizar el ranking de Cajeros y Faltantes
            var cieHist1 = new Dictionary<string, object>();
            cieHist1["id"] = "CIE-9";
            cieHist1["numero"] = 9;
            cieHist1["turnoId"] = "TURNO-SUC01-AYER";
            cieHist1["puestoKey"] = "SUC-01__CAJA-01";
            cieHist1["cajaNumero"] = "Caja 01";
            cieHist1["sucursalId"] = "SUC-01";
            cieHist1["sucursalNombre"] = "Sucursal 1 — Centro";
            cieHist1["cajero"] = "Lucas Sosa (Cajero)";
            cieHist1["fechaApertura"] = today;
            cieHist1["horaApertura"] = "07:00";
            cieHist1["fechaCierre"] = today;
            cieHist1["horaCierre"] = "13:00";
            cieHist1["fondoInicial"] = 50000.0;
            cieHist1["efectivoEsperado"] = 180000.0;
            cieHist1["efectivoContado"] = 178200.0;
            cieHist1["efectivoDeclaradoCajero"] = 178200.0;
            cieHist1["diferenciaEfectivo"] = -1800.0;
            cieHist1["tarjetaEsperada"] = 92000.0;
            cieHist1["tarjetaContada"] = 92000.0;
            cieHist1["tarjetaDeclaradaCajero"] = 92000.0;
            cieHist1["diferenciaTarjeta"] = 0.0;
            cieHist1["transferenciaEsperada"] = 30000.0;
            cieHist1["transferenciaContada"] = 30000.0;
            cieHist1["ventasCtaCte"] = 0.0;
            cieHist1["cobrosCtaCteEfectivo"] = 0.0;
            cieHist1["totalRetiros"] = 20000.0;
            cieHist1["totalEgresos"] = 4000.0;
            cieHist1["egresosEfectivo"] = 4000.0;
            cieHist1["totalVentasMostrador"] = 276000.0;
            cieHist1["totalJustificado"] = 274200.0;
            cieHist1["diferencia"] = -1800.0;
            cieHist1["diferenciaOriginalCajero"] = -1800.0;
            cieHist1["totalVentasDelivery"] = 0.0;
            cieHist1["estadoArqueo"] = "ARQUEADA";
            cieHist1["resultadoArqueo"] = "EN_CONTRA";
            cieHist1["arqueadoPor"] = "Arqueadora Central";
            cieHist1["fechaHoraArqueo"] = today + " 13:45";
            cieHist1["notasArqueo"] = "Faltante menor en arqueo de billetes";
            cierresDemo.Add(cieHist1);

            var cieHist2 = new Dictionary<string, object>();
            cieHist2["id"] = "CIE-8";
            cieHist2["numero"] = 8;
            cieHist2["turnoId"] = "TURNO-SUC03-AYER";
            cieHist2["puestoKey"] = "SUC-03__CAJA-01";
            cieHist2["cajaNumero"] = "Caja 01";
            cieHist2["sucursalId"] = "SUC-03";
            cieHist2["sucursalNombre"] = "Sucursal 3 — Sur";
            cieHist2["cajero"] = "Laura Fernández (Encargada Suc. 1)";
            cieHist2["fechaApertura"] = today;
            cieHist2["horaApertura"] = "08:00";
            cieHist2["fechaCierre"] = today;
            cieHist2["horaCierre"] = "14:00";
            cieHist2["fondoInicial"] = 45000.0;
            cieHist2["efectivoEsperado"] = 140000.0;
            cieHist2["efectivoContado"] = 140000.0;
            cieHist2["efectivoDeclaradoCajero"] = 140000.0;
            cieHist2["diferenciaEfectivo"] = 0.0;
            cieHist2["tarjetaEsperada"] = 75000.0;
            cieHist2["tarjetaContada"] = 75000.0;
            cieHist2["tarjetaDeclaradaCajero"] = 75000.0;
            cieHist2["diferenciaTarjeta"] = 0.0;
            cieHist2["transferenciaEsperada"] = 18000.0;
            cieHist2["transferenciaContada"] = 18000.0;
            cieHist2["ventasCtaCte"] = 0.0;
            cieHist2["cobrosCtaCteEfectivo"] = 0.0;
            cieHist2["totalRetiros"] = 15000.0;
            cieHist2["totalEgresos"] = 0.0;
            cieHist2["egresosEfectivo"] = 0.0;
            cieHist2["totalVentasMostrador"] = 203000.0;
            cieHist2["totalJustificado"] = 203000.0;
            cieHist2["diferencia"] = 0.0;
            cieHist2["diferenciaOriginalCajero"] = 0.0;
            cieHist2["totalVentasDelivery"] = 0.0;
            cieHist2["estadoArqueo"] = "ARQUEADA";
            cieHist2["resultadoArqueo"] = "CONTROLADA";
            cieHist2["arqueadoPor"] = "Arqueadora Central";
            cieHist2["fechaHoraArqueo"] = today + " 14:20";
            cieHist2["notasArqueo"] = "Caja exacta sin diferencias";
            cierresDemo.Add(cieHist2);

            // Venta Mostrador #1001 (Presupuesto Efectivo)
            var ventas = GetObjList(db, "ventas");
            var v1 = new Dictionary<string, object>();
            v1["id"] = "VTA-1001";
            v1["numero"] = "0001-00001001";
            v1["nroCorto"] = 1001;
            v1["turnoId"] = turnoId;
            v1["sucursalId"] = "SUC-01";
            v1["sucursalNombre"] = "Sucursal 1 — Centro";
            v1["fecha"] = today;
            v1["hora"] = "08:35";
            v1["cajero"] = "Lucas Sosa (Cajero)";
            v1["tipoComprobante"] = "PRESUPUESTO";
            v1["esDelivery"] = false;
            v1["clienteId"] = "CLI-CF";
            v1["clienteNombre"] = "Consumidor Final";
            v1["subtotal"] = 24700.0;
            v1["descuentoMonto"] = 0.0;
            v1["descuentoPct"] = 0.0;
            v1["total"] = 24700.0;
            v1["metodoPagoResumen"] = "EFECTIVO";
            v1["pagos"] = new List<object> { MakePago("EFECTIVO", 24700.0) };
            v1["estado"] = "ACTIVA";
            v1["items"] = new List<object>
            {
                MakeSaleItem("C0001", "1", "LOMO LISO", "Carne", "KG", 1.5, 13800.0, 20700.0),
                MakeSaleItem("A0001", "7790387013627", "YERBA MATE TARAGUI ROJA 500G", "Almacén", "UN", 1, 4000.0, 4000.0)
            };
            ventas.Add(v1);

            // Ticket Anulado con motivo registrado en el turno actual (para que figure en el cierre de caja)
            var vAnul = new Dictionary<string, object>();
            vAnul["id"] = "VTA-1000";
            vAnul["numero"] = "0001-00001000";
            vAnul["nroCorto"] = 1000;
            vAnul["turnoId"] = turnoId;
            vAnul["sucursalId"] = "SUC-01";
            vAnul["sucursalNombre"] = "Sucursal 1 — Centro";
            vAnul["fecha"] = today;
            vAnul["hora"] = "08:20";
            vAnul["cajero"] = "Lucas Sosa (Cajero)";
            vAnul["tipoComprobante"] = "PRESUPUESTO";
            vAnul["esDelivery"] = false;
            vAnul["clienteId"] = "CLI-CF";
            vAnul["clienteNombre"] = "Consumidor Final";
            vAnul["subtotal"] = 11000.0;
            vAnul["descuentoMonto"] = 0.0;
            vAnul["descuentoPct"] = 0.0;
            vAnul["total"] = 11000.0;
            vAnul["metodoPagoResumen"] = "EFECTIVO";
            vAnul["pagos"] = new List<object> { MakePago("EFECTIVO", 11000.0) };
            vAnul["estado"] = "ANULADA";
            vAnul["anuladaHora"] = "08:24";
            vAnul["anuladaPor"] = "Laura Fernández (Encargada Suc. 1)";
            vAnul["anuladaMotivo"] = "Cliente cambió corte por Lomo Liso";
            vAnul["items"] = new List<object>
            {
                MakeSaleItem("C0004", "4", "NALGA", "Carne", "KG", 1.0, 11000.0, 11000.0)
            };
            ventas.Add(vAnul);

            // Venta Delivery #1002 (NO suma a venta mostrador, SÍ sale en bloque Delivery de caja!)
            var v2 = new Dictionary<string, object>();
            v2["id"] = "VTA-1002";
            v2["numero"] = "0001-00001002";
            v2["nroCorto"] = 1002;
            v2["turnoId"] = turnoId;
            v2["sucursalId"] = "SUC-01";
            v2["sucursalNombre"] = "Sucursal 1 — Centro";
            v2["fecha"] = today;
            v2["hora"] = "09:15";
            v2["cajero"] = "Lucas Sosa (Cajero)";
            v2["tipoComprobante"] = "PRESUPUESTO";
            v2["esDelivery"] = true;
            v2["direccionEntrega"] = "San Martín 915";
            v2["repartidor"] = "Hernán Paz";
            v2["clienteId"] = "CLI-03";
            v2["clienteNombre"] = "Rotisería San Martín";
            v2["subtotal"] = 39600.0;
            v2["descuentoMonto"] = 0.0;
            v2["descuentoPct"] = 0.0;
            v2["total"] = 39600.0;
            v2["metodoPagoResumen"] = "TRANSFERENCIA";
            v2["pagos"] = new List<object> { MakePago("TRANSFERENCIA", 39600.0) };
            v2["estado"] = "ACTIVA";
            v2["items"] = new List<object>
            {
                MakeSaleItem("C0004", "4", "NALGA", "Carne", "KG", 3.6, 11000.0, 39600.0)
            };
            ventas.Insert(0, v2);

            // Un Retiro a Tesorería de ejemplo
            var movs = GetObjList(db, "movimientosCajaSucursal");
            var ret = new Dictionary<string, object>();
            ret["id"] = "RET-301";
            ret["numero"] = 301;
            ret["turnoId"] = turnoId;
            ret["sucursalId"] = "SUC-01";
            ret["sucursalNombre"] = "Sucursal 1 — Centro";
            ret["fecha"] = today;
            ret["hora"] = "09:40";
            ret["grupo"] = "RETIRO";
            ret["tipo"] = "RETIRO_TESORERIA";
            ret["concepto"] = "Alivio de caja mañana (Sobre #1)";
            ret["responsable"] = "Laura Fernández";
            ret["cajero"] = "Lucas Sosa (Cajero)";
            ret["monto"] = 15000.0;
            ret["afectaEfectivo"] = true;
            movs.Add(ret);

            var tesPend = GetObjList(db, "tesoreriaRetirosPendientes");
            var tp = new Dictionary<string, object>();
            tp["id"] = "TP-301";
            tp["retiroSucursalId"] = "RET-301";
            tp["numero"] = 301;
            tp["sucursalId"] = "SUC-01";
            tp["sucursalNombre"] = "Sucursal 1 — Centro";
            tp["fecha"] = today;
            tp["hora"] = "09:40";
            tp["monto"] = 15000.0;
            tp["responsable"] = "Laura Fernández";
            tp["observaciones"] = "Alivio de caja mañana (Sobre #1)";
            tp["estado"] = "PENDIENTE";
            tesPend.Add(tp);

            // Un Gasto Diario de ejemplo
            var gas = new Dictionary<string, object>();
            gas["id"] = "EGR-501";
            gas["numero"] = 501;
            gas["turnoId"] = turnoId;
            gas["sucursalId"] = "SUC-01";
            gas["sucursalNombre"] = "Sucursal 1 — Centro";
            gas["fecha"] = today;
            gas["hora"] = "10:05";
            gas["grupo"] = "EGRESO";
            gas["tipo"] = "GASTO_SUCURSAL";
            gas["categoria"] = "Limpieza e Higiene";
            gas["concepto"] = "Lavandina y rollos para mostrador";
            gas["responsable"] = "Lucas Sosa (Cajero)";
            gas["cajero"] = "Lucas Sosa (Cajero)";
            gas["monto"] = 3500.0;
            gas["afectaEfectivo"] = true;
            movs.Insert(0, gas);
        }

        private static Dictionary<string, object> MakePago(string metodo, double monto)
        {
            var d = new Dictionary<string, object>();
            d["metodo"] = metodo;
            d["monto"] = monto;
            return d;
        }

        private static Dictionary<string, object> MakeSaleItem(string ci, string cb, string nom, string sector, string unidad, double cant, double pu, double sub)
        {
            var d = new Dictionary<string, object>();
            d["codigoInterno"] = ci;
            d["codigoBarras"] = cb;
            d["nombre"] = nom;
            d["sector"] = sector;
            d["unidad"] = unidad;
            d["cantidad"] = cant;
            d["precioUnitario"] = pu;
            d["subtotal"] = sub;
            return d;
        }

        private static Dictionary<string, object> MakeSucursal(string id, string nombre, string direccion, int pv, bool esProd)
        {
            var d = new Dictionary<string, object>();
            d["id"] = id;
            d["nombre"] = nombre;
            d["direccion"] = direccion;
            d["puntoVentaArca"] = pv;
            d["esProduccion"] = esProd;
            d["activa"] = true;
            return d;
        }

        private static Dictionary<string, object> MakeUser(string id, string username, string nombre, string rol, string pin, string llavero, bool cambiarPrecios, string sucursalFija)
        {
            var d = new Dictionary<string, object>();
            d["id"] = id;
            d["username"] = username;
            d["nombre"] = nombre;
            d["rol"] = rol; // ADMIN | SUPERVISOR | CAJERO
            d["pin"] = pin;
            d["llaveroCodigo"] = llavero;
            d["cambiarPreciosSucursal"] = cambiarPrecios;
            d["sucursalAsignada"] = sucursalFija;
            d["activo"] = true;
            return d;
        }

        private static Dictionary<string, object> MakeEmpleado(string id, string nombre, string apellido, string dni, string puesto, string sucId, string sector, double sueldo)
        {
            var d = new Dictionary<string, object>();
            d["id"] = id;
            d["nombre"] = nombre;
            d["apellido"] = apellido;
            d["dni"] = dni;
            d["puesto"] = puesto;
            d["sucursalId"] = sucId;
            d["sector"] = sector;
            d["sueldoBase"] = sueldo;
            d["activo"] = true;
            return d;
        }

        private static Dictionary<string, object> MakeCliente(string id, string nombre, string cuitDni, string condIva, string tel, string dir, double limite, double saldo, bool ctaCteHab)
        {
            var d = new Dictionary<string, object>();
            d["id"] = id;
            d["nombre"] = nombre;
            d["cuitDni"] = cuitDni;
            d["condicionIva"] = condIva;
            d["telefono"] = tel;
            d["direccion"] = dir;
            d["limiteCredito"] = limite;
            d["saldoActual"] = saldo;
            d["habilitaCtaCte"] = ctaCteHab;
            d["activo"] = true;
            return d;
        }

        private static Dictionary<string, object> MakeProveedor(string id, string nombre, string cuit, string sector, string tel)
        {
            var d = new Dictionary<string, object>();
            d["id"] = id;
            d["nombre"] = nombre;
            d["cuit"] = cuit;
            d["sectorDefault"] = sector;
            d["telefono"] = tel;
            d["saldoPendiente"] = 0.0;
            d["activo"] = true;
            return d;
        }

        public static List<object> BuildInitialPromociones(List<object> articulos)
        {
            var promos = new List<object>();
            Dictionary<string, object> artYerba = null;
            Dictionary<string, object> artNalga = null;
            Dictionary<string, object> artLomo = null;

            foreach (object o in articulos)
            {
                var a = o as Dictionary<string, object>;
                if (a == null) continue;
                string nom = Str(a, "nombre", "").ToUpperInvariant();
                bool pes = Bool(a, "esPesable", false);
                if (artYerba == null && !pes && nom.Contains("YERBA MATE TARAGUI")) artYerba = a;
                if (artNalga == null && pes && nom.Contains("NALGA")) artNalga = a;
                if (artLomo == null && pes && nom.Contains("LOMO LISO")) artLomo = a;
            }

            if (artYerba != null)
            {
                var p1 = new Dictionary<string, object>();
                p1["id"] = "PROMO-01";
                p1["nombre"] = "Oferta 3x2 en Yerba";
                p1["tipoPromo"] = "NXM"; // NXM | SEGUNDA_UNIDAD_PCT | PRECIO_POR_CANTIDAD
                p1["codigoInterno"] = Str(artYerba, "codigoInterno", "");
                p1["articuloNombre"] = Str(artYerba, "nombre", "");
                p1["unidad"] = "UN";
                p1["sucursalId"] = "TODAS";
                p1["lleva"] = 3;
                p1["paga"] = 2;
                p1["cantidadMinima"] = 3.0;
                p1["nuevoPrecioUnitario"] = 0.0;
                p1["pctDescuento"] = 0.0;
                p1["activa"] = true;
                p1["autorizadoPor"] = "Administración";
                promos.Add(p1);
            }

            if (artNalga != null)
            {
                double baseN = Num(artNalga, "precioBase");
                double mayorN = Math.Round((baseN * 0.90) / 50.0) * 50.0;
                var p2 = new Dictionary<string, object>();
                p2["id"] = "PROMO-02";
                p2["nombre"] = "Precio x Cantidad (+3 KG)";
                p2["tipoPromo"] = "PRECIO_POR_CANTIDAD";
                p2["codigoInterno"] = Str(artNalga, "codigoInterno", "");
                p2["articuloNombre"] = Str(artNalga, "nombre", "");
                p2["unidad"] = "KG";
                p2["sucursalId"] = "TODAS";
                p2["lleva"] = 0;
                p2["paga"] = 0;
                p2["cantidadMinima"] = 3.0;
                p2["nuevoPrecioUnitario"] = mayorN > 0 ? mayorN : 9900.0;
                p2["pctDescuento"] = 0.0;
                p2["activa"] = true;
                p2["autorizadoPor"] = "Administración";
                promos.Add(p2);
            }

            if (artLomo != null)
            {
                double baseL = Num(artLomo, "precioBase");
                double mayorL = Math.Round((baseL * 0.91) / 50.0) * 50.0;
                var p3 = new Dictionary<string, object>();
                p3["id"] = "PROMO-03";
                p3["nombre"] = "Mayorista Lomo (+3 KG)";
                p3["tipoPromo"] = "PRECIO_POR_CANTIDAD";
                p3["codigoInterno"] = Str(artLomo, "codigoInterno", "");
                p3["articuloNombre"] = Str(artLomo, "nombre", "");
                p3["unidad"] = "KG";
                p3["sucursalId"] = "TODAS";
                p3["lleva"] = 0;
                p3["paga"] = 0;
                p3["cantidadMinima"] = 3.0;
                p3["nuevoPrecioUnitario"] = mayorL > 0 ? mayorL : 12500.0;
                p3["pctDescuento"] = 0.0;
                p3["activa"] = true;
                p3["autorizadoPor"] = "Administración";
                promos.Add(p3);
            }

            return promos;
        }

        private List<object> LoadAndPriceCatalog()
        {
            var result = new List<object>();
            if (!File.Exists(_baseCatalogPath))
            {
                return result;
            }

            string raw = File.ReadAllText(_baseCatalogPath, Encoding.UTF8);
            var arr = _json.Deserialize<List<object>>(raw);
            if (arr == null) return result;

            int idx = 0;
            foreach (object o in arr)
            {
                var item = o as Dictionary<string, object>;
                if (item == null) continue;

                string ci = Str(item, "codigoInterno", "P" + idx).Trim().ToUpperInvariant();
                string cb = Str(item, "codigoBarras", "").Trim();
                string nom = Str(item, "nombre", "ARTICULO").Trim();
                string rubroRaw = Str(item, "rubro", "ALMACEN").Trim().ToUpperInvariant();
                bool pesable = Bool(item, "esPesable", false);

                string sector = NormalizeSectorLabel(Str(item, "sector", rubroRaw));
                double iva = Num(item, "iva") > 0 ? Num(item, "iva") : ((rubroRaw == "CARNE" || rubroRaw == "VERDURA" || rubroRaw == "VERDULERIA" || rubroRaw == "PANADERIA") ? 10.5 : 21.0);
                double basePrice = item.ContainsKey("precioBase") ? Num(item, "precioBase") : 0.0;

                var preciosSuc = new Dictionary<string, object>();
                if (item.ContainsKey("preciosSucursal") && item["preciosSucursal"] is Dictionary<string, object>)
                {
                    foreach (var kv in (Dictionary<string, object>)item["preciosSucursal"])
                    {
                        double pv = Num((Dictionary<string, object>)item["preciosSucursal"], kv.Key);
                        if (!string.IsNullOrWhiteSpace(kv.Key) && pv > 0) preciosSuc[kv.Key] = pv;
                    }
                }

                var art = new Dictionary<string, object>();
                art["codigoInterno"] = ci;
                art["codigoBarras"] = cb;
                art["nombre"] = nom;
                art["rubro"] = rubroRaw;
                art["sector"] = sector;
                art["esPesable"] = pesable;
                art["iva"] = iva;
                art["precioBase"] = basePrice;
                art["preciosSucursal"] = preciosSuc;
                art["preciosUpdatedAt"] = new Dictionary<string, object>();
                art["activo"] = true;
                result.Add(art);
                idx++;
            }
            return result;
        }

        public static string NormalizeSectorLabel(string raw)
        {
            string u = (raw ?? "").Trim().ToUpperInvariant();
            if (u.Contains("CARN")) return "Carne";
            if (u.Contains("FIAMB") || u.Contains("LACT")) return "Fiambre";
            if (u.Contains("VERD") || u.Contains("FRUT")) return "Verduras";
            if (u.Contains("PAN")) return "Panadería";
            return "Almacén";
        }

        private static double RoundFriendly(double v)
        {
            if (v <= 0) return 1000;
            return Math.Round(v / 50.0) * 50.0;
        }

        private static double EstimateRealisticPrice(string ci, string nom, string rubro, bool pesable, int idx)
        {
            string up = nom.ToUpperInvariant();
            if (rubro == "CARNE")
            {
                if (up.Contains("LOMO") || up.Contains("PECETO")) return 13800;
                if (up.Contains("ASADO") || up.Contains("VACIO") || up.Contains("MATAMBRE") || up.Contains("ENTRA")) return 11900;
                if (up.Contains("NALGA") || up.Contains("CUADRIL") || up.Contains("BOLA") || up.Contains("COLITA")) return 11000;
                if (up.Contains("PICADA") || up.Contains("AGUJA") || up.Contains("FALDA") || up.Contains("OSOBUCO")) return 7600;
                if (up.Contains("POLLO") || up.Contains("SUPREMA") || up.Contains("PATA")) return 6400;
                if (up.Contains("CERDO") || up.Contains("BONDIOLA") || up.Contains("PECHITO")) return 8900;
                if (up.Contains("CHORI") || up.Contains("MORCILL")) return 7200;
                return 9500 + ((idx % 6) * 300);
            }
            if (rubro == "FIAMBRE")
            {
                if (up.Contains("JAMON CRUDO") || up.Contains("BONDIOLA") || up.Contains("SARDO") || up.Contains("REGGIANITO")) return 16500;
                if (up.Contains("JAMON") || up.Contains("QUESO") || up.Contains("TYBO") || up.Contains("MUZZA") || up.Contains("SALAME")) return 10800;
                if (up.Contains("MORTADELA") || up.Contains("PALETA") || up.Contains("CREMOSO")) return 7900;
                return pesable ? 9200 : 3400;
            }
            if (rubro == "VERDURA")
            {
                if (up.Contains("PAPA") || up.Contains("CEBOLLA") || up.Contains("ZAPALLO")) return 1400;
                if (up.Contains("TOMATE") || up.Contains("MORRON") || up.Contains("PALTA")) return 3200;
                return 1900 + ((idx % 5) * 250);
            }
            if (rubro == "PANADERIA")
            {
                if (up.Contains("FACTURA") || up.Contains("MEDIALUNA")) return 4800;
                if (up.Contains("PAN")) return 2600;
                return 3100;
            }
            // ALMACEN
            if (up.Contains("YERBA")) return 4000;
            if (up.Contains("ACEITE") || up.Contains("VINO") || up.Contains("VODKA") || up.Contains("SMIRNOFF") || up.Contains("FERNET")) return 6800;
            if (up.Contains("LECHE") || up.Contains("GASEOSA") || up.Contains("COCA") || up.Contains("CERVEZA")) return 2300;
            if (up.Contains("CAFE") || up.Contains("NESCAFE") || up.Contains("HELADO") || up.Contains("JABON LIQUIDO")) return 5900;
            if (up.Contains("JUGO") || up.Contains("CHOCO ARROZ") || up.Contains("TIC TAC")) return 750;
            return 1800 + ((idx % 9) * 350);
        }
    }
}
