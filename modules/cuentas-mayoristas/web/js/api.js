// Capa de datos con Supabase (Auth, PostgREST, Storage y Edge Function Gemini)

window.Api = {
  client: null,
  treasuryClient: null,
  _cachedSharedSession: null,
  _inflightSessionPromise: null,

  parseJwtPayload(jwt) {
    if (!jwt || typeof jwt !== "string") return null;
    try {
      const parts = jwt.split(".");
      if (parts.length < 2) return null;
      let b64 = parts[1].replace(/-/g, "+").replace(/_/g, "/");
      while (b64.length % 4 !== 0) b64 += "=";
      return JSON.parse(atob(b64));
    } catch {
      return null;
    }
  },

  parseJwtExp(jwt) {
    const p = this.parseJwtPayload(jwt);
    return p && p.exp ? Number(p.exp) : 0;
  },

  init() {
    if (!window.supabase) {
      throw new Error("No se cargó la librería de datos.");
    }
    if (window.APP_CONFIG.TREASURY_SUPABASE_URL && window.APP_CONFIG.TREASURY_SUPABASE_KEY) {
      this.treasuryClient = window.supabase.createClient(
        window.APP_CONFIG.TREASURY_SUPABASE_URL,
        window.APP_CONFIG.TREASURY_SUPABASE_KEY
      );
    }
    // Autenticación unificada del sistema: usa accessToken coordinado sin pedir correo ni clave
    // y sin rotación conflictiva de GoTrueClient entre pestañas/PCs.
    this.client = window.supabase.createClient(
      window.APP_CONFIG.SUPABASE_URL,
      window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY,
      {
        accessToken: async () => await this.getSharedAccessToken(),
      }
    );
    return this.client;
  },

  _normalizeSessionObj(raw) {
    if (!raw || !raw.access_token) return null;
    const jwtPayload = this.parseJwtPayload(raw.access_token) || {};
    const uid = raw.user_id || raw.user?.id || jwtPayload.sub || "";
    const email = raw.email || raw.user?.email || jwtPayload.email || "";
    return {
      access_token: raw.access_token,
      refresh_token: raw.refresh_token || "",
      user: { id: uid, email },
    };
  },

  async _signInFromServiceAuth() {
    if (!this.treasuryClient) return null;
    try {
      const { data: row } = await this.treasuryClient
        .from("sistema_config")
        .select("valor")
        .eq("clave", "mayoristas_service_auth")
        .maybeSingle();
      if (!row?.valor) return null;
      const cfg = JSON.parse(row.valor);
      const email = cfg?.e ? atob(cfg.e) : (cfg?.email || "");
      const password = cfg?.p ? atob(cfg.p) : (cfg?.password || "");
      if (!email || !password) return null;
      const resp = await fetch(`${window.APP_CONFIG.SUPABASE_URL}/auth/v1/token?grant_type=password`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          apikey: window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY,
        },
        body: JSON.stringify({ email, password }),
      });
      if (!resp.ok) return null;
      const data = await resp.json();
      const norm = this._normalizeSessionObj(data);
      if (norm) {
        this._cachedSharedSession = norm;
        try { localStorage.setItem("cm_pc_session_v2", JSON.stringify(norm)); } catch {}
        await this.syncSessionToWindowsAgent(norm);
        await this.syncSessionToSharedCloud(norm);
      }
      return norm;
    } catch {
      return null;
    }
  },

  async saveServiceAuthToCloud(email, password) {
    if (!this.treasuryClient || !email || !password) return false;
    try {
      const payload = {
        e: btoa(unescape(encodeURIComponent(email))),
        p: btoa(unescape(encodeURIComponent(password))),
        email,
        updated_at: new Date().toISOString(),
      };
      const { error } = await this.treasuryClient.from("sistema_config").upsert({
        clave: "mayoristas_service_auth",
        valor: JSON.stringify(payload),
        updated_at: new Date().toISOString(),
      });
      return !error;
    } catch {
      return false;
    }
  },

  async ensureSharedSession(forceRefresh = false) {
    const nowUnix = Math.floor(Date.now() / 1000);
    if (!forceRefresh && this._cachedSharedSession?.access_token) {
      const exp = this.parseJwtExp(this._cachedSharedSession.access_token);
      if (exp > nowUnix + 120) return this._cachedSharedSession;
    }
    if (this._inflightSessionPromise) return this._inflightSessionPromise;

    this._inflightSessionPromise = (async () => {
      try {
        // 1. Pedir sesión independiente de ESTA PC al servicio local del Panel Administrativo (:8765)
        try {
          const qs = forceRefresh ? "?force=1" : "";
          const resp = await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/shared-token${qs}`);
          if (resp.ok) {
            const d = await resp.json();
            const norm = this._normalizeSessionObj(d);
            if (norm && this.parseJwtExp(norm.access_token) > nowUnix + 30) {
              this._cachedSharedSession = norm;
              try { localStorage.setItem("cm_pc_session_v2", JSON.stringify(norm)); } catch {}
              return norm;
            }
          }
        } catch {}

        // 2. Sesión independiente guardada localmente en ESTA PC (jamás rota el token de otra PC)
        try {
          const localRaw = localStorage.getItem("cm_pc_session_v2");
          if (localRaw) {
            const localSess = JSON.parse(localRaw);
            const exp = this.parseJwtExp(localSess?.access_token);
            if (!forceRefresh && localSess?.access_token && exp > nowUnix + 120) {
              this._cachedSharedSession = localSess;
              return localSess;
            }
            if (localSess?.refresh_token) {
              const tokRes = await fetch(`${window.APP_CONFIG.SUPABASE_URL}/auth/v1/token?grant_type=refresh_token`, {
                method: "POST",
                headers: {
                  "Content-Type": "application/json",
                  apikey: window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY,
                },
                body: JSON.stringify({ refresh_token: localSess.refresh_token }),
              });
              if (tokRes.ok) {
                const refreshed = await tokRes.json();
                const norm = this._normalizeSessionObj({
                  access_token: refreshed.access_token,
                  refresh_token: refreshed.refresh_token || localSess.refresh_token,
                  user_id: refreshed.user?.id || localSess.user?.id || "",
                  email: refreshed.user?.email || localSess.user?.email || "",
                });
                if (norm) {
                  this._cachedSharedSession = norm;
                  try { localStorage.setItem("cm_pc_session_v2", JSON.stringify(norm)); } catch {}
                  await this.syncSessionToWindowsAgent(norm);
                  return norm;
                }
              }
            }
          }
        } catch {}

        // 3. Reautenticación automática independiente (sin colisión multi-PC) desde mayoristas_service_auth
        const svcSess = await this._signInFromServiceAuth();
        if (svcSess && this.parseJwtExp(svcSess.access_token) > nowUnix + 30) {
          return svcSess;
        }

        // 4. Solo leer access_token vigente de mayoristas_shared_session (sin rotar su refresh_token para no romper otras PCs)
        if (this.treasuryClient && !forceRefresh) {
          const { data: row } = await this.treasuryClient
            .from("sistema_config")
            .select("valor")
            .eq("clave", "mayoristas_shared_session")
            .maybeSingle();
          if (row?.valor) {
            const saved = JSON.parse(row.valor);
            const exp = this.parseJwtExp(saved?.access_token);
            if (saved?.access_token && exp > nowUnix + 60) {
              const norm = this._normalizeSessionObj(saved);
              this._cachedSharedSession = norm;
              return norm;
            }
          }
        }
        this._cachedSharedSession = null;
        return null;
      } finally {
        this._inflightSessionPromise = null;
      }
    })();

    return this._inflightSessionPromise;
  },

  async getSharedAccessToken() {
    const s = await this.ensureSharedSession(false);
    return s?.access_token || window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY;
  },

  async getSession() {
    return await this.ensureSharedSession(false);
  },

  async signIn(email, password) {
    const resp = await fetch(`${window.APP_CONFIG.SUPABASE_URL}/auth/v1/token?grant_type=password`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        apikey: window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY,
      },
      body: JSON.stringify({ email, password }),
    });
    const data = await resp.json();
    if (!resp.ok) throw new Error(data?.error_description || data?.msg || "Credenciales inválidas.");
    const norm = this._normalizeSessionObj(data);
    this._cachedSharedSession = norm;
    try { localStorage.setItem("cm_pc_session_v2", JSON.stringify(norm)); } catch {}
    await this.saveServiceAuthToCloud(email, password);
    await this.syncSessionToWindowsAgent(norm);
    await this.syncSessionToSharedCloud(norm);
    return { session: norm, user: norm?.user };
  },

  async signUp(email, password) {
    return this.signIn(email, password);
  },

  async signOut() {
    this._cachedSharedSession = null;
  },

  async restoreSessionFromDesktopAgent() {
    return await this.ensureSharedSession(false);
  },

  async restoreSessionFromSharedCloud() {
    return await this.ensureSharedSession(false);
  },

  async syncSessionToSharedCloud(session) {
    if (!this.treasuryClient || !session?.refresh_token) return false;
    try {
      const payload = {
        access_token: session.access_token,
        refresh_token: session.refresh_token,
        user_id: session.user?.id || "",
        email: session.user?.email || "",
        updated_at: new Date().toISOString(),
      };
      const { error } = await this.treasuryClient.from("sistema_config").upsert({
        clave: "mayoristas_shared_session",
        valor: JSON.stringify(payload),
        updated_at: new Date().toISOString(),
      });
      return !error;
    } catch {
      return false;
    }
  },

  async clearDesktopAgentSession() {
    try {
      await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/clear-session`, { method: "POST" });
    } catch {
      // Silencioso si no corre el agente local
    }
  },

  realtimeChannel: null,
  realtimeRetryTimer: null,

  subscribeRealtime(onDatabaseChange, onStatusChange = null) {
    if (this.realtimeRetryTimer) {
      clearTimeout(this.realtimeRetryTimer);
      this.realtimeRetryTimer = null;
    }
    if (this.realtimeChannel) {
      try { this.client.removeChannel(this.realtimeChannel); } catch {}
      this.realtimeChannel = null;
    }
    const tables = ["clientes", "movimientos", "tique_items", "cheques"];
    let ch = this.client.channel("cm-live-sync-" + Date.now());
    tables.forEach((tbl) => {
      ch = ch.on("postgres_changes", { event: "*", schema: "public", table: tbl }, (payload) => {
        if (typeof onDatabaseChange === "function") onDatabaseChange(tbl, payload);
      });
    });
    this.realtimeChannel = ch.subscribe((status) => {
      if (typeof onStatusChange === "function") onStatusChange(status);
      if (status === "CHANNEL_ERROR" || status === "TIMED_OUT" || status === "CLOSED") {
        this.realtimeRetryTimer = setTimeout(() => {
          if (window.AppState?.session) {
            this.subscribeRealtime(onDatabaseChange, onStatusChange);
          }
        }, 8000);
      }
    });
    return this.realtimeChannel;
  },

  // ---------------- EQUIPO AUTORIZADO ----------------
  async getEquipoAutorizado() {
    const { data, error } = await this.client
      .from("equipo_autorizado")
      .select("*")
      .order("created_at", { ascending: true });
    if (error) throw error;
    return data || [];
  },

  async addMiembroEquipo(email) {
    const clean = String(email || "").trim().toLowerCase();
    if (!clean || !clean.includes("@")) throw new Error("Ingresá un correo válido.");
    const { data, error } = await this.client
      .from("equipo_autorizado")
      .insert({ email: clean, rol: "miembro", activo: true })
      .select("*")
      .single();
    if (error) throw error;
    return data;
  },

  async removeMiembroEquipo(id) {
    const { error } = await this.client.from("equipo_autorizado").delete().eq("id", id);
    if (error) throw error;
  },

  // Sincroniza silenciosamente la sesión con el Agente de Windows (si corre en esta PC)
  async syncSessionToWindowsAgent(session) {
    if (!session) return false;
    try {
      const resp = await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/sync-session`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          access_token: session.access_token,
          refresh_token: session.refresh_token,
          user_id: session.user?.id || "",
          email: session.user?.email || "",
        }),
      });
      return resp.ok;
    } catch {
      return false;
    }
  },

  async getWindowsAgentStatus() {
    try {
      const resp = await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/status`);
      if (!resp.ok) return null;
      return await resp.json();
    } catch {
      return null;
    }
  },

  async triggerWindowsAgentBackup() {
    const resp = await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/backup-now`, { method: "POST" });
    if (!resp.ok) throw new Error("El agente local de Windows no respondió.");
    return await resp.json();
  },

  async triggerWindowsAgentAlertCheck() {
    const resp = await fetch(`${window.APP_CONFIG.AGENT_LOCAL_URL}/api/check-alerts-now`, { method: "POST" });
    if (!resp.ok) throw new Error("El agente local de Windows no respondió.");
    return await resp.json();
  },

  // ---------------- CONFIGURACIÓN ----------------
  async getOrCreateConfig() {
    const { data, error } = await this.client.from("configuracion").select("*").maybeSingle();
    if (error) throw error;
    if (data) return data;
    // Verificar sesión vigente antes de intentar insertar configuración por defecto
    const s = await this.ensureSharedSession(true);
    if (!s || !s.access_token || this.parseJwtExp(s.access_token) <= Math.floor(Date.now() / 1000) + 10) {
      const err = new Error("Sesión de Cuentas Corrientes vencida. Reconectá una vez con tvmignani@gmail.com.");
      err.code = "AUTH_SESSION_EXPIRED";
      throw err;
    }
    const { data: retryData, error: retryErr } = await this.client.from("configuracion").select("*").maybeSingle();
    if (retryErr) throw retryErr;
    if (retryData) return retryData;
    const { data: created, error: insErr } = await this.client
      .from("configuracion")
      .insert({})
      .select("*")
      .single();
    if (insErr) throw insErr;
    return created;
  },

  async saveConfig(patch) {
    const current = await this.getOrCreateConfig();
    const { data, error } = await this.client
      .from("configuracion")
      .update(patch)
      .eq("id", current.id)
      .select("*")
      .single();
    if (error) throw error;
    return data;
  },

  // ---------------- CLIENTES ----------------
  async getClientesResumen() {
    const { data, error } = await this.client
      .from("v_clientes_resumen")
      .select("*")
      .order("saldo_actual", { ascending: false });
    if (error) throw error;
    return data || [];
  },

  async saveCliente(payload, id = null) {
    if (id) {
      const { data, error } = await this.client
        .from("clientes")
        .update(payload)
        .eq("id", id)
        .select("*")
        .single();
      if (error) throw error;
      if (window.SuiteAudit) window.SuiteAudit.log("Cuentas Corrientes", "EDICIÓN", `Cliente ${payload.nombre || id}`, "Actualización de ficha de cliente");
      return data;
    }
    const { data, error } = await this.client
      .from("clientes")
      .insert(payload)
      .select("*")
      .single();
    if (error) throw error;
    if (window.SuiteAudit) window.SuiteAudit.log("Cuentas Corrientes", "ALTA", `Cliente ${payload.nombre || ""}`, "Alta de cliente");
    return data;
  },

  async deleteCliente(id) {
    const { error } = await this.client.from("clientes").delete().eq("id", id);
    if (error) throw error;
  },

  // ---------------- MOVIMIENTOS ----------------
  async getMovimientos({ clienteId = null, fechaDesde = null, fechaHasta = null, includeAnulados = false } = {}) {
    let q = this.client
      .from("movimientos")
      .select("*, clientes(id, nombre, telefono, limite_credito)")
      .order("fecha", { ascending: false })
      .order("id", { ascending: false })
      .range(0, 4999);

    if (clienteId) q = q.eq("cliente_id", clienteId);
    if (fechaDesde) q = q.gte("fecha", fechaDesde);
    if (fechaHasta) q = q.lte("fecha", fechaHasta);
    if (!includeAnulados) q = q.eq("anulado", false);

    const { data, error } = await q;
    if (error) throw error;
    return data || [];
  },

  async getTiqueItemsByMovimiento(movimientoId) {
    const { data, error } = await this.client
      .from("tique_items")
      .select("*")
      .eq("movimiento_id", movimientoId)
      .order("id", { ascending: true });
    if (error) throw error;
    return data || [];
  },

  async getAllTiqueItems({ clienteId = null, fechaDesde = null, fechaHasta = null } = {}) {
    let q = this.client
      .from("tique_items")
      .select("*, movimientos!inner(id, fecha, anulado, numero_comprobante), clientes(id, nombre)")
      .eq("movimientos.anulado", false)
      .range(0, 9999);

    if (clienteId) q = q.eq("cliente_id", clienteId);
    if (fechaDesde) q = q.gte("movimientos.fecha", fechaDesde);
    if (fechaHasta) q = q.lte("movimientos.fecha", fechaHasta);

    const { data, error } = await q;
    if (error) throw error;
    return data || [];
  },

  async createTique({ cliente_id, fecha, monto, numero_comprobante, descripcion, comprobante_path, ia_raw_json, items, sucursal_key, sucursal_nombre, sector }) {
    const baseRaw = (ia_raw_json && typeof ia_raw_json === "object") ? { ...ia_raw_json } : {};
    if (sucursal_key || sucursal_nombre || sector) {
      baseRaw._imputacion_ventas = {
        sucursal_key: sucursal_key || "",
        sucursal_nombre: sucursal_nombre || "",
        sector: sector || "Carne",
      };
    }
    const { data: mov, error: movErr } = await this.client
      .from("movimientos")
      .insert({
        cliente_id,
        tipo: "tique",
        fecha,
        monto,
        numero_comprobante: numero_comprobante || null,
        descripcion: descripcion || null,
        comprobante_path: comprobante_path || null,
        ia_raw_json: Object.keys(baseRaw).length > 0 ? baseRaw : null,
      })
      .select("*")
      .single();
    if (movErr) throw movErr;

    if (Array.isArray(items) && items.length > 0) {
      const rows = items
        .filter((it) => it.producto && String(it.producto).trim().length > 0)
        .map((it) => ({
          movimiento_id: mov.id,
          cliente_id,
          producto: String(it.producto).trim(),
          producto_normalizado: window.Utils.normalizeProduct(it.producto),
          cantidad: Math.max(0.001, Number(it.cantidad) || 1),
          unidad: String(it.unidad || "u").trim() || "u",
          precio_unitario: Math.max(0, Number(it.precio_unitario) || 0),
          subtotal: Math.max(0, Number(it.subtotal) || 0),
        }));

      if (rows.length > 0) {
        const { error: itemsErr } = await this.client.from("tique_items").insert(rows);
        if (itemsErr) throw itemsErr;
      }
    }

    if (window.SuiteCtaCteSales) {
      const cli = (window.AppState?.clientes || []).find((c) => Number(c.id) === Number(cliente_id));
      await window.SuiteCtaCteSales.saveImputacion(mov.id, {
        cliente_id,
        cliente_nombre: cli?.nombre || "Cliente",
        fecha,
        monto: Number(monto || 0),
        numero_comprobante: numero_comprobante || "",
        sucursal_key: sucursal_key || "",
        sucursal_nombre: sucursal_nombre || "",
        sector: sector || "Carne",
        anulado: false,
      });
    }

    if (window.SuiteAudit) {
      const sucTxt = sucursal_nombre ? ` · Sucursal: ${sucursal_nombre} (${sector || "Carne"})` : "";
      window.SuiteAudit.log("Cuentas Corrientes", "ALTA", `Comprobante #${mov.id}`, `Monto: $${monto} · ${Array.isArray(items) ? items.length : 0} artículos${sucTxt}`);
    }
    return mov;
  },

  async createMovimientoYCheque(movPayload, chequePayload = null) {
    const { data: mov, error: movErr } = await this.client
      .from("movimientos")
      .insert(movPayload)
      .select("*")
      .single();
    if (movErr) throw movErr;

    if (chequePayload) {
      const { error: chqErr } = await this.client.from("cheques").insert({
        ...chequePayload,
        cliente_id: mov.cliente_id,
        movimiento_pago_id: mov.id,
        comprobante_path: mov.comprobante_path || null,
      });
      if (chqErr) throw chqErr;
    }
    return mov;
  },

  async anularMovimiento(movimientoId, motivo) {
    const { data, error } = await this.client
      .from("movimientos")
      .update({ anulado: true, motivo_anulacion: motivo || "Anulado por el usuario" })
      .eq("id", movimientoId)
      .select("*")
      .single();
    if (error) throw error;
    if (data && data.tipo === "tique" && window.SuiteCtaCteSales) {
      try { await window.SuiteCtaCteSales.saveImputacion(movimientoId, { anulado: true }); } catch {}
    }
    return data;
  },

  // ---------------- CHEQUES ----------------
  async getCheques({ clienteId = null, estado = null } = {}) {
    let q = this.client
      .from("cheques")
      .select("*, clientes(id, nombre, telefono)")
      .order("fecha_cobro", { ascending: true });
    if (clienteId) q = q.eq("cliente_id", clienteId);
    if (estado && estado !== "todos") q = q.eq("estado", estado);

    const { data, error } = await q;
    if (error) throw error;
    return data || [];
  },

  async updateChequeEstado(cheque, nuevoEstado, { gastosRechazo = 0, observaciones = null } = {}) {
    let movimientoRechazoId = cheque.movimiento_rechazo_id || null;

    if (nuevoEstado === "rechazado" && cheque.estado !== "rechazado") {
      const totalDebito = Number(cheque.monto) + Math.max(0, Number(gastosRechazo) || 0);
      const desc = gastosRechazo > 0
        ? `Cheque rechazado #${cheque.numero_cheque} (${cheque.banco}) + gastos bancarios ${window.Utils.formatMoney(gastosRechazo)}`
        : `Cheque rechazado #${cheque.numero_cheque} (${cheque.banco})`;

      const { data: debMov, error: debErr } = await this.client
        .from("movimientos")
        .insert({
          cliente_id: cheque.cliente_id,
          tipo: "cheque_rechazado",
          fecha: window.Utils.todayISO(),
          monto: totalDebito,
          numero_comprobante: cheque.numero_cheque,
          banco: cheque.banco,
          descripcion: desc,
        })
        .select("*")
        .single();
      if (debErr) throw debErr;
      movimientoRechazoId = debMov.id;
    }

    const patch = {
      estado: nuevoEstado,
      movimiento_rechazo_id: movimientoRechazoId,
    };
    if (observaciones !== null) patch.observaciones = observaciones;

    const { data, error } = await this.client
      .from("cheques")
      .update(patch)
      .eq("id", cheque.id)
      .select("*")
      .single();
    if (error) throw error;
    return data;
  },

  // ---------------- STORAGE (FOTOS DE TIQUES Y COMPROBANTES) ----------------
  async uploadComprobante(blob, folder, filename) {
    const session = await this.getSession();
    if (!session?.user?.id) throw new Error("Debés iniciar sesión para subir archivos.");
    const safeName = String(filename || "archivo.jpg").replace(/[^a-zA-Z0-9._-]/g, "_");
    const path = `${session.user.id}/${folder}/${Date.now()}_${safeName}`;
    const { error } = await this.client.storage
      .from(window.APP_CONFIG.STORAGE_BUCKET)
      .upload(path, blob, { upsert: true, contentType: blob.type || "image/jpeg" });
    if (error) throw error;
    return path;
  },

  async getComprobanteSignedUrl(path, expiresInSeconds = 3600) {
    if (!path) return null;
    const { data, error } = await this.client.storage
      .from(window.APP_CONFIG.STORAGE_BUCKET)
      .createSignedUrl(path, expiresInSeconds);
    if (error) throw error;
    return data.signedUrl;
  },

  // ---------------- LECTURA DE TIQUE CON IA (GEMINI EDGE FUNCTION) ----------------
  async parseTicketWithAI(imageBase64, mimeType) {
    return this._callParseEdgeFunction({ mode: "ticket", imageBase64, mimeType });
  },

  async parseTransferWithAI(imageBase64, mimeType) {
    return this._callParseEdgeFunction({ mode: "transfer", imageBase64, mimeType });
  },

  async _callParseEdgeFunction({ mode, imageBase64, mimeType }) {
    const session = await this.getSession();
    if (!session?.access_token) throw new Error("Sesión expirada. Volvé a iniciar sesión.");

    const resp = await fetch(`${window.APP_CONFIG.SUPABASE_URL}/functions/v1/parse-ticket`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Authorization: `Bearer ${session.access_token}`,
        apikey: window.APP_CONFIG.SUPABASE_PUBLISHABLE_KEY,
      },
      body: JSON.stringify({
        mode,
        imageBase64,
        mimeType,
      }),
    });

    const data = await resp.json();
    if (!resp.ok) {
      const err = new Error(data?.error || "Error al procesar el comprobante.");
      err.code = data?.code;
      throw err;
    }
    return data;
  },

  // ---------------- EDICIÓN DE MOVIMIENTOS E ÍTEMS ----------------
  async updateMovimiento(id, patch) {
    const { data, error } = await this.client
      .from("movimientos")
      .update(patch)
      .eq("id", id)
      .select()
      .single();
    if (error) throw error;
    if (window.SuiteAudit) window.SuiteAudit.log("Cuentas Corrientes", "EDICIÓN", `Movimiento #${id}`, `Monto actualizado: $${patch.monto ?? data.monto}`);
    return data;
  },

  async getTiqueItemsByMovimiento(movimientoId) {
    const { data, error } = await this.client
      .from("tique_items")
      .select("*")
      .eq("movimiento_id", movimientoId)
      .order("id", { ascending: true });
    if (error) throw error;
    return data || [];
  },

  async updateTiqueItem(id, patch) {
    const { data, error } = await this.client
      .from("tique_items")
      .update(patch)
      .eq("id", id)
      .select()
      .single();
    if (error) throw error;
    return data;
  },

  // ---------------- INTEGRACIÓN CON TESORERÍA ----------------
  async syncClientsToTreasury(clientes) {
    if (!this.treasuryClient || !Array.isArray(clientes) || clientes.length === 0) return;
    try {
      const rows = clientes.map((c) => ({
        client_id: String(c.id),
        nombre: c.nombre || "Cliente",
        razon_social: c.razon_social || null,
        cuit_dni: c.cuit_dni || null,
        activo: c.activo !== false,
        updated_at: new Date().toISOString(),
      }));
      await this.treasuryClient.from("mayoristas_clientes_sync").upsert(rows, { onConflict: "client_id" });
    } catch {}
  },

  async syncChecksToTreasury(cheques, clientes) {
    if (!this.treasuryClient || !Array.isArray(cheques)) return;
    try {
      const cliMap = {};
      (clientes || []).forEach((c) => { cliMap[String(c.id)] = c.nombre || ""; });
      const active = cheques
        .filter((ch) => ch && (ch.estado === "en_cartera" || !ch.estado))
        .map((ch) => ({
          id: String(ch.id),
          numero: ch.numero || "",
          banco: ch.banco || "",
          emisor: ch.librador || ch.emisor || cliMap[String(ch.cliente_id)] || "",
          cliente: (ch.clientes && ch.clientes.nombre) || cliMap[String(ch.cliente_id)] || ch.librador || "",
          fecha_vencimiento: ch.fecha_cobro || ch.fecha_vencimiento || "",
          monto: Number(ch.monto || 0),
          estado: "en_cartera",
        }));
      await this.treasuryClient.from("sistema_config").upsert({
        clave: "mayoristas_cheques_cartera",
        valor: JSON.stringify(active),
        updated_at: new Date().toISOString(),
      });
    } catch {}
  },

  async getPendingTreasuryPayments() {
    if (!this.treasuryClient) return [];
    try {
      const { data, error } = await this.treasuryClient
        .from("tesoreria_pagos_pendientes")
        .select("*")
        .eq("target_module", "mayoristas")
        .eq("status", "pendiente")
        .order("created_at", { ascending: false });
      if (error) return [];
      return data || [];
    } catch {
      return [];
    }
  },

  async approveTreasuryPayment(pend) {
    const session = await this.getSession();
    const medio = ["efectivo", "transferencia", "cheque", "otro"].includes(pend.method) ? pend.method : "efectivo";
    const { data: mov, error: movErr } = await this.client
      .from("movimientos")
      .insert({
        user_id: session?.user?.id,
        cliente_id: Number(pend.client_id),
        tipo: "pago",
        fecha: pend.payment_date,
        monto: Number(pend.amount),
        medio_pago: medio,
        referencia_pago: pend.reference_number || null,
        descripcion: (pend.notes ? pend.notes + " · " : "") + "Aprobado desde Tesorería",
      })
      .select()
      .single();
    if (movErr) throw movErr;

    if (this.treasuryClient) {
      await this.treasuryClient
        .from("tesoreria_pagos_pendientes")
        .update({
          status: "aprobado",
          reviewed_by: "Cuentas Corrientes",
          reviewed_at: new Date().toISOString(),
          applied_payment_id: String(mov.id),
        })
        .eq("id", pend.id);
    }
    return mov;
  },

  async rejectTreasuryPayment(pendId, reason) {
    if (!this.treasuryClient) return;
    await this.treasuryClient
      .from("tesoreria_pagos_pendientes")
      .update({
        status: "rechazado",
        reviewed_by: "Cuentas Corrientes",
        reviewed_at: new Date().toISOString(),
        review_notes: reason || "Rechazado por Cuentas Corrientes",
      })
      .eq("id", pendId);
  },

  // ---------------- SUCURSALES POR CLIENTE (sin alterar esquema SQL) ----------------
  async getClientBranchesMap() {
    if (!this.treasuryClient) return {};
    try {
      const { data, error } = await this.treasuryClient
        .from("sistema_config")
        .select("valor")
        .eq("clave", "mayoristas_clientes_sucursales")
        .maybeSingle();
      if (error || !data || !data.valor) return {};
      const parsed = JSON.parse(data.valor);
      return (parsed && typeof parsed === "object" && !Array.isArray(parsed)) ? parsed : {};
    } catch {
      return {};
    }
  },

  async saveClientBranches(clientId, branchesArr) {
    if (!this.treasuryClient) throw new Error("Sin conexión a la base principal.");
    const map = await this.getClientBranchesMap();
    const clean = Array.isArray(branchesArr) ? branchesArr : [];
    map[String(clientId)] = clean;
    const { error } = await this.treasuryClient.from("sistema_config").upsert({
      clave: "mayoristas_clientes_sucursales",
      valor: JSON.stringify(map),
      updated_at: new Date().toISOString(),
    });
    if (error) throw error;
    return map;
  },

  async getMovSucursalMap() {
    if (!this.treasuryClient) return {};
    try {
      const { data, error } = await this.treasuryClient
        .from("sistema_config")
        .select("valor")
        .eq("clave", "ctacte_movimientos_sucursal")
        .maybeSingle();
      if (error || !data || !data.valor) return {};
      const parsed = JSON.parse(data.valor);
      return (parsed && typeof parsed === "object" && !Array.isArray(parsed)) ? parsed : {};
    } catch {
      return {};
    }
  },

  async saveMovSucursalImputacion(movId, info) {
    if (!this.treasuryClient || !movId) return;
    try {
      const map = await this.getMovSucursalMap();
      const sKey = info && info.sucursal_key ? String(info.sucursal_key).trim() : "";
      const sName = info && info.sucursal_nombre ? String(info.sucursal_nombre).trim() : "";
      if (sKey) {
        map[String(movId)] = { sucursal_key: sKey, sucursal_nombre: sName || sKey };
      } else {
        delete map[String(movId)];
      }
      await this.treasuryClient.from("sistema_config").upsert({
        clave: "ctacte_movimientos_sucursal",
        valor: JSON.stringify(map),
        updated_at: new Date().toISOString(),
      });
    } catch {}
  },

  // ---------------- BACKUP MANUAL COMPLETO ----------------
  async exportFullBackupJSON() {
    const [config, clientes, movimientos, tiqueItems, cheques] = await Promise.all([
      this.client.from("configuracion").select("*"),
      this.client.from("clientes").select("*"),
      this.client.from("movimientos").select("*"),
      this.client.from("tique_items").select("*"),
      this.client.from("cheques").select("*"),
    ]);
    return {
      exported_at: new Date().toISOString(),
      version: "1.0",
      configuracion: config.data || [],
      clientes: clientes.data || [],
      movimientos: movimientos.data || [],
      tique_items: tiqueItems.data || [],
      cheques: cheques.data || [],
    };
  },
};
