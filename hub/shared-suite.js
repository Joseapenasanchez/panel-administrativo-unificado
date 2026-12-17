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
    const ms = Number(intervalMs || 15000);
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

    async getBranches(sbClient) {
      try {
        await this.autoSyncBranches(sbClient, false);
        const { data, error } = await sbClient
          .from("compras_sucursales")
          .select("*")
          .eq("activa", true)
          .order("nombre");
        if (!error && Array.isArray(data)) return data;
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
      const { data, error } = await sbClient
        .from("compras_sucursales")
        .insert({ nombre: clean, codigo: cod, activa: true })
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
          "Sucursal unificada creada (código " + cod + ")" + (syncRes && syncRes.ok ? " · sincronizada con Interpases" : "")
        );
      }
      return Object.assign({}, data, { interpasesSynced: !!(syncRes && syncRes.ok) });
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

  window.SuiteAI = {
    fileToBase64(file) {
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve({ base64: String(reader.result || ""), mimeType: file.type || "image/jpeg" });
        reader.onerror = reject;
        reader.readAsDataURL(file);
      });
    },

    async saveGeminiKeyToConfig(key) {
      await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave: "gemini_api_key",
          valor: key.trim(),
          updated_at: new Date().toISOString(),
        }),
      });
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

      const callFn = async (extraKey) => {
        const resp = await fetch(SB_URL + "/functions/v1/parse-document", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            "Content-Type": "application/json",
          },
          body: JSON.stringify({
            mode,
            imageBase64,
            mimeType,
            geminiApiKey: extraKey || localStorage.getItem("suite_gemini_key") || undefined,
          }),
        });
        const json = await resp.json();
        return { ok: resp.ok, status: resp.status, json };
      };

      let res = await callFn();
      if (!res.ok && res.json && res.json.code === "MISSING_GEMINI_KEY") {
        const entered = window.prompt(
          "Para activar la lectura automática de imágenes en todas las PCs, ingrese por única vez su clave de API de Google Gemini:"
        );
        if (entered && entered.trim()) {
          localStorage.setItem("suite_gemini_key", entered.trim());
          await this.saveGeminiKeyToConfig(entered.trim());
          res = await callFn(entered.trim());
        }
      }

      if (!res.ok) {
        throw new Error((res.json && res.json.error) || "No se pudo interpretar la imagen.");
      }
      return res.json.data;
    },

    async scanCheck(fileOrObj) {
      return this.scanDocument("check", fileOrObj);
    },

    async scanInvoice(fileOrObj) {
      return this.scanDocument("invoice", fileOrObj);
    },
  };

  window.SuiteContext.init();
  setInterval(() => window.SuiteContext.init(), 15000);
})();
