// ============================================================================
// Shared Suite Helper — Usuario Activo, Permisos Granulares (Ver / Editar),
// Catálogos Compartidos (Sucursales + Tipos de Egresos), Auditoría e IA
// Servido desde HubServer (http://127.0.0.1:48760/shared-suite.js) con CORS *
// ============================================================================
(function () {
  const HUB_ORIGIN = "http://127.0.0.1:48760";
  const INTERPASES_ADMIN_URL = "http://127.0.0.1:48772/api/admin/interpases-data";
  const SB_URL = "https://poapdyxqowccorwlenkn.supabase.co";
  const SB_KEY = "sb_publishable_2A9eDD078ymrjiQTMUJkfw_UTHURcpA";

  const DEFAULT_SECTORS = ["Carne", "Fiambre", "Verduras", "Panadería", "Almacén"];

  const DEFAULT_EXPENSE_TYPES = [
    { id: "mercaderia_hacienda", label: "Mercadería / Hacienda" },
    { id: "pago_proveedor", label: "Pago a Proveedor" },
    { id: "gasto_operativo", label: "Gasto Operativo" },
    { id: "servicios", label: "Servicios (Luz / Gas / Agua / Internet)" },
    { id: "alquileres", label: "Alquileres" },
    { id: "insumos_descartables", label: "Insumos y Descartables" },
    { id: "mantenimiento", label: "Mantenimiento y Reparaciones" },
    { id: "combustible_logistica", label: "Combustible y Logística" },
    { id: "limpieza_higiene", label: "Limpieza e Higiene" },
    { id: "impuestos_tasas", label: "Impuestos y Tasas" },
    { id: "adelanto_empleado", label: "Adelanto / Pago a Personal" },
    { id: "retiro_socios", label: "Retiro de Socios" },
    { id: "deposito_bancario", label: "Depósito Bancario" },
    { id: "otro", label: "Otros Egresos" }
  ];

  function slugify(text) {
    return String(text || "")
      .normalize("NFD")
      .replace(/[\u0300-\u036f]/g, "")
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, "_")
      .replace(/^_+|_+$/g, "") || "otro";
  }

  function normalizeBranchKey(text) {
    return String(text || "")
      .normalize("NFD")
      .replace(/[\u0300-\u036f]/g, "")
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, " ")
      .trim();
  }

  function normalizeSector(raw, customList) {
    const clean = String(raw || "").trim();
    if (!clean) return "General";
    const key = normalizeBranchKey(clean);
    const list = Array.isArray(customList) && customList.length ? customList : DEFAULT_SECTORS;
    for (const s of list) {
      const sk = normalizeBranchKey(s);
      if (sk === key || sk === key + "s" || sk + "s" === key) return s;
    }
    if (key.includes("carn") || key.includes("frigo") || key.includes("hacienda")) return "Carne";
    if (key.includes("fiambr") || key.includes("lacteo") || key.includes("queso")) return "Fiambre";
    if (key.includes("verdur") || key.includes("frut")) return "Verduras";
    if (key.includes("panad") || key.includes("factur")) return "Panadería";
    if (key.includes("almac") || key.includes("bebid") || key.includes("kiosco")) return "Almacén";
    return clean;
  }

  function encodeSectorDetalle(sector, detalle) {
    const cleanDet = String(detalle || "").replace(/^\[SECTOR:[^\]]+\]\s*/i, "").trim();
    const sec = String(sector || "").trim();
    if (!sec || sec === "General") return cleanDet;
    return "[SECTOR:" + sec + "] " + cleanDet;
  }

  function parseSectorDetalle(detalle, fallbackRubro, customSectors) {
    const raw = String(detalle || "");
    const m = raw.match(/^\[SECTOR:([^\]]+)\]\s*([\s\S]*)$/i);
    if (m) {
      return {
        sector: normalizeSector(m[1], customSectors),
        detalle: m[2].trim(),
      };
    }
    // Intentar inferir sector desde rubro si coincide con un sector conocido
    if (fallbackRubro) {
      const rk = normalizeBranchKey(fallbackRubro);
      const list = Array.isArray(customSectors) && customSectors.length ? customSectors : DEFAULT_SECTORS;
      for (const s of list) {
        const sk = normalizeBranchKey(s);
        if (rk === sk || rk.includes(sk) || sk.includes(rk)) {
          return { sector: s, detalle: raw.trim() };
        }
      }
    }
    return { sector: "General", detalle: raw.trim() };
  }

  window.SuiteAutoRefresh = function (fn, intervalMs) {
    // Mínimo 60s para evitar consumo excesivo de egress en Supabase manteniendo las vistas actualizadas
    const ms = Math.max(Number(intervalMs || 60000), 60000);
    return setInterval(() => {
      try {
        if (document.hidden) return;
        const active = document.activeElement;
        if (active && ["INPUT", "TEXTAREA", "SELECT"].includes(active.tagName)) return;
        const openModal = document.querySelector('[id^="modal-"]:not(.hidden)');
        if (openModal) return;
        fn();
      } catch (e) {}
    }, ms);
  };

  window.SuiteContext = {
    user: null,
    readyPromise: null,
    _guardModule: null,
    _guardApplied: false,

    async init() {
      try {
        const r = await fetch(HUB_ORIGIN + "/api/suite/auth-session", { cache: "no-store" });
        if (r.ok) {
          const d = await r.json();
          if (d && d.loggedIn && d.user) {
            this.user = d.user;
          } else {
            this.user = null;
          }
        }
      } catch (e) {}
      if (this._guardModule) {
        this._syncReadOnlyState(this._guardModule);
      }
      return this.user;
    },

    async ensureUser() {
      if (this.user) return this.user;
      if (!this.readyPromise) this.readyPromise = this.init();
      await this.readyPromise;
      this.readyPromise = null;
      return this.user;
    },

    getUserName() {
      if (this.user && this.user.nombre_completo) {
        return this.user.nombre_completo + (this.user.username ? " (" + this.user.username + ")" : "");
      }
      return "Operador";
    },

    getModuleAccess(moduleId) {
      if (!this.user) return "edit"; // fallback si aún no respondió el hub
      if (String(this.user.rol || "").toLowerCase() === "admin") return "edit";
      const list = Array.isArray(this.user.modulos_permitidos) ? this.user.modulos_permitidos : [];
      if (list.includes(moduleId) || list.includes(moduleId + ":edit")) return "edit";
      if (list.includes(moduleId + ":view")) return "view";
      return "none";
    },

    isReadOnly(moduleId) {
      return this.getModuleAccess(moduleId) === "view";
    },

    hasAlert(alertKey) {
      if (!this.user) return false;
      const ak = String(alertKey || "").trim().toLowerCase();
      if (!ak) return false;
      const list = Array.isArray(this.user.modulos_permitidos) ? this.user.modulos_permitidos : [];
      if (list.includes("alert_cfg:1")) {
        return list.includes("alert:" + ak);
      }
      if (String(this.user.rol || "").toLowerCase() === "admin") return true;
      if (ak === "sistema") return true;
      const modMap = {
        cuentas_corrientes: "cuentas-mayoristas",
        retiros_caja: "tesoreria",
        tesoreria_pagos: "tesoreria",
        cajas_arqueos: "cajas",
        interpases: "interpases",
      };
      const reqMod = modMap[ak];
      return !reqMod || this.getModuleAccess(reqMod) !== "none";
    },

    async applyReadOnlyGuard(moduleId) {
      this._guardModule = moduleId;
      await this.ensureUser();
      this._syncReadOnlyState(moduleId);
    },

    _syncReadOnlyState(moduleId) {
      const readOnly = this.isReadOnly(moduleId);
      if (!document.body) return;

      document.body.classList.toggle("suite-readonly", readOnly);
      let banner = document.getElementById("suite-readonly-banner");

      if (!readOnly) {
        if (banner) banner.remove();
        return;
      }

      if (!banner) {
        if (!document.getElementById("suite-readonly-style")) {
          const st = document.createElement("style");
          st.id = "suite-readonly-style";
          st.textContent = `
            body.suite-readonly [data-edit-only="true"],
            body.suite-readonly .suite-edit-only {
              display: none !important;
            }
          `;
          document.head.appendChild(st);
        }
        banner = document.createElement("div");
        banner.id = "suite-readonly-banner";
        banner.className = "no-print";
        banner.style.cssText =
          "position:sticky;top:0;z-index:9999;background:#0f172a;color:#e2e8f0;font-family:Inter,Segoe UI,sans-serif;font-size:12px;padding:7px 16px;display:flex;align-items:center;justify-content:center;gap:8px;border-bottom:2px solid #2563eb;";
        banner.innerHTML =
          '<span style="background:#2563eb;color:#fff;font-weight:700;padding:2px 8px;border-radius:999px;font-size:10px;letter-spacing:.04em;text-transform:uppercase;">Solo Lectura</span>' +
          "<span>Su usuario tiene permiso de consulta y búsqueda en este módulo. Las acciones de carga y edición están deshabilitadas.</span>";
        document.body.insertBefore(banner, document.body.firstChild);
      }

      const hideEditButtons = () => {
        if (!this.isReadOnly(moduleId)) return;
        const WRITE_RE = /^(?:\+\s*)?(?:nuevo|nueva|registrar|agregar|crear|guardar|editar|modificar|eliminar|borrar|anular|aprobar|rechazar|cierre de caja|cerrar caja|realizar cierre|confirmar|depositar|cobrar|endosar|rebotar|cargar|administrar sucursales|sincronizar|pago$)/i;
        const SAFE_RE = /(exportar|pdf|excel|imprimir|planilla|recibo|actualizar|recargar|buscar|ver|detalle|cerrar$|cancelar|volver|todos|historial|salir|panel|clientes|ventas|cheques|pagos y|precios|configuraci|gasto por|facturas|proveedores|liquidaci|novedades|nómina|resumen|control|bitácora|usuarios)/i;

        document.querySelectorAll("button, input[type='submit'], label").forEach((el) => {
          if (el.closest("#suite-readonly-banner")) return;
          if (el.getAttribute("data-edit-only") === "true" || el.classList.contains("suite-edit-only")) {
            el.style.display = "none";
            return;
          }
          if (el.tagName === "LABEL") {
            const hasFile = el.querySelector("input[type='file']");
            if (hasFile) el.style.display = "none";
            return;
          }
          if (el.closest("nav") || el.closest("aside")) return;
          const txt = (el.textContent || el.value || "").replace(/\s+/g, " ").trim();
          const title = (el.getAttribute("title") || "").trim();
          if (!txt && !title) return;
          if (SAFE_RE.test(txt) && !WRITE_RE.test(txt)) return;
          if (WRITE_RE.test(txt) || /^(editar|eliminar|anular|aprobar|rechazar)/i.test(title)) {
            el.style.display = "none";
          }
        });
      };

      hideEditButtons();
      if (!this._guardApplied) {
        this._guardApplied = true;
        const mo = new MutationObserver(() => hideEditButtons());
        mo.observe(document.body, { childList: true, subtree: true });

        const origFetch = window.fetch.bind(window);
        window.fetch = async (input, init) => {
          const method = String((init && init.method) || (input && input.method) || "GET").toUpperCase();
          const url = typeof input === "string" ? input : (input && input.url) || "";
          if (
            this.isReadOnly(moduleId) &&
            ["POST", "PUT", "PATCH", "DELETE"].includes(method) &&
            !url.includes("sistema_auditoria_logs") &&
            !url.includes("/api/suite/") &&
            !url.includes("/rpc/autenticar")
          ) {
            throw new Error("Acción bloqueada: su usuario tiene permiso de solo lectura en este módulo.");
          }
          return origFetch(input, init);
        };
      }
    },
  };

  window.SuiteMaster = {
    DEFAULT_EXPENSE_TYPES,
    DEFAULT_SECTORS,
    slugify,
    normalizeBranchKey,
    normalizeSector,
    encodeSectorDetalle,
    parseSectorDetalle,
    _lastAutoSyncAt: 0,
    _autoSyncPromise: null,

    async autoSyncBranches(sbClient, force) {
      const now = Date.now();
      if (!force && now - this._lastAutoSyncAt < 45000) return;
      if (this._autoSyncPromise) return this._autoSyncPromise;
      this._autoSyncPromise = (async () => {
        try {
          let extBranches = [];
          const r = await fetch(INTERPASES_ADMIN_URL + (force ? "?refresh=1" : ""), { cache: "no-store" });
          if (r.ok) {
            const j = await r.json();
            if (j && Array.isArray(j.sucursales)) extBranches = j.sucursales;
          }
          if (!extBranches.length) return;

          const { data: existing } = await sbClient.from("compras_sucursales").select("*");
          const list = Array.isArray(existing) ? existing : [];
          const byKey = new Map();
          list.forEach((b) => byKey.set(normalizeBranchKey(b.nombre), b));

          // 1. Incorporar automáticamente sucursales activas originales de Interpases que aún no estén en el Panel
          for (const s of extBranches) {
            const nombre = String(s.nombre || s.name || "").trim();
            if (!nombre) continue;
            if (String(s.rol || "").toUpperCase() === "ADMIN") continue;
            const key = normalizeBranchKey(nombre);
            if (!key || key === "admin" || key === "administrador") continue;
            if (!byKey.has(key)) {
              if (s.activa === false) continue;
              const codigo = String(s.id || s.codigo || nombre.slice(0, 8)).trim().toUpperCase();
              const ins = await sbClient
                .from("compras_sucursales")
                .insert({ nombre, codigo, activa: true })
                .select()
                .single();
              if (!ins.error && ins.data) byKey.set(key, ins.data);
            } else {
              // Si el Panel la tiene desactivada pero Interpases aún la tiene activa, propagar baja a Interpases
              const local = byKey.get(key);
              if (local && local.activa === false && s.activa !== false) {
                await this.syncBranchToInterpases({ nombre: local.nombre, activa: false });
              }
            }
          }

          // 2. Asegurar que toda sucursal activa creada en el Panel exista en Interpases
          const extKeys = new Set(extBranches.map((s) => normalizeBranchKey(s.nombre || s.name || "")));
          for (const b of list) {
            const key = normalizeBranchKey(b.nombre);
            if (!key || !b.activa || extKeys.has(key)) continue;
            await this.syncBranchToInterpases({ nombre: b.nombre, pin: "1234", activa: true });
          }
          this._lastAutoSyncAt = Date.now();
        } catch (e) {
          // Silencioso si el servicio local aún está calentando
        } finally {
          this._autoSyncPromise = null;
        }
      })();
      return this._autoSyncPromise;
    },

    async getBranches(sbClient, opts) {
      try {
        await this.autoSyncBranches(sbClient, false);
        const { data, error } = await sbClient
          .from("compras_sucursales")
          .select("*")
          .eq("activa", true)
          .order("nombre");
        if (!error && Array.isArray(data)) {
          if (opts && opts.includeNonSales) return data;
          return data.filter((b) => b.es_sucursal_venta !== false);
        }
      } catch (e) {}
      return [];
    },

    async getAllBranches(sbClient) {
      try {
        await this.autoSyncBranches(sbClient, false);
        const { data, error } = await sbClient
          .from("compras_sucursales")
          .select("*")
          .order("nombre");
        if (!error && Array.isArray(data)) return data;
      } catch (e) {}
      return [];
    },

    async getSectors(sbClient) {
      try {
        const { data, error } = await sbClient
          .from("sistema_config")
          .select("valor")
          .eq("clave", "sectores_empresa")
          .maybeSingle();
        if (!error && data && data.valor) {
          const parsed = JSON.parse(data.valor);
          if (Array.isArray(parsed) && parsed.length > 0) return parsed;
        }
      } catch (e) {}
      return DEFAULT_SECTORS.slice();
    },

    async saveSectors(sbClient, list) {
      const clean = Array.from(new Set(
        (Array.isArray(list) ? list : []).map((x) => String(x || "").trim()).filter(Boolean)
      ));
      const { error } = await sbClient.from("sistema_config").upsert({
        clave: "sectores_empresa",
        valor: JSON.stringify(clean),
        updated_at: new Date().toISOString(),
      });
      if (error) throw error;
      return clean;
    },

    async addSector(sbClient, name) {
      const clean = String(name || "").trim();
      if (!clean) throw new Error("Ingrese el nombre del sector.");
      const current = await this.getSectors(sbClient);
      if (current.some((s) => normalizeBranchKey(s) === normalizeBranchKey(clean))) return current;
      current.push(clean);
      const saved = await this.saveSectors(sbClient, current);
      if (window.SuiteAudit) {
        window.SuiteAudit.log("Sistema", "ALTA", "Sector " + clean, "Nuevo sector unificado de la empresa");
      }
      return saved;
    },

    async syncBranchToInterpases(branchPayload) {
      const payload = {
        nombre: String((branchPayload && branchPayload.nombre) || "").trim(),
        activa: branchPayload && branchPayload.activa !== undefined ? !!branchPayload.activa : true,
      };
      if (branchPayload && branchPayload.pin) payload.pin = String(branchPayload.pin).trim();
      if (branchPayload && branchPayload.esProduccion !== undefined) payload.esProduccion = !!branchPayload.esProduccion;
      if (!payload.nombre) return { ok: false };
      try {
        const r = await fetch("http://127.0.0.1:48772/api/admin/save-sucursal", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
        });
        if (r.ok) return await r.json();
      } catch (e) {}
      return { ok: false };
    },

    async addBranch(sbClient, nombre, codigo, opts) {
      const clean = String(nombre || "").trim();
      if (!clean) throw new Error("Ingrese el nombre de la sucursal.");
      const cod = String(codigo || "").trim().toUpperCase() || clean.slice(0, 8).toUpperCase();
      const esVenta = opts && opts.esSucursalVenta !== undefined ? !!opts.esSucursalVenta : !(opts && opts.esProduccion);
      const { data, error } = await sbClient
        .from("compras_sucursales")
        .insert({ nombre: clean, codigo: cod, activa: true, es_sucursal_venta: esVenta })
        .select()
        .single();
      if (error) throw error;

      const syncRes = await this.syncBranchToInterpases({
        nombre: clean,
        pin: (opts && opts.pin) ? String(opts.pin).trim() : "1234",
        esProduccion: !!(opts && opts.esProduccion),
        activa: true,
      });

      if (window.SuiteAudit) {
        window.SuiteAudit.log(
          "Sistema",
          "ALTA",
          "Sucursal " + clean,
          "Sucursal unificada creada (código " + cod + " · " + (esVenta ? "Ventas" : "Solo Interpases") + ")" + (syncRes && syncRes.ok ? " · sincronizada con Interpases" : "")
        );
      }
      return Object.assign({}, data, { interpasesSynced: !!(syncRes && syncRes.ok) });
    },

    async toggleBranchSales(sbClient, branch, esSucursalVenta) {
      const { error } = await sbClient
        .from("compras_sucursales")
        .update({ es_sucursal_venta: !!esSucursalVenta })
        .eq("id", branch.id);
      if (error) throw error;
      if (window.SuiteAudit) {
        window.SuiteAudit.log(
          "Sistema",
          "EDICIÓN",
          "Sucursal " + branch.nombre,
          esSucursalVenta ? "Habilitada como sucursal de ventas" : "Configurada como solo Interpases (no ventas)"
        );
      }
    },

    async toggleBranch(sbClient, branch, activa) {
      const { error } = await sbClient
        .from("compras_sucursales")
        .update({ activa: !!activa })
        .eq("id", branch.id);
      if (error) throw error;
      await this.syncBranchToInterpases({ nombre: branch.nombre, activa: !!activa });
      if (window.SuiteAudit) {
        window.SuiteAudit.log(
          "Sistema",
          "EDICIÓN",
          "Sucursal " + branch.nombre,
          activa ? "Sucursal activada en toda la empresa" : "Sucursal desactivada en toda la empresa"
        );
      }
    },

    async syncBranchesFromInterpases(sbClient) {
      let extBranches = [];
      try {
        const r = await fetch(INTERPASES_ADMIN_URL + "?refresh=1", { cache: "no-store" });
        if (r.ok) {
          const j = await r.json();
          if (j && Array.isArray(j.sucursales)) {
            extBranches = j.sucursales;
          }
        }
      } catch (e) {}

      const existing = await this.getAllBranches(sbClient);
      const existingKeys = new Set(existing.map((b) => normalizeBranchKey(b.nombre)));
      const extKeys = new Set(extBranches.map((s) => normalizeBranchKey(s.nombre || s.name || "")));
      let added = 0;
      let pushed = 0;

      // 1. Traer al Panel las sucursales que existan en Interpases
      for (const s of extBranches) {
        const nombre = String(s.nombre || s.name || "").trim();
        if (!nombre) continue;
        const key = normalizeBranchKey(nombre);
        if (!key || existingKeys.has(key)) continue;
        if (key === "admin" || key === "administrador") continue;
        if (String(s.rol || "").toUpperCase() === "ADMIN") continue;
        const codigo = String(s.id || s.codigo || nombre.slice(0, 8)).trim().toUpperCase();
        const res = await sbClient
          .from("compras_sucursales")
          .insert({ nombre, codigo, activa: s.activa !== false });
        if (!res.error) {
          existingKeys.add(key);
          added++;
        }
      }

      // 2. Enviar a Interpases las sucursales activas creadas en el Panel que falten allá
      for (const b of existing) {
        const key = normalizeBranchKey(b.nombre);
        if (!key || extKeys.has(key) || !b.activa) continue;
        const sr = await this.syncBranchToInterpases({ nombre: b.nombre, pin: "1234", activa: true });
        if (sr && sr.ok) {
          extKeys.add(key);
          pushed++;
        }
      }

      return { added, pushed, total: extBranches.length, branches: await this.getBranches(sbClient) };
    },

    async getExpenseTypes(sbClient) {
      try {
        const { data, error } = await sbClient
          .from("sistema_config")
          .select("valor")
          .eq("clave", "tipos_egreso_compartidos")
          .maybeSingle();
        if (!error && data && data.valor) {
          const parsed = JSON.parse(data.valor);
          if (Array.isArray(parsed) && parsed.length > 0) {
            return parsed;
          }
        }
      } catch (e) {}
      return DEFAULT_EXPENSE_TYPES.slice();
    },

    async saveExpenseTypes(sbClient, list) {
      const clean = (Array.isArray(list) ? list : [])
        .map((x) => {
          const label = String((typeof x === "string" ? x : x.label) || "").trim();
          const id = (typeof x === "object" && x.id) ? String(x.id).trim() : slugify(label);
          return label ? { id, label } : null;
        })
        .filter(Boolean);
      const { error } = await sbClient.from("sistema_config").upsert({
        clave: "tipos_egreso_compartidos",
        valor: JSON.stringify(clean),
        updated_at: new Date().toISOString(),
      });
      if (error) throw error;
      return clean;
    },

    async addExpenseType(sbClient, label) {
      const cleanLabel = String(label || "").trim();
      if (!cleanLabel) throw new Error("Ingrese el nombre del tipo de egreso.");
      const current = await this.getExpenseTypes(sbClient);
      const id = slugify(cleanLabel);
      if (current.some((x) => x.id === id || normalizeBranchKey(x.label) === normalizeBranchKey(cleanLabel))) {
        return current;
      }
      current.push({ id, label: cleanLabel });
      const saved = await this.saveExpenseTypes(sbClient, current);
      if (window.SuiteAudit) {
        window.SuiteAudit.log("Sistema", "ALTA", "Tipo de Egreso", "Nuevo tipo compartido: " + cleanLabel);
      }
      return saved;
    },

    async getInterpasesOverrides(sbClient) {
      try {
        if (sbClient && sbClient.from) {
          const { data, error } = await sbClient
            .from("sistema_config")
            .select("valor")
            .eq("clave", "interpases_correcciones")
            .maybeSingle();
          if (!error && data && data.valor) {
            const parsed = JSON.parse(data.valor);
            if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
          }
          return {};
        }
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq.interpases_correcciones&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            const parsed = JSON.parse(rows[0].valor);
            if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
          }
        }
      } catch (e) {}
      return {};
    },

    async saveInterpaseOverride(sbClient, interpaseId, patch, logEntry) {
      const id = String(interpaseId || "").trim();
      if (!id) throw new Error("Falta el número de interpase.");
      const current = await this.getInterpasesOverrides(sbClient);
      const prev = current[id] && typeof current[id] === "object" ? current[id] : {};
      const prevHist = Array.isArray(prev.historial) ? prev.historial.slice() : [];
      if (logEntry) {
        prevHist.unshift(
          Object.assign(
            {
              fecha: new Date().toLocaleString("es-AR", { hour12: false }),
              usuario: window.SuiteContext ? window.SuiteContext.getUserName() : "Operador",
            },
            logEntry
          )
        );
      }
      current[id] = Object.assign({}, prev, patch || {}, {
        historial: prevHist,
        updatedAt: new Date().toISOString(),
      });

      const payload = {
        clave: "interpases_correcciones",
        valor: JSON.stringify(current),
        updated_at: new Date().toISOString(),
      };

      if (sbClient && sbClient.from) {
        const { error } = await sbClient.from("sistema_config").upsert(payload);
        if (error) throw error;
      } else {
        const r = await fetch(SB_URL + "/rest/v1/sistema_config", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            Authorization: "Bearer " + SB_KEY,
            "Content-Type": "application/json",
            Prefer: "resolution=merge-duplicates,return=minimal",
          },
          body: JSON.stringify(payload),
        });
        if (!r.ok) throw new Error("No se pudo guardar la corrección (" + r.status + ")");
      }
      return current;
    },

    applyInterpasesOverrides(list, overrides) {
      if (!Array.isArray(list)) return [];
      const map = overrides && typeof overrides === "object" ? overrides : {};
      return list.map((raw) => {
        if (!raw || typeof raw !== "object") return raw;
        const id = String(raw.id || raw.numero || "").trim();
        const ov = id ? map[id] : null;
        if (!ov || typeof ov !== "object") return raw;
        const copy = Object.assign({}, raw);
        if (Array.isArray(ov.itemsEnviados)) copy.itemsEnviados = ov.itemsEnviados;
        if (Array.isArray(ov.itemsDevueltos)) copy.itemsDevueltos = ov.itemsDevueltos;
        if (ov.totalEnviado !== undefined) copy.totalEnviado = Number(ov.totalEnviado);
        if (ov.totalKgEnviado !== undefined) copy.totalKgEnviado = Number(ov.totalKgEnviado);
        if (ov.totalUnidEnviado !== undefined) copy.totalUnidEnviado = Number(ov.totalUnidEnviado);
        if (ov.totalDevuelto !== undefined) copy.totalDevuelto = Number(ov.totalDevuelto);
        if (ov.totalKgDevuelto !== undefined) copy.totalKgDevuelto = Number(ov.totalKgDevuelto);
        if (ov.totalUnidDevuelto !== undefined) copy.totalUnidDevuelto = Number(ov.totalUnidDevuelto);
        if (ov.sector !== undefined && ov.sector !== "") copy.sector = ov.sector;
        if (ov.observaciones !== undefined) copy.observaciones = ov.observaciones;
        if (ov.estado !== undefined && ov.estado !== "") copy.estado = ov.estado;
        copy.historialModificaciones = Array.isArray(ov.historial) ? ov.historial : [];
        copy._modificado = copy.historialModificaciones.length > 0;
        return copy;
      });
    },
  };

  window.SuiteAudit = {
    async log(modulo, accion, entidad, detalle, datosExtra) {
      try {
        const u = await window.SuiteContext.ensureUser();
        const payload = {
          usuario_id: u && u.id ? u.id : null,
          usuario_nombre: u && u.nombre_completo ? u.nombre_completo : "Operador",
          usuario_username: u && u.username ? u.username : null,
          modulo: String(modulo || "Sistema"),
          accion: String(accion || "OPERACIÓN").toUpperCase(),
          entidad: String(entidad || "-"),
          detalle: detalle ? String(detalle) : null,
          datos_extra: datosExtra || null,
        };
        await fetch(SB_URL + "/rest/v1/sistema_auditoria_logs", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            "Content-Type": "application/json",
            Prefer: "return=minimal",
          },
          body: JSON.stringify(payload),
        });
      } catch (e) {}
    },
  };

  const MAY_SB_URL = "https://gdkaavwxjemjcrwgjnaf.supabase.co";
  const MAY_SB_KEY = "sb_publishable_d9A9N-4Y-O7PjeIVoMNTvg_cUiA854l";

  window.SuiteAI = {
    fileToBase64(file) {
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve({ base64: String(reader.result || ""), mimeType: file.type || "image/jpeg" });
        reader.onerror = reject;
        reader.readAsDataURL(file);
      });
    },

    async _getSharedMayoristasToken(forceRefresh) {
      try {
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq.mayoristas_shared_session&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (!r.ok) return null;
        const rows = await r.json();
        if (!Array.isArray(rows) || !rows[0] || !rows[0].valor) return null;
        const sess = JSON.parse(rows[0].valor);
        if (!sess || !sess.refresh_token) return sess && sess.access_token ? sess.access_token : null;

        // Verificar si el JWT venció o si se pidió refresh forzado
        let needsRefresh = !!forceRefresh;
        if (!needsRefresh && sess.access_token) {
          try {
            const payload = JSON.parse(atob(sess.access_token.split(".")[1].replace(/-/g, "+").replace(/_/g, "/")));
            if (!payload.exp || payload.exp * 1000 < Date.now() + 60000) needsRefresh = true;
          } catch (e) {
            needsRefresh = true;
          }
        } else if (!sess.access_token) {
          needsRefresh = true;
        }

        if (!needsRefresh) return sess.access_token;

        const refResp = await fetch(MAY_SB_URL + "/auth/v1/token?grant_type=refresh_token", {
          method: "POST",
          headers: { apikey: MAY_SB_KEY, "Content-Type": "application/json" },
          body: JSON.stringify({ refresh_token: sess.refresh_token }),
        });
        if (!refResp.ok) return sess.access_token || null;
        const refData = await refResp.json();
        if (refData && refData.access_token) {
          const updated = {
            access_token: refData.access_token,
            refresh_token: refData.refresh_token || sess.refresh_token,
            user_id: (refData.user && refData.user.id) || sess.user_id || "",
            email: (refData.user && refData.user.email) || sess.email || "",
            updated_at: new Date().toISOString(),
          };
          fetch(SB_URL + "/rest/v1/sistema_config", {
            method: "POST",
            headers: {
              apikey: SB_KEY,
              Authorization: "Bearer " + SB_KEY,
              "Content-Type": "application/json",
              Prefer: "resolution=merge-duplicates,return=minimal",
            },
            body: JSON.stringify({
              clave: "mayoristas_shared_session",
              valor: JSON.stringify(updated),
              updated_at: updated.updated_at,
            }),
          }).catch(() => {});
          return refData.access_token;
        }
        return sess.access_token || null;
      } catch (e) {
        return null;
      }
    },

    async _callFallbackParseTicket(mode, imageBase64, mimeType) {
      const fnMode = mode === "check" ? "transfer" : "ticket";
      const invoke = async (token) => {
        const resp = await fetch(MAY_SB_URL + "/functions/v1/parse-ticket", {
          method: "POST",
          headers: {
            apikey: MAY_SB_KEY,
            Authorization: "Bearer " + token,
            "Content-Type": "application/json",
          },
          body: JSON.stringify({ mode: fnMode, imageBase64, mimeType }),
        });
        const json = await resp.json().catch(() => ({}));
        return { ok: resp.ok, status: resp.status, json };
      };

      let token = await this._getSharedMayoristasToken(false);
      if (!token) throw new Error("El servicio de lectura automática requiere iniciar sesión en el panel.");
      let res = await invoke(token);
      if (!res.ok && (res.status === 401 || res.status === 403)) {
        token = await this._getSharedMayoristasToken(true);
        if (token) res = await invoke(token);
      }
      if (!res.ok) {
        throw new Error((res.json && res.json.error) || "No se pudo interpretar la imagen.");
      }

      const raw = res.json || {};
      if (mode === "check") {
        const ref = String(raw.referencia_pago || "");
        const obs = String(raw.observaciones || "");
        const cuitMatch = (ref + " " + obs).match(/\b\d{2}-?\d{8}-?\d\b/);
        const fechaCobroMatch = (obs + " " + ref).match(/\b(20\d{2}-\d{2}-\d{2})\b/);
        return {
          numero_cheque: raw.numero_comprobante || "",
          banco: raw.banco || "",
          monto: Number(raw.monto || raw.total || 0),
          fecha_emision: raw.fecha || "",
          fecha_cobro: (fechaCobroMatch && fechaCobroMatch[1]) || raw.fecha || "",
          titular: raw.cliente_sugerido || raw.referencia_pago || "",
          cuit_librador: cuitMatch ? cuitMatch[0] : "",
          tipo_cheque: /echeq/i.test(obs + " " + ref) ? "echeq" : "diferido",
          observaciones: obs,
        };
      }
      const items = Array.isArray(raw.items) ? raw.items : [];
      const detalleAuto = items.length
        ? items.slice(0, 4).map((x) => x.producto || x.nombre).filter(Boolean).join(", ")
        : (raw.observaciones || "");
      return {
        fecha: raw.fecha || "",
        fecha_vencimiento: "",
        numero_comprobante: raw.numero_comprobante || "",
        tipo_comprobante: "Factura",
        proveedor_sugerido: raw.cliente_sugerido || "",
        detalle: detalleAuto,
        monto_total: Number(raw.total || raw.monto || 0),
        items,
      };
    },

    async scanDocument(mode, fileOrObj) {
      let imageBase64 = "";
      let mimeType = "image/jpeg";
      if (fileOrObj instanceof Blob || fileOrObj instanceof File) {
        const conv = await this.fileToBase64(fileOrObj);
        imageBase64 = conv.base64;
        mimeType = conv.mimeType;
      } else if (fileOrObj && typeof fileOrObj === "object") {
        imageBase64 = fileOrObj.base64 || fileOrObj.imageBase64 || "";
        mimeType = fileOrObj.mimeType || "image/jpeg";
      }

      // 1. Intentar con la Edge Function del Panel (usa clave en servidor Supabase)
      try {
        const resp = await fetch(SB_URL + "/functions/v1/parse-document", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            "Content-Type": "application/json",
          },
          body: JSON.stringify({ mode, imageBase64, mimeType }),
        });
        const json = await resp.json().catch(() => ({}));
        if (resp.ok && json && json.data) {
          return json.data;
        }
      } catch (e) {}

      // 2. Fallback automático y transparente a la Edge Function de Supabase con secreto activo
      return await this._callFallbackParseTicket(mode, imageBase64, mimeType);
    },

    async scanCheck(fileOrObj) {
      return this.scanDocument("check", fileOrObj);
    },

    async scanInvoice(fileOrObj) {
      return this.scanDocument("invoice", fileOrObj);
    },
  };

  window.SuiteAttachments = {
    async prepareFile(file) {
      if (!file) return null;
      if (file.type === "application/pdf") {
        if (file.size > 750 * 1024) {
          throw new Error("El archivo PDF supera el límite de 750 KB.");
        }
        const conv = await window.SuiteAI.fileToBase64(file);
        return { dataUrl: conv.base64, mimeType: "application/pdf", filename: file.name || "comprobante.pdf" };
      }
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onerror = reject;
        reader.onload = () => {
          const img = new Image();
          img.onerror = () => resolve({ dataUrl: String(reader.result || ""), mimeType: file.type || "image/jpeg", filename: file.name || "comprobante.jpg" });
          img.onload = () => {
            const maxDim = 1100;
            let w = img.width;
            let h = img.height;
            if (w > maxDim || h > maxDim) {
              if (w >= h) { h = Math.round((h * maxDim) / w); w = maxDim; }
              else { w = Math.round((w * maxDim) / h); h = maxDim; }
            }
            const canvas = document.createElement("canvas");
            canvas.width = w;
            canvas.height = h;
            const ctx = canvas.getContext("2d");
            ctx.drawImage(img, 0, 0, w, h);
            const dataUrl = canvas.toDataURL("image/jpeg", 0.74);
            resolve({ dataUrl, mimeType: "image/jpeg", filename: (file.name || "comprobante").replace(/\.[^.]+$/, "") + ".jpg" });
          };
          img.src = String(reader.result || "");
        };
        reader.readAsDataURL(file);
      });
    },

    async save(mod, recordId, fileOrPrepared) {
      if (!mod || !recordId || !fileOrPrepared) return false;
      const cleanId = String(recordId).trim();
      const prep = fileOrPrepared.dataUrl ? fileOrPrepared : await this.prepareFile(fileOrPrepared);
      if (!prep || !prep.dataUrl) return false;
      const nowIso = new Date().toISOString();
      const clave = "adjunto_" + mod + "_" + cleanId;
      const r = await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          Authorization: "Bearer " + SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave,
          valor: JSON.stringify({
            dataUrl: prep.dataUrl,
            mimeType: prep.mimeType || "image/jpeg",
            filename: prep.filename || "adjunto.jpg",
            savedAt: nowIso,
          }),
          updated_at: nowIso,
        }),
      });
      if (!r.ok) return false;

      // Actualizar índice liviano para saber qué registros tienen adjunto
      try {
        const idx = await this.listIds(mod);
        if (!idx.includes(cleanId)) {
          idx.unshift(cleanId);
          await fetch(SB_URL + "/rest/v1/sistema_config", {
            method: "POST",
            headers: {
              apikey: SB_KEY,
              Authorization: "Bearer " + SB_KEY,
              "Content-Type": "application/json",
              Prefer: "resolution=merge-duplicates,return=minimal",
            },
            body: JSON.stringify({
              clave: "adjuntos_index_" + mod,
              valor: JSON.stringify(idx.slice(0, 2000)),
              updated_at: nowIso,
            }),
          });
        }
      } catch (e) {}
      return true;
    },

    async listIds(mod) {
      try {
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq.adjuntos_index_" + encodeURIComponent(mod) + "&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            const parsed = JSON.parse(rows[0].valor);
            if (Array.isArray(parsed)) return parsed;
          }
        }
      } catch (e) {}
      return [];
    },

    async get(mod, recordId) {
      try {
        const clave = "adjunto_" + mod + "_" + String(recordId).trim();
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq." + encodeURIComponent(clave) + "&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            return JSON.parse(rows[0].valor);
          }
        }
      } catch (e) {}
      return null;
    },

    async openViewer(mod, recordId, title) {
      const existing = document.getElementById("suite-att-modal");
      if (existing) existing.remove();
      const overlay = document.createElement("div");
      overlay.id = "suite-att-modal";
      overlay.style.cssText =
        "position:fixed;inset:0;z-index:99999;background:rgba(15,23,42,0.82);display:flex;align-items:center;justify-content:center;padding:16px;font-family:Inter,Segoe UI,sans-serif;";
      overlay.innerHTML =
        '<div style="background:#fff;border-radius:16px;max-width:920px;width:100%;max-height:92vh;display:flex;flex-direction:column;overflow:hidden;box-shadow:0 25px 50px rgba(0,0,0,0.4);">' +
        '<div style="padding:14px 20px;background:#0f172a;color:#fff;display:flex;align-items:center;justify-content:space-between;gap:12px;">' +
        '<div style="font-weight:700;font-size:14px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">' + (title || "Comprobante Adjunto").replace(/</g, "&lt;") + "</div>" +
        '<div style="display:flex;align-items:center;gap:8px;">' +
        '<a id="suite-att-dl" href="#" download="comprobante.jpg" style="display:none;padding:6px 12px;border-radius:8px;background:#2563eb;color:#fff;font-size:12px;font-weight:700;text-decoration:none;">Descargar</a>' +
        '<button id="suite-att-close" style="background:transparent;border:none;color:#cbd5e1;font-size:22px;cursor:pointer;padding:0 6px;">&times;</button>' +
        "</div></div>" +
        '<div id="suite-att-body" style="padding:20px;overflow:auto;display:flex;align-items:center;justify-content:center;min-height:260px;background:#f8fafc;">' +
        '<span style="color:#64748b;font-size:13px;">Cargando archivo adjunto...</span>' +
        "</div></div>";
      document.body.appendChild(overlay);
      const closeFn = () => overlay.remove();
      overlay.addEventListener("click", (ev) => { if (ev.target === overlay) closeFn(); });
      document.getElementById("suite-att-close").onclick = closeFn;

      const att = await this.get(mod, recordId);
      const body = document.getElementById("suite-att-body");
      const dl = document.getElementById("suite-att-dl");
      if (!att || !att.dataUrl) {
        body.innerHTML = '<span style="color:#dc2626;font-size:13px;font-weight:600;">No se encontró un archivo adjunto guardado para este registro.</span>';
        return;
      }
      dl.href = att.dataUrl;
      dl.download = att.filename || "comprobante.jpg";
      dl.style.display = "inline-block";
      if (att.mimeType === "application/pdf") {
        body.innerHTML = '<iframe src="' + att.dataUrl + '" style="width:100%;height:74vh;border:none;border-radius:8px;"></iframe>';
      } else {
        body.innerHTML = '<img src="' + att.dataUrl + '" style="max-width:100%;max-height:74vh;border-radius:10px;box-shadow:0 4px 20px rgba(0,0,0,0.12);" />';
      }
    },
  };

  window.SuiteBackup = {
    TABLES: [
      { key: "compras_sucursales", label: "Sucursales" },
      { key: "compras_proveedores", label: "Proveedores" },
      { key: "compras_comprobantes", label: "Compras y Comprobantes" },
      { key: "compras_pagos", label: "Pagos a Proveedores" },
      { key: "tesoreria_cierres", label: "Tesorería — Cierres" },
      { key: "tesoreria_movimientos", label: "Tesorería — Movimientos" },
      { key: "tesoreria_pagos_pendientes", label: "Tesorería — Pagos Pendientes" },
      { key: "rrhh_empleados", label: "Empleados" },
      { key: "rrhh_novedades", label: "RRHH — Novedades" },
      { key: "rrhh_liquidaciones", label: "RRHH — Liquidaciones" },
      { key: "rrhh_prestamos", label: "RRHH — Préstamos y Cuotas" },
      { key: "rrhh_banco_horas", label: "RRHH — Banco de Horas" },
      { key: "rrhh_pagos", label: "RRHH — Pagos" },
      { key: "products", label: "Frigorífico — Productos" },
      { key: "clients", label: "Frigorífico — Clientes" },
      { key: "sales", label: "Frigorífico — Ventas" },
      { key: "sale_items", label: "Frigorífico — Detalle Ventas" },
      { key: "payments", label: "Frigorífico — Cobranzas" },
      { key: "checks", label: "Frigorífico — Cheques" },
      { key: "frigo_salidas_diarias", label: "Auditoría Frigorífico — Salidas" },
      { key: "frigo_salidas_items", label: "Auditoría Frigorífico — Ítems Salidas" },
      { key: "pos_articulos", label: "Sistema Ventas — Artículos" },
      { key: "pos_articulos_precios", label: "Sistema Ventas — Precios por Sucursal" },
      { key: "pos_historial_precios", label: "Sistema Ventas — Historial de Precios" },
      { key: "pos_promociones", label: "Sistema Ventas — Ofertas y Promociones" },
      { key: "pos_razones_sociales", label: "Sistema Ventas — Razones Sociales ARCA" },
      { key: "pos_config_general", label: "Sistema Ventas — Config. General" },
      { key: "pos_operadores", label: "Sistema Ventas — Usuarios de Caja" },
      { key: "pos_cajas_turnos", label: "Sistema Ventas — Turnos de Caja" },
      { key: "pos_ventas", label: "Sistema Ventas — Ventas POS" },
      { key: "pos_movimientos_caja", label: "Sistema Ventas — Movimientos de Caja" },
      { key: "pos_cierres_caja", label: "Sistema Ventas — Cierres y Arqueos" },
      { key: "pos_cobros_ctacte", label: "Sistema Ventas — Cobros Cta. Cte." },
      { key: "pos_auditoria", label: "Sistema Ventas — Auditoría POS" },
      { key: "pos_retiros_pendientes", label: "Sistema Ventas — Retiros Pendientes" },
    ],

    _todayISO() {
      const d = new Date();
      return d.getFullYear() + "-" + String(d.getMonth() + 1).padStart(2, "0") + "-" + String(d.getDate()).padStart(2, "0");
    },

    async _fetchTable(table) {
      const all = [];
      const pageSize = 1000;
      let offset = 0;
      while (offset < 20000) {
        const r = await fetch(SB_URL + "/rest/v1/" + table + "?select=*&limit=" + pageSize + "&offset=" + offset, {
          headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY },
          cache: "no-store",
        });
        if (!r.ok) break;
        const page = await r.json();
        if (!Array.isArray(page) || page.length === 0) break;
        all.push(...page);
        if (page.length < pageSize) break;
        offset += pageSize;
      }
      return all;
    },

    async listBackups() {
      try {
        const r = await fetch(SB_URL + "/rest/v1/sistema_config?clave=eq.backup_diario_index&select=valor", {
          headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY },
          cache: "no-store",
        });
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            const parsed = JSON.parse(rows[0].valor);
            if (Array.isArray(parsed)) return parsed;
          }
        }
      } catch (e) {}
      return [];
    },

    async getBackup(keyName) {
      const r = await fetch(SB_URL + "/rest/v1/sistema_config?clave=eq." + encodeURIComponent(keyName) + "&select=valor", {
        headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY },
        cache: "no-store",
      });
      if (!r.ok) return null;
      const rows = await r.json();
      if (Array.isArray(rows) && rows[0] && rows[0].valor) {
        return JSON.parse(rows[0].valor);
      }
      return null;
    },

    async runBackupNow(customSuffix) {
      const dateStr = this._todayISO();
      const clave = customSuffix ? ("backup_diario_" + dateStr + "_" + customSuffix) : ("backup_diario_" + dateStr);
      const data = {};
      const counts = {};
      let totalRows = 0;

      for (const t of this.TABLES) {
        try {
          const rows = await this._fetchTable(t.key);
          data[t.key] = rows;
          counts[t.key] = rows.length;
          totalRows += rows.length;
        } catch (e) {
          data[t.key] = [];
          counts[t.key] = 0;
        }
      }

      // Guardar también configuraciones de negocio (ventas diarias, ARCA, sectores, etc., excluyendo backups y adjuntos pesados)
      try {
        const cfgRows = await this._fetchTable("sistema_config");
        const bizCfg = cfgRows.filter(
          (r) =>
            r &&
            r.clave &&
            !String(r.clave).startsWith("backup_diario_") &&
            !String(r.clave).startsWith("adjunto_") &&
            r.clave !== "mayoristas_shared_session" &&
            r.clave !== "gemini_api_key"
        );
        data.sistema_config_negocio = bizCfg;
        counts.sistema_config_negocio = bizCfg.length;
        totalRows += bizCfg.length;
      } catch (e) {}

      const nowIso = new Date().toISOString();
      const snapshot = {
        version: "3.6.0",
        clave,
        fecha: dateStr,
        created_at: nowIso,
        total_rows: totalRows,
        counts,
        tables: data,
      };
      const serialized = JSON.stringify(snapshot);
      const sizeKb = Math.round((serialized.length / 1024) * 10) / 10;

      const saveResp = await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          Authorization: "Bearer " + SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({ clave, valor: serialized, updated_at: nowIso }),
      });
      if (!saveResp.ok) throw new Error("No se pudo guardar el respaldo en la base de datos.");

      const idx = await this.listBackups();
      const entry = { clave, fecha: dateStr, created_at: nowIso, total_rows: totalRows, size_kb: sizeKb, counts };
      const nextIdx = [entry].concat(idx.filter((x) => x && x.clave !== clave)).slice(0, 14);

      // Limpiar respaldos antiguos que salieron de la ventana de 14 días
      const keepKeys = new Set(nextIdx.map((x) => x.clave));
      for (const old of idx) {
        if (old && old.clave && !keepKeys.has(old.clave)) {
          fetch(SB_URL + "/rest/v1/sistema_config?clave=eq." + encodeURIComponent(old.clave), {
            method: "DELETE",
            headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY },
          }).catch(() => {});
        }
      }

      await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          Authorization: "Bearer " + SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave: "backup_diario_index",
          valor: JSON.stringify(nextIdx),
          updated_at: nowIso,
        }),
      });
      return entry;
    },

    async runDailyIfNeeded() {
      try {
        const today = this._todayISO();
        if (localStorage.getItem("suite_last_daily_backup") === today) return false;
        const idx = await this.listBackups();
        if (idx.some((x) => x && x.clave === "backup_diario_" + today)) {
          localStorage.setItem("suite_last_daily_backup", today);
          return false;
        }
        await this.runBackupNow();
        localStorage.setItem("suite_last_daily_backup", today);
        if (window.SuiteAudit) {
          window.SuiteAudit.log("Sistema", "RESPALDO", "Respaldo Diario Automático", "Copia automática guardada en base de datos (" + today + ")");
        }
        return true;
      } catch (e) {
        return false;
      }
    },

    async restoreBackup(clave, selectedTables) {
      const snap = await this.getBackup(clave);
      if (!snap || !snap.tables) throw new Error("No se encontró el respaldo seleccionado.");

      // Respaldo de seguridad previo antes de restaurar
      try { await this.runBackupNow("pre_restore_" + Date.now()); } catch (e) {}

      const targets = Array.isArray(selectedTables) && selectedTables.length
        ? selectedTables
        : Object.keys(snap.tables);
      const restored = {};

      for (const tbl of targets) {
        const rows = snap.tables[tbl];
        if (!Array.isArray(rows) || !rows.length) { restored[tbl] = 0; continue; }
        const destTable = tbl === "sistema_config_negocio" ? "sistema_config" : tbl;
        // Upsert en lotes de 100 filas
        let okCount = 0;
        for (let i = 0; i < rows.length; i += 100) {
          const chunk = rows.slice(i, i + 100);
          const r = await fetch(SB_URL + "/rest/v1/" + destTable, {
            method: "POST",
            headers: {
              apikey: SB_KEY,
              Authorization: "Bearer " + SB_KEY,
              "Content-Type": "application/json",
              Prefer: "resolution=merge-duplicates,return=minimal",
            },
            body: JSON.stringify(chunk),
          });
          if (r.ok) okCount += chunk.length;
        }
        restored[tbl] = okCount;
      }
      if (window.SuiteAudit) {
        window.SuiteAudit.log("Sistema", "RESTAURACIÓN", clave, "Datos restaurados desde respaldo: " + Object.keys(restored).join(", "));
      }
      return restored;
    },
  };

  window.SuiteCtaCteSales = {
    detectSectorFromProducts(items, customSectors) {
      const sectors = Array.isArray(customSectors) && customSectors.length ? customSectors : DEFAULT_SECTORS;
      const scores = { Carne: 0, Fiambre: 0, Verduras: 0, "Panadería": 0, "Almacén": 0 };
      const list = Array.isArray(items) ? items : [];
      for (const it of list) {
        const name = String((it && (it.producto || it.product_name || it.nombre)) || "")
          .normalize("NFD")
          .replace(/[\u0300-\u036f]/g, "")
          .toLowerCase();
        if (!name) continue;
        const w = Math.max(1, Number((it && (it.subtotal || it.monto)) || 1));
        if (/carne|asado|vacio|matambre|bife|cuadril|nalga|peceto|paleta(?!\s+cocida)|roast|bola|tapa|entrana|pechito|bondiola(?!\s+curada)|carre|costill|picada|cuarto|mocho|aguja|falda|lomo|pata|muslo|pollo|cerdo|novillo|vaca|ternera|media res|milanesa|chori|morcill|achur|chinchul|mollej|rinon|mondong|higad|lengua|osobuco|carnaza|marucha|colita|tortuguita|suprema|alita|pechuga|cordero|lechon/.test(name)) {
          scores.Carne += w;
        } else if (/jamon|queso|salame|mortadela|paleta cocida|panceta|bondiola curada|fiambre|tybo|cremoso|muzzarella|sardo|reggianito|salchicha|paty/.test(name)) {
          scores.Fiambre += w;
        } else if (/papa|cebolla|tomate|lechuga|zanahoria|zapallo|manzana|banana|naranja|limon|verdura|fruta|acelga|espinaca|morron|ajo|batata|choclo|palta/.test(name)) {
          scores.Verduras += w;
        } else if (/pan\b|panes|factura|medialuna|bizcocho|galleta|prepizza|panader|criollo|figazza|baguette/.test(name)) {
          scores["Panadería"] += w;
        } else if (/aceite|arroz|fideo|harina|azucar|yerba|gaseosa|agua|vino|cerveza|lata|almacen|pure|conserva|sal\b|condimento|carbon|leche|huevo/.test(name)) {
          scores["Almacén"] += w;
        } else {
          scores.Carne += w * 0.5;
        }
      }
      let best = "Carne";
      let bestScore = scores.Carne;
      for (const [k, sc] of Object.entries(scores)) {
        if (sc > bestScore) {
          best = k;
          bestScore = sc;
        }
      }
      return normalizeSector(best, sectors);
    },

    async getImputacionMap() {
      try {
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq.ctacte_tiques_imputacion&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            const parsed = JSON.parse(rows[0].valor);
            if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
          }
        }
      } catch (e) {}
      return {};
    },

    async _persistImputacionMap(map) {
      const nowIso = new Date().toISOString();
      const r = await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          Authorization: "Bearer " + SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave: "ctacte_tiques_imputacion",
          valor: JSON.stringify(map || {}),
          updated_at: nowIso,
        }),
      });
      return r.ok;
    },

    async saveImputacion(movId, patch) {
      const idStr = String(movId || "").trim();
      if (!idStr) return null;
      const map = await this.getImputacionMap();
      const prev = map[idStr] && typeof map[idStr] === "object" ? map[idStr] : {};
      const next = Object.assign({}, prev, patch || {}, {
        id: idStr,
        updated_at: new Date().toISOString(),
      });
      if (next.sucursal_nombre && !next.sucursal_key) {
        next.sucursal_key = normalizeBranchKey(next.sucursal_nombre);
      }
      map[idStr] = next;
      await this._persistImputacionMap(map);

      // Intentar reflejar también en ia_raw_json del movimiento en Mayoristas en segundo plano
      try {
        if (window.SuiteAI && window.SuiteAI._getSharedMayoristasToken && (next.sucursal_key !== undefined || next.sector !== undefined)) {
          const token = await window.SuiteAI._getSharedMayoristasToken(false);
          if (token) {
            const g = await fetch(MAY_SB_URL + "/rest/v1/movimientos?id=eq." + encodeURIComponent(idStr) + "&select=ia_raw_json", {
              headers: { apikey: MAY_SB_KEY, Authorization: "Bearer " + token },
              cache: "no-store",
            });
            if (g.ok) {
              const rows = await g.json();
              const curRaw = (Array.isArray(rows) && rows[0] && rows[0].ia_raw_json && typeof rows[0].ia_raw_json === "object")
                ? Object.assign({}, rows[0].ia_raw_json)
                : {};
              curRaw._imputacion_ventas = {
                sucursal_key: next.sucursal_key || "",
                sucursal_nombre: next.sucursal_nombre || "",
                sector: next.sector || "Carne",
              };
              await fetch(MAY_SB_URL + "/rest/v1/movimientos?id=eq." + encodeURIComponent(idStr), {
                method: "PATCH",
                headers: {
                  apikey: MAY_SB_KEY,
                  Authorization: "Bearer " + token,
                  "Content-Type": "application/json",
                  Prefer: "return=minimal",
                },
                body: JSON.stringify({ ia_raw_json: curRaw }),
              });
            }
          }
        }
      } catch (e) {}

      return next;
    },

    async getDailyOverrides(ym) {
      if (!ym) return {};
      try {
        const r = await fetch(
          SB_URL + "/rest/v1/sistema_config?clave=eq." + encodeURIComponent("ventas_ctacte_overrides_" + ym) + "&select=valor",
          { headers: { apikey: SB_KEY, Authorization: "Bearer " + SB_KEY }, cache: "no-store" }
        );
        if (r.ok) {
          const rows = await r.json();
          if (Array.isArray(rows) && rows[0] && rows[0].valor) {
            const parsed = JSON.parse(rows[0].valor);
            if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
          }
        }
      } catch (e) {}
      return {};
    },

    async saveDailyOverride(ym, cellKey, overrideObjOrNull) {
      if (!ym || !cellKey) return {};
      const cur = await this.getDailyOverrides(ym);
      if (overrideObjOrNull === null || overrideObjOrNull === undefined) {
        delete cur[cellKey];
      } else {
        cur[cellKey] = Object.assign({}, overrideObjOrNull, { updated_at: new Date().toISOString() });
      }
      const nowIso = new Date().toISOString();
      await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          Authorization: "Bearer " + SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave: "ventas_ctacte_overrides_" + ym,
          valor: JSON.stringify(cur),
          updated_at: nowIso,
        }),
      });
      return cur;
    },

    async fetchActiveTiquesForRange(startDate, endDate, customSectors) {
      const impMap = await this.getImputacionMap();
      let liveLoaded = false;
      let result = [];

      if (window.SuiteAI && window.SuiteAI._getSharedMayoristasToken) {
        try {
          const queryUrl =
            MAY_SB_URL +
            "/rest/v1/movimientos?tipo=eq.tique&anulado=eq.false" +
            (startDate ? "&fecha=gte." + encodeURIComponent(startDate) : "") +
            (endDate ? "&fecha=lte." + encodeURIComponent(endDate) : "") +
            "&select=id,cliente_id,fecha,monto,numero_comprobante,descripcion,ia_raw_json,clientes(nombre),tique_items(producto,cantidad,unidad,subtotal)" +
            "&order=fecha.desc,id.desc&limit=2000";

          let token = await window.SuiteAI._getSharedMayoristasToken(false);
          if (token) {
            let r = await fetch(queryUrl, {
              headers: { apikey: MAY_SB_KEY, Authorization: "Bearer " + token },
              cache: "no-store",
            });
            if (!r.ok && (r.status === 401 || r.status === 403)) {
              token = await window.SuiteAI._getSharedMayoristasToken(true);
              if (token) {
                r = await fetch(queryUrl, {
                  headers: { apikey: MAY_SB_KEY, Authorization: "Bearer " + token },
                  cache: "no-store",
                });
              }
            }
            if (r.ok) {
              const rows = await r.json();
              if (Array.isArray(rows)) {
                liveLoaded = true;
                let mapDirty = false;
                result = rows.map((m) => {
                  const idStr = String(m.id);
                  const saved = impMap[idStr] || {};
                  const rawImp = (m.ia_raw_json && typeof m.ia_raw_json === "object" && m.ia_raw_json._imputacion_ventas) || {};
                  const sucursalNombre = saved.sucursal_nombre || rawImp.sucursal_nombre || "";
                  const sucursalKey = saved.sucursal_key || rawImp.sucursal_key || (sucursalNombre ? normalizeBranchKey(sucursalNombre) : "");
                  const detectedSec = this.detectSectorFromProducts(m.tique_items || [], customSectors);
                  const sector = normalizeSector(saved.sector || rawImp.sector || detectedSec || "Carne", customSectors);
                  const clienteNombre = (m.clientes && m.clientes.nombre) || saved.cliente_nombre || "Cliente";
                  const merged = {
                    id: idStr,
                    cliente_id: m.cliente_id,
                    cliente_nombre: clienteNombre,
                    fecha: m.fecha,
                    monto: Number(m.monto || 0),
                    numero_comprobante: m.numero_comprobante || "",
                    descripcion: m.descripcion || "",
                    sucursal_key: sucursalKey,
                    sucursal_nombre: sucursalNombre,
                    sector: sector,
                    items: Array.isArray(m.tique_items) ? m.tique_items : [],
                    anulado: false,
                  };
                  if (!saved.id || saved.monto !== merged.monto || saved.fecha !== merged.fecha || saved.anulado) {
                    impMap[idStr] = Object.assign({}, saved, {
                      id: idStr,
                      cliente_id: merged.cliente_id,
                      cliente_nombre: merged.cliente_nombre,
                      fecha: merged.fecha,
                      monto: merged.monto,
                      numero_comprobante: merged.numero_comprobante,
                      sucursal_key: merged.sucursal_key,
                      sucursal_nombre: merged.sucursal_nombre,
                      sector: merged.sector,
                      anulado: false,
                      updated_at: saved.updated_at || new Date().toISOString(),
                    });
                    mapDirty = true;
                  }
                  return merged;
                });
                if (mapDirty) {
                  this._persistImputacionMap(impMap).catch(() => {});
                }
              }
            }
          }
        } catch (e) {}
      }

      if (!liveLoaded) {
        result = Object.values(impMap).filter((x) => {
          if (!x || x.anulado) return false;
          if (startDate && x.fecha < startDate) return false;
          if (endDate && x.fecha > endDate) return false;
          return Number(x.monto || 0) > 0;
        });
      }
      return result;
    },
  };

  window.SuitePosSales = {
    async fetchPosVentasForRange(sbClient, startDate, endDate) {
      if (!sbClient) return [];
      const all = [];
      const pageSize = 1000;
      let offset = 0;
      while (offset < 20000) {
        let q = sbClient
          .from("pos_ventas")
          .select("id,fecha,sucursal_id,sucursal_nombre,es_delivery,tipo_comprobante,total,estado,metodo_pago_resumen,data")
          .eq("estado", "ACTIVA")
          .order("fecha", { ascending: false })
          .range(offset, offset + pageSize - 1);
        if (startDate) q = q.gte("fecha", startDate);
        if (endDate) q = q.lte("fecha", endDate);
        const { data, error } = await q;
        if (error || !Array.isArray(data) || data.length === 0) break;
        for (const r of data) {
          if (!r) continue;
          const d = r.data && typeof r.data === "object" ? r.data : {};
          const items = Array.isArray(d.items) ? d.items : [];
          const totalNum = Number(r.total != null ? r.total : (d.total != null ? d.total : 0));
          all.push({
            id: r.id || d.id || "",
            numero: String(d.numero || r.id || "").trim(),
            fecha: String(r.fecha || d.fecha || "").slice(0, 10),
            hora: String(d.hora || ""),
            sucursalId: r.sucursal_id || d.sucursalId || "",
            sucursalNombre: r.sucursal_nombre || d.sucursalNombre || "",
            tipoComprobante: r.tipo_comprobante || d.tipoComprobante || "",
            esDelivery: Boolean(r.es_delivery === true || d.esDelivery === true),
            clienteNombre: String(d.clienteNombre || "Consumidor Final"),
            metodoPagoResumen: String(r.metodo_pago_resumen || d.metodoPagoResumen || ""),
            total: Number.isFinite(totalNum) ? totalNum : 0,
            estado: String(r.estado || d.estado || "ACTIVA").toUpperCase(),
            items,
          });
        }
        if (data.length < pageSize) break;
        offset += pageSize;
      }
      return all;
    },

    aggregatePosVentas(posVentas, activeBranches, sectors) {
      const cells = {};
      const deliveryTicketNums = new Set();
      const allTicketNums = new Set();
      const branches = Array.isArray(activeBranches) ? activeBranches : [];
      const secList = Array.isArray(sectors) && sectors.length ? sectors : DEFAULT_SECTORS;
      const list = Array.isArray(posVentas) ? posVentas : [];
      let totalTickets = 0;
      let deliveryTickets = 0;

      const ensureCell = (fecha, bKey, bName, sec) => {
        const ck = fecha + "|" + bKey + "|" + sec;
        if (!cells[ck]) {
          cells[ck] = {
            fecha,
            sucursal_key: bKey,
            sucursal_nombre: bName,
            sector: sec,
            bruto: 0,
            delivery: 0,
            tickets: 0,
            deliveryTicketsCount: 0,
            deliveryList: [],
          };
        }
        return cells[ck];
      };

      for (const v of list) {
        if (!v || String(v.estado || "ACTIVA").toUpperCase() !== "ACTIVA") continue;
        const f = String(v.fecha || "").slice(0, 10);
        if (!f) continue;

        const rawKey = normalizeBranchKey(v.sucursalNombre || v.sucursalId || "");
        const bObj = branches.find((b) => b.key === rawKey || b.id === v.sucursalId);
        const finalBk = bObj ? bObj.key : rawKey;
        const finalBn = bObj ? bObj.nombre : (v.sucursalNombre || v.sucursalId || "Sucursal");
        const isDeliv = v.esDelivery === true;
        const numTrim = String(v.numero || "").trim();

        totalTickets += 1;
        if (numTrim) allTicketNums.add(numTrim);
        if (isDeliv) {
          deliveryTickets += 1;
          if (numTrim) deliveryTicketNums.add(numTrim);
        }

        const items = Array.isArray(v.items) ? v.items : [];
        if (items.length > 0) {
          const itemSubs = [];
          let rawSum = 0;
          for (const it of items) {
            if (!it) continue;
            const sub = Number(it.subtotal) || (Number(it.cantidad || 0) * Number(it.precioUnitario || 0));
            if (!(sub > 0)) continue;
            const sec = normalizeSector(it.sector || it.rubro || "Carne", secList);
            itemSubs.push({ sec, sub });
            rawSum += sub;
          }
          if (itemSubs.length > 0) {
            const scale = (rawSum > 0 && v.total > 0 && Math.abs(v.total - rawSum) > 0.01) ? (v.total / rawSum) : 1;
            const bySec = {};
            for (const x of itemSubs) {
              bySec[x.sec] = (bySec[x.sec] || 0) + (x.sub * scale);
            }
            for (const [sec, amt] of Object.entries(bySec)) {
              const cell = ensureCell(f, finalBk, finalBn, sec);
              cell.bruto += amt;
              cell.tickets += 1;
              if (isDeliv) {
                cell.delivery += amt;
                cell.deliveryTicketsCount += 1;
                cell.deliveryList.push({
                  id: v.id,
                  numero: numTrim || v.id,
                  fecha: f,
                  hora: v.hora || "",
                  clienteNombre: v.clienteNombre || "Consumidor Final",
                  metodoPagoResumen: v.metodoPagoResumen || "",
                  montoSector: Number(amt.toFixed(2)),
                  totalTicket: Number(v.total.toFixed(2)),
                });
              }
            }
          } else if (v.total > 0) {
            const cell = ensureCell(f, finalBk, finalBn, "Carne");
            cell.bruto += v.total;
            cell.tickets += 1;
            if (isDeliv) {
              cell.delivery += v.total;
              cell.deliveryTicketsCount += 1;
              cell.deliveryList.push({
                id: v.id,
                numero: numTrim || v.id,
                fecha: f,
                hora: v.hora || "",
                clienteNombre: v.clienteNombre || "Consumidor Final",
                metodoPagoResumen: v.metodoPagoResumen || "",
                montoSector: Number(v.total.toFixed(2)),
                totalTicket: Number(v.total.toFixed(2)),
              });
            }
          }
        } else if (v.total > 0) {
          const cell = ensureCell(f, finalBk, finalBn, "Carne");
          cell.bruto += v.total;
          cell.tickets += 1;
          if (isDeliv) {
            cell.delivery += v.total;
            cell.deliveryTicketsCount += 1;
            cell.deliveryList.push({
              id: v.id,
              numero: numTrim || v.id,
              fecha: f,
              hora: v.hora || "",
              clienteNombre: v.clienteNombre || "Consumidor Final",
              metodoPagoResumen: v.metodoPagoResumen || "",
              montoSector: Number(v.total.toFixed(2)),
              totalTicket: Number(v.total.toFixed(2)),
            });
          }
        }
      }

      Object.values(cells).forEach((c) => {
        c.bruto = Number(c.bruto.toFixed(2));
        c.delivery = Number(c.delivery.toFixed(2));
      });

      return { cells, deliveryTicketNums, allTicketNums, totalTickets, deliveryTickets };
    },

    isDuplicatePosCtaCteTique(tique, deliveryTicketNums) {
      if (!tique) return false;
      const num = String(tique.numero_comprobante || "").trim();
      const desc = String(tique.descripcion || "").trim();
      if (num && deliveryTicketNums && typeof deliveryTicketNums.has === "function" && deliveryTicketNums.has(num)) {
        return true;
      }
      if (/^Venta POS\b/i.test(desc) && deliveryTicketNums && num && deliveryTicketNums.has(num)) {
        return true;
      }
      return false;
    },

    async fetchPosGastosSucursalForRange(sbClient, startDate, endDate) {
      if (!sbClient) return [];
      const all = [];
      const pageSize = 1000;
      let offset = 0;
      while (offset < 20000) {
        let q = sbClient
          .from("pos_movimientos_caja")
          .select("id,fecha,hora,sucursal_id,sucursal_nombre,tipo,categoria,concepto,responsable,cajero,monto,data")
          .eq("tipo", "GASTO_SUCURSAL")
          .order("fecha", { ascending: false })
          .range(offset, offset + pageSize - 1);
        if (startDate) q = q.gte("fecha", startDate);
        if (endDate) q = q.lte("fecha", endDate);
        const { data, error } = await q;
        if (error || !Array.isArray(data) || data.length === 0) break;
        for (const r of data) {
          if (!r) continue;
          const d = r.data && typeof r.data === "object" ? r.data : {};
          const montoNum = Number(r.monto != null ? r.monto : (d.monto != null ? d.monto : 0));
          if (!(montoNum > 0)) continue;
          all.push({
            id: r.id || d.id || "",
            fecha: String(r.fecha || d.fecha || "").slice(0, 10),
            hora: String(r.hora || d.hora || ""),
            sucursal_id: r.sucursal_id || d.sucursalId || "",
            sucursal_nombre: r.sucursal_nombre || d.sucursalNombre || "",
            categoria: r.categoria || d.categoria || "Gasto Operativo",
            concepto: r.concepto || d.concepto || "Gasto de caja",
            responsable: r.responsable || d.responsable || r.cajero || d.cajero || "",
            monto: Number.isFinite(montoNum) ? montoNum : 0,
          });
        }
        if (data.length < pageSize) break;
        offset += pageSize;
      }
      return all;
    },
  };

  // =========================================================================
  // DIÁLOGOS PROPIOS DEL SISTEMA (reemplaza alert / confirm / prompt nativos)
  // =========================================================================
  (function initSuiteDialog() {
    let styleInjected = false;
    function ensureStyles() {
      if (styleInjected || !document.head) return;
      styleInjected = true;
      const st = document.createElement("style");
      st.id = "suite-dialog-styles";
      st.textContent =
        "@keyframes suiteDlgIn{from{opacity:0;transform:scale(.95) translateY(6px)}to{opacity:1;transform:scale(1) translateY(0)}}" +
        ".suite-dlg-backdrop{position:fixed;inset:0;z-index:2147483000;background:rgba(15,23,42,.55);backdrop-filter:blur(3px);display:flex;align-items:center;justify-content:center;padding:16px;font-family:'Inter','Segoe UI',system-ui,-apple-system,sans-serif;}" +
        ".suite-dlg-card{width:100%;max-width:440px;background:#fff;border-radius:16px;border:1px solid #e2e8f0;box-shadow:0 24px 54px -12px rgba(15,23,42,.35);overflow:hidden;animation:suiteDlgIn .16s cubic-bezier(.16,1,.3,1);color:#0f172a;}" +
        ".suite-dlg-bar{height:4px;width:100%;}" +
        ".suite-dlg-body{padding:20px 22px 16px;display:flex;gap:14px;align-items:flex-start;}" +
        ".suite-dlg-icon{width:40px;height:40px;border-radius:12px;display:flex;align-items:center;justify-content:center;flex-shrink:0;}" +
        ".suite-dlg-title{font-size:15px;font-weight:700;color:#0f172a;line-height:1.3;margin:0 0 6px;}" +
        ".suite-dlg-msg{font-size:13px;color:#475569;line-height:1.5;white-space:pre-line;word-break:break-word;margin:0;}" +
        ".suite-dlg-input{width:100%;margin-top:12px;padding:9px 12px;border-radius:10px;border:1.5px solid #cbd5e1;font-size:13px;font-weight:600;color:#0f172a;outline:none;box-sizing:border-box;}" +
        ".suite-dlg-input:focus{border-color:#2563eb;box-shadow:0 0 0 3px rgba(37,99,235,.15);}" +
        ".suite-dlg-footer{padding:12px 20px;background:#f8fafc;border-top:1px solid #e2e8f0;display:flex;justify-content:flex-end;gap:8px;flex-wrap:wrap;}" +
        ".suite-dlg-btn{padding:8px 16px;border-radius:10px;font-size:12.5px;font-weight:600;cursor:pointer;border:1px solid transparent;transition:all .12s;}" +
        ".suite-dlg-btn:disabled{opacity:.6;cursor:not-allowed;}" +
        ".suite-dlg-btn-sec{background:#fff;border-color:#cbd5e1;color:#334155;}" +
        ".suite-dlg-btn-sec:hover{background:#f1f5f9;}" +
        ".suite-dlg-btn-pri{background:#2563eb;color:#fff;}" +
        ".suite-dlg-btn-pri:hover{background:#1d4ed8;}" +
        ".suite-dlg-btn-danger{background:#e11d48;color:#fff;}" +
        ".suite-dlg-btn-danger:hover{background:#be123c;}" +
        ".suite-dlg-btn-emerald{background:#059669;color:#fff;}" +
        ".suite-dlg-btn-emerald:hover{background:#047857;}" +
        ".suite-upd-pill{position:fixed;bottom:16px;right:16px;z-index:2147482000;background:#0f172a;color:#fff;border:1px solid #334155;border-left:4px solid #2563eb;border-radius:12px;padding:10px 14px;box-shadow:0 12px 30px rgba(15,23,42,.32);display:flex;align-items:center;gap:10px;font-family:'Inter','Segoe UI',system-ui,sans-serif;font-size:12px;font-weight:600;cursor:pointer;}" +
        ".suite-upd-pill:hover{background:#1e293b;}";
      document.head.appendChild(st);
    }

    const THEMES = {
      info: {
        bar: "#2563eb",
        iconBg: "#eff6ff",
        iconFg: "#2563eb",
        btnCls: "suite-dlg-btn-pri",
        svg: '<svg width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.2" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10"/><path stroke-linecap="round" d="M12 16v-4m0-4h.01"/></svg>',
      },
      success: {
        bar: "#059669",
        iconBg: "#ecfdf5",
        iconFg: "#059669",
        btnCls: "suite-dlg-btn-emerald",
        svg: '<svg width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.4" viewBox="0 0 24 24"><path stroke-linecap="round" stroke-linejoin="round" d="M5 13l4 4L19 7"/></svg>',
      },
      warning: {
        bar: "#d97706",
        iconBg: "#fffbeb",
        iconFg: "#d97706",
        btnCls: "suite-dlg-btn-pri",
        svg: '<svg width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.2" viewBox="0 0 24 24"><path stroke-linecap="round" stroke-linejoin="round" d="M12 9v2m0 4h.01M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z"/></svg>',
      },
      error: {
        bar: "#e11d48",
        iconBg: "#fff1f2",
        iconFg: "#e11d48",
        btnCls: "suite-dlg-btn-danger",
        svg: '<svg width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.2" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10"/><path stroke-linecap="round" d="M15 9l-6 6m0-6l6 6"/></svg>',
      },
      update: {
        bar: "#2563eb",
        iconBg: "#eff6ff",
        iconFg: "#2563eb",
        btnCls: "suite-dlg-btn-pri",
        svg: '<svg width="20" height="20" fill="none" stroke="currentColor" stroke-width="2.2" viewBox="0 0 24 24"><path stroke-linecap="round" stroke-linejoin="round" d="M4 16v1a3 3 0 003 3h10a3 3 0 003-3v-1m-4-4l-4 4m0 0l-4-4m4 4V4"/></svg>',
      },
    };

    function inferType(msg, fallback) {
      if (fallback) return fallback;
      const s = String(msg || "").toLowerCase();
      if (/^error\b|error al|no se pudo|fall[oó]|inv[aá]lid|prohibid/.test(s)) return "error";
      if (/^aviso|atenci[oó]n|no hay|no puede|primero |seleccion|ingres|debe |al d[ií]a/.test(s)) return "warning";
      if (/correctamente|guardad[oa]|actualizad[oa]|realizad[oa]|enviad[oa]|imputad[oa]/.test(s)) return "success";
      return "info";
    }

    function escHtml(s) {
      return String(s == null ? "" : s).replace(/[&<>"']/g, (m) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[m]));
    }

    function openDialog(opts) {
      ensureStyles();
      return new Promise((resolve) => {
        const theme = THEMES[opts.type] || THEMES.info;
        const wrap = document.createElement("div");
        wrap.className = "suite-dlg-backdrop";

        const titleTxt = opts.title || (opts.type === "error" ? "Atención" : opts.type === "success" ? "Operación realizada" : opts.type === "warning" ? "Aviso del sistema" : "Sistema Gestión");
        const inputHtml = opts.mode === "prompt"
          ? `<input type="text" class="suite-dlg-input" id="suite-dlg-inp" value="${escHtml(opts.defaultValue || "")}" placeholder="${escHtml(opts.placeholder || "")}" />`
          : "";
        const extraHtml = opts.extraHtml || "";

        wrap.innerHTML =
          `<div class="suite-dlg-card" role="dialog" aria-modal="true">` +
            `<div class="suite-dlg-bar" style="background:${theme.bar}"></div>` +
            `<div class="suite-dlg-body">` +
              `<div class="suite-dlg-icon" style="background:${theme.iconBg};color:${theme.iconFg}">${theme.svg}</div>` +
              `<div style="min-width:0;flex:1;">` +
                `<h3 class="suite-dlg-title">${escHtml(titleTxt)}</h3>` +
                `<p class="suite-dlg-msg">${escHtml(opts.message || "")}</p>` +
                extraHtml +
                inputHtml +
              `</div>` +
            `</div>` +
            `<div class="suite-dlg-footer">` +
              (opts.showCancel ? `<button type="button" class="suite-dlg-btn suite-dlg-btn-sec" data-act="cancel">${escHtml(opts.cancelText || "Cancelar")}</button>` : "") +
              `<button type="button" class="suite-dlg-btn ${opts.confirmCls || theme.btnCls}" data-act="ok">${escHtml(opts.confirmText || "Aceptar")}</button>` +
            `</div>` +
          `</div>`;

        document.body.appendChild(wrap);
        const inp = wrap.querySelector("#suite-dlg-inp");
        const okBtn = wrap.querySelector('[data-act="ok"]');
        const cancelBtn = wrap.querySelector('[data-act="cancel"]');

        let closed = false;
        const finish = (val) => {
          if (closed) return;
          closed = true;
          document.removeEventListener("keydown", onKey, true);
          wrap.remove();
          resolve(val);
        };

        const onKey = (ev) => {
          if (ev.key === "Escape") {
            ev.preventDefault();
            finish(opts.mode === "prompt" ? null : false);
          } else if (ev.key === "Enter" && (!inp || document.activeElement === inp || document.activeElement === okBtn)) {
            ev.preventDefault();
            finish(opts.mode === "prompt" ? (inp ? inp.value : "") : true);
          }
        };
        document.addEventListener("keydown", onKey, true);

        okBtn.onclick = () => finish(opts.mode === "prompt" ? (inp ? inp.value : "") : true);
        if (cancelBtn) cancelBtn.onclick = () => finish(opts.mode === "prompt" ? null : false);
        wrap.onclick = (ev) => {
          if (ev.target === wrap && opts.dismissOnBackdrop !== false) {
            finish(opts.mode === "prompt" ? null : false);
          }
        };

        setTimeout(() => {
          if (inp) { inp.focus(); inp.select(); }
          else if (okBtn) okBtn.focus();
        }, 20);
      });
    }

    window.SuiteDialog = {
      alert(message, opts = {}) {
        const type = inferType(message, opts.type);
        return openDialog({
          mode: "alert",
          type,
          title: opts.title,
          message: String(message == null ? "" : message),
          confirmText: opts.confirmText || "Entendido",
          showCancel: false,
        });
      },
      confirm(message, opts = {}) {
        const isDanger = opts.type === "danger" || /eliminar|anular|quitar|rechazar|restaurar/i.test(String(message || ""));
        return openDialog({
          mode: "confirm",
          type: isDanger ? "error" : (opts.type || "warning"),
          title: opts.title || "Confirmar acción",
          message: String(message == null ? "" : message),
          confirmText: opts.confirmText || (isDanger ? "Confirmar" : "Aceptar"),
          cancelText: opts.cancelText || "Cancelar",
          confirmCls: isDanger ? "suite-dlg-btn-danger" : undefined,
          showCancel: true,
        });
      },
      prompt(message, opts = {}) {
        return openDialog({
          mode: "prompt",
          type: opts.type || "info",
          title: opts.title || "Ingresar dato",
          message: String(message == null ? "" : message),
          defaultValue: opts.defaultValue || "",
          placeholder: opts.placeholder || "",
          confirmText: opts.confirmText || "Aceptar",
          cancelText: opts.cancelText || "Cancelar",
          showCancel: true,
        });
      },
      updateNotice(info) {
        const ver = String((info && info.latestVersion) || "").trim();
        const cur = String((info && info.currentVersion) || "").trim();
        const sched = String((info && info.scheduledAt) || "23:00").trim();
        const extraHtml =
          `<div style="margin-top:10px;padding:9px 11px;border-radius:10px;background:#f8fafc;border:1px solid #e2e8f0;font-size:12px;color:#334155;">` +
          `<div><strong>Versión instalada:</strong> v${escHtml(cur || "actual")} &rarr; <strong style="color:#1d4ed8;">Nueva: v${escHtml(ver)}</strong></div>` +
          `<div style="margin-top:3px;color:#64748b;">Si elegís continuar trabajando, el sistema se actualizará automáticamente hoy a las <strong>${escHtml(sched)} hs</strong>.</div>` +
          `</div>`;
        return openDialog({
          mode: "confirm",
          type: "update",
          title: `Nueva actualización disponible (v${ver})`,
          message: "Hay una nueva versión del Panel Administrativo lista para instalar.",
          extraHtml,
          confirmText: "Actualizar ahora",
          cancelText: `Más tarde (${sched} hs)`,
          confirmCls: "suite-dlg-btn-pri",
          showCancel: true,
          dismissOnBackdrop: false,
        });
      },
    };

    // Reemplazar window.alert nativo por el cartel propio del sistema en todos los módulos
    window._nativeAlert = window.alert ? window.alert.bind(window) : null;
    window.alert = function (msg) {
      if (document.body) {
        window.SuiteDialog.alert(msg);
      } else if (window._nativeAlert) {
        window._nativeAlert(msg);
      }
    };
  })();

  // =========================================================================
  // AVISO Y CONTROL DE ACTUALIZACIONES (Alerta propia + auto-update 23:00 hs)
  // =========================================================================
  window.SuiteUpdater = {
    _lastInfo: null,
    _modalOpen: false,

    _dismissKey(ver) {
      const d = new Date();
      const day = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
      return `suite_upd_dismissed_${ver}_${day}`;
    },

    _renderPill(info) {
      if (!document.body || !info || !info.updateAvailable) return;
      let pill = document.getElementById("suite-upd-floating-pill");
      if (!pill) {
        pill = document.createElement("button");
        pill.id = "suite-upd-floating-pill";
        pill.type = "button";
        pill.className = "suite-upd-pill";
        document.body.appendChild(pill);
      }
      const ver = info.latestVersion || "";
      const sched = info.scheduledAt || "23:00";
      pill.innerHTML = `<span style="width:8px;height:8px;border-radius:999px;background:#38bdf8;display:inline-block;"></span><span>Actualización v${ver} lista · Auto ${sched} hs</span><span style="padding:3px 8px;border-radius:7px;background:#2563eb;color:#fff;font-size:11px;">Actualizar</span>`;
      pill.onclick = () => this.showPrompt(info, true);
    },

    async applyNow() {
      try {
        window.SuiteDialog.alert("Descargando e instalando la actualización. El sistema se reiniciará automáticamente al finalizar.", {
          title: "Instalando actualización...",
          type: "update",
          confirmText: "Aceptar",
        });
        const r = await fetch(HUB_ORIGIN + "/api/suite/apply-update", { method: "POST" });
        const d = await r.json().catch(() => ({}));
        if (!r.ok || d.ok === false) {
          throw new Error(d.error || "No se pudo iniciar la actualización.");
        }
      } catch (e) {
        window.SuiteDialog.alert("No se pudo iniciar la actualización: " + (e.message || e), { type: "error" });
      }
    },

    async showPrompt(info, force = false) {
      if (!info || !info.latestVersion) return;
      this._lastInfo = Object.assign({ updateAvailable: true }, info);
      this._renderPill(this._lastInfo);
      if (!force && window.SuiteContext && window.SuiteContext.user && !window.SuiteContext.hasAlert("sistema")) {
        return;
      }
      const key = this._dismissKey(info.latestVersion);
      if (!force) {
        try {
          if (localStorage.getItem(key) === "1") return;
        } catch (e) {}
      }
      if (this._modalOpen) return;
      this._modalOpen = true;
      try {
        const wantNow = await window.SuiteDialog.updateNotice(this._lastInfo);
        if (wantNow) {
          await this.applyNow();
        } else {
          try { localStorage.setItem(key, "1"); } catch (e) {}
        }
      } finally {
        this._modalOpen = false;
      }
    },

    async poll() {
      try {
        const r = await fetch(HUB_ORIGIN + "/api/suite/update-status", { cache: "no-store" });
        if (!r.ok) return;
        const d = await r.json();
        if (d && d.updateAvailable) {
          this._lastInfo = d;
          this._renderPill(d);
          if (!d.isUpdating) {
            this.showPrompt(d, false);
          }
        }
      } catch (e) {}
    },
  };

  // =========================================================================
  // AJUSTE RESPONSIVO AUTOMÁTICO DE MENÚ Y PANTALLA EN TODOS LOS MÓDULOS
  // =========================================================================
  (function injectResponsiveSuiteLayout() {
    if (document.getElementById("suite-responsive-layout-css")) return;
    const style = document.createElement("style");
    style.id = "suite-responsive-layout-css";
    style.textContent = `
      html, body {
        width: 100%;
        max-width: 100vw;
        overflow-x: hidden !important;
      }
      body > div.flex, body > div.min-h-screen {
        max-width: 100vw;
      }
      main {
        min-width: 0 !important;
        max-width: 100% !important;
        overflow-x: hidden;
      }
      aside {
        max-width: 100%;
      }
      aside nav {
        scrollbar-width: thin;
      }
      @media (max-width: 1280px) {
        aside.lg\\:w-60, aside.lg\\:w-64, aside.w-64, aside.w-60 {
          width: 12.75rem !important;
        }
        main {
          padding: 1rem 1.15rem !important;
        }
      }
      @media (max-width: 1024px) {
        aside.lg\\:w-60, aside.lg\\:w-64, aside.w-64, aside.w-60 {
          width: 100% !important;
        }
        aside nav {
          flex-wrap: nowrap !important;
          overflow-x: auto !important;
          -webkit-overflow-scrolling: touch;
        }
        main {
          padding: 0.85rem 0.9rem !important;
        }
      }
      @media (max-height: 760px) {
        aside nav button, aside nav a {
          padding-top: 0.42rem !important;
          padding-bottom: 0.42rem !important;
        }
        main {
          padding-top: 0.85rem !important;
          padding-bottom: 0.85rem !important;
        }
      }
      .overflow-x-auto {
        max-width: 100%;
      }
    `;
    (document.head || document.documentElement).appendChild(style);
  })();

  // =========================================================================
  // PROTECCIÓN GLOBAL ANTI-DOBLE ENVÍO (evita cargas duplicadas al hacer doble clic)
  // =========================================================================
  (function installAntiDoubleSubmitShield() {
    if (window.__suiteAntiDoubleSubmitInstalled) return;
    window.__suiteAntiDoubleSubmitInstalled = true;
    document.addEventListener("submit", function (ev) {
      const form = ev.target;
      if (!form || form.tagName !== "FORM") return;
      if (form.dataset.suiteSubmitting === "1") {
        ev.preventDefault();
        ev.stopImmediatePropagation();
        return;
      }
      form.dataset.suiteSubmitting = "1";
      const btns = Array.from(form.querySelectorAll('button[type="submit"], input[type="submit"]'));
      btns.forEach((b) => {
        if (!b.disabled) {
          b.dataset.suitePrevDis = "0";
          b.disabled = true;
          b.style.opacity = "0.65";
        }
      });
      setTimeout(() => {
        delete form.dataset.suiteSubmitting;
        btns.forEach((b) => {
          if (b.dataset.suitePrevDis === "0") {
            b.disabled = false;
            b.style.opacity = "";
            delete b.dataset.suitePrevDis;
          }
        });
      }, 1800);
    }, true);
  })();

  window.SuiteContext.init();
  setInterval(() => window.SuiteContext.init(), 15000);
  setTimeout(() => window.SuiteUpdater.poll(), 2000);
  setInterval(() => window.SuiteUpdater.poll(), 5 * 60 * 1000);
})();
