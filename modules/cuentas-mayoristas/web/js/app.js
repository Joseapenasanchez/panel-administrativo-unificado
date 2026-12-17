// Controlador Principal: Autenticación, Estado Global, Navegación, Configuración y Alertas

window.AppState = {
  session: null,
  config: null,
  clientes: [],
  movimientos: [],
  cheques: [],
  tiqueItems: [],
  pendingTreasuryPayments: [],
  currentView: "dashboard",
  agentStatus: null,
};

window.App = {
  alertInterval: null,
  syncInterval: null,
  realtimeDebounce: null,
  lastDataSignature: "",
  realtimeConnected: false,

  async bootstrap() {
    try {
      window.Api.init();
      this.bindAuthEvents();

      const savedEmail = localStorage.getItem("cm_saved_email");
      if (savedEmail) {
        const emailInput = document.getElementById("auth-email");
        if (emailInput) emailInput.value = savedEmail;
      }

      let session = await window.Api.getSession();
      if (!session) {
        session = await window.Api.restoreSessionFromDesktopAgent();
      }

      window.Api.client.auth.onAuthStateChange(async (event, newSession) => {
        window.AppState.session = newSession;
        if (newSession && localStorage.getItem("cm_remember_login") !== "false") {
          await window.Api.syncSessionToWindowsAgent(newSession);
        }
        if (event === "SIGNED_OUT") {
          this.showAuthScreen();
        }
      });

      window.addEventListener("focus", () => {
        if (window.AppState.session) this.silentLiveRefresh();
      });

      if (session) {
        await this.onLoggedIn(session);
      } else {
        this.showAuthScreen();
      }
    } catch (err) {
      alert("Error inicializando la aplicación: " + err.message);
    }
  },

  bindAuthEvents() {
    const form = document.getElementById("auth-form");
    const toggleBtn = document.getElementById("auth-toggle-mode");
    let isSignUp = false;

    toggleBtn.onclick = () => {
      isSignUp = !isSignUp;
      document.getElementById("auth-title").textContent = isSignUp ? "Crear Cuenta del Negocio" : "Iniciar Sesión";
      document.getElementById("auth-submit").textContent = isSignUp ? "Crear cuenta y entrar" : "Entrar al sistema";
      toggleBtn.textContent = isSignUp ? "¿Ya tenés cuenta? Iniciá sesión" : "¿Primera vez? Creá tu cuenta";
      document.getElementById("auth-error").classList.add("hidden");
    };

    form.onsubmit = async (e) => {
      e.preventDefault();
      const email = document.getElementById("auth-email").value.trim();
      const password = document.getElementById("auth-password").value;
      const remember = document.getElementById("auth-remember")?.checked !== false;
      const errBox = document.getElementById("auth-error");
      const btn = document.getElementById("auth-submit");
      errBox.classList.add("hidden");
      btn.disabled = true;

      localStorage.setItem("cm_saved_email", email);
      localStorage.setItem("cm_remember_login", remember ? "true" : "false");

      try {
        if (isSignUp) {
          const res = await window.Api.signUp(email, password);
          if (res.session) {
            await this.onLoggedIn(res.session);
          } else {
            errBox.className = "text-xs rounded-xl p-3 bg-blue-50 text-blue-800 border border-blue-200";
            errBox.textContent = "Cuenta creada. Revisá tu email para confirmar el registro y luego iniciá sesión.";
            errBox.classList.remove("hidden");
          }
        } else {
          const res = await window.Api.signIn(email, password);
          await this.onLoggedIn(res.session);
        }
      } catch (err) {
        errBox.className = "text-xs rounded-xl p-3 bg-rose-50 text-rose-800 border border-rose-200";
        errBox.textContent = err.message || "Credenciales inválidas.";
        errBox.classList.remove("hidden");
      } finally {
        btn.disabled = false;
      }
    };
  },

  showAuthScreen() {
    document.getElementById("auth-screen").classList.remove("hidden");
    document.getElementById("app-shell").classList.add("hidden");
  },

  async onLoggedIn(session) {
    window.AppState.session = session;
    document.getElementById("auth-screen").classList.add("hidden");
    document.getElementById("app-shell").classList.remove("hidden");
    document.getElementById("user-email-label").textContent = session.user?.email || "";

    await window.Api.syncSessionToWindowsAgent(session);
    await this.refreshData();
    this.updateAgentBadge();
    this.startPeriodicAlerts();
    this.startLiveSync();

    const hashView = (location.hash || "").replace("#", "");
    const allowed = ["dashboard", "scanner", "clients", "movements", "checks", "reports", "settings"];
    this.navigate(allowed.includes(hashView) ? hashView : "dashboard");
  },

  computeDataSignature() {
    const c = window.AppState.clientes || [];
    const m = window.AppState.movimientos || [];
    const ch = window.AppState.cheques || [];
    const it = window.AppState.tiqueItems || [];
    const totalSaldo = c.reduce((s, x) => s + Number(x.saldo_actual || 0), 0).toFixed(2);
    const maxMovId = m.reduce((mx, x) => Math.max(mx, Number(x.id || 0)), 0);
    const maxChqUpd = ch.map((x) => `${x.id}:${x.estado}`).join(",");
    return `${c.length}|${totalSaldo}|${m.length}|${maxMovId}|${it.length}|${maxChqUpd}`;
  },

  startLiveSync() {
    this.lastDataSignature = this.computeDataSignature();

    window.Api.subscribeRealtime(
      () => {
        clearTimeout(this.realtimeDebounce);
        this.realtimeDebounce = setTimeout(() => this.silentLiveRefresh(true), 500);
      },
      (status) => {
        this.realtimeConnected = status === "SUBSCRIBED";
        const label = document.getElementById("live-sync-time");
        if (label && status === "SUBSCRIBED") {
          label.textContent = "● En vivo (Multi-PC)";
        }
      }
    );

    if (this.syncInterval) clearInterval(this.syncInterval);
    this.syncInterval = setInterval(() => this.silentLiveRefresh(false), 10000);
  },

  async silentLiveRefresh(fromRealtime = false) {
    if (!window.AppState.session) return;
    try {
      const prevSig = this.lastDataSignature;
      await this.refreshData();
      const newSig = this.computeDataSignature();
      const changed = prevSig !== "" && newSig !== prevSig;
      this.lastDataSignature = newSig;

      const label = document.getElementById("live-sync-time");
      if (label) {
        const now = new Date();
        const hh = String(now.getHours()).padStart(2, "0");
        const mm = String(now.getMinutes()).padStart(2, "0");
        const ss = String(now.getSeconds()).padStart(2, "0");
        label.textContent = `${this.realtimeConnected ? "● En vivo" : "● Sync"} ${hh}:${mm}:${ss}`;
      }

      if (!changed && !fromRealtime) return;

      const modalOpen = !document.getElementById("modal-overlay")?.classList.contains("hidden");
      const activeTag = document.activeElement?.tagName || "";
      const isTyping = activeTag === "INPUT" || activeTag === "TEXTAREA" || activeTag === "SELECT";
      const inScanner = window.AppState.currentView === "scanner";
      const inSettings = window.AppState.currentView === "settings";

      if (!modalOpen && !inScanner && !inSettings && !isTyping) {
        this.renderCurrentView();
      }
      if (changed) {
        this.updateAlertBadges();
      }
    } catch {
      // Silencioso en segundo plano
    }
  },

  async manualRefresh() {
    try {
      await this.refreshData();
      this.renderCurrentView();
      window.Utils.toast("Datos actualizados al instante desde la nube.", "success");
    } catch (err) {
      window.Utils.toast("No se pudo actualizar: " + err.message, "error");
    }
  },

  sendWhatsAppReminder(clientId) {
    const c = (window.AppState.clientes || []).find((x) => x.id === clientId);
    if (!c) return;
    const sym = window.AppState.config?.simbolo_moneda || "$";
    const negocio = window.AppState.config?.nombre_negocio || "Distribuidora";
    const saldoTxt = window.Utils.formatMoney(c.saldo_actual, sym);
    const msg = Number(c.saldo_actual) > 0
      ? `Hola ${c.nombre}, te escribimos de ${negocio}. Te compartimos el saldo actualizado de tu cuenta corriente: ${saldoTxt}. Quedamos a disposición por cualquier consulta. ¡Gracias!`
      : `Hola ${c.nombre}, te escribimos de ${negocio}. Tu cuenta corriente se encuentra al día (saldo: ${saldoTxt}). ¡Muchas gracias!`;
    const cleanPhone = String(c.telefono || "").replace(/[^\d]/g, "");
    const url = cleanPhone
      ? `https://wa.me/${cleanPhone}?text=${encodeURIComponent(msg)}`
      : `https://wa.me/?text=${encodeURIComponent(msg)}`;
    window.open(url, "_blank");
  },

  async logout() {
    if (!confirm("¿Cerrar sesión en esta PC?")) return;
    await window.Api.signOut();
    if (this.alertInterval) clearInterval(this.alertInterval);
    if (this.syncInterval) clearInterval(this.syncInterval);
    this.showAuthScreen();
  },

  async refreshData() {
    const [config, clientes, movimientos, cheques, tiqueItems, pendingTreasury] = await Promise.all([
      window.Api.getOrCreateConfig(),
      window.Api.getClientesResumen(),
      window.Api.getMovimientos(),
      window.Api.getCheques(),
      window.Api.getAllTiqueItems(),
      window.Api.getPendingTreasuryPayments(),
    ]);
    window.AppState.config = config;
    window.AppState.clientes = clientes;
    window.AppState.movimientos = movimientos;
    window.AppState.cheques = cheques;
    window.AppState.tiqueItems = tiqueItems;
    window.AppState.pendingTreasuryPayments = pendingTreasury || [];

    window.Api.syncClientsToTreasury(clientes);
    document.getElementById("brand-business-name").textContent = config?.nombre_negocio || "Cuentas Corrientes";
    this.updateAlertBadges();
  },

  updateAlertBadges() {
    const { clientes, cheques, config } = window.AppState;
    const today = window.Utils.todayISO();
    const limitCheque = window.Utils.addDaysISO(today, config?.dias_aviso_cheque ?? 3);

    const clientAlerts = (clientes || []).filter((c) => c.activo && (c.excede_limite || c.en_mora)).length;
    const checkAlerts = (cheques || []).filter((ch) => ch.estado === "en_cartera" && ch.fecha_cobro <= limitCheque).length;

    const cBadge = document.getElementById("badge-clients");
    if (cBadge) {
      cBadge.textContent = clientAlerts;
      cBadge.classList.toggle("hidden", clientAlerts === 0);
    }
    const chBadge = document.getElementById("badge-checks");
    if (chBadge) {
      chBadge.textContent = checkAlerts;
      chBadge.classList.toggle("hidden", checkAlerts === 0);
    }
    const trCount = (window.AppState.pendingTreasuryPayments || []).length;
    const trBadge = document.getElementById("badge-treasury-pending");
    if (trBadge) {
      trBadge.textContent = trCount;
      trBadge.classList.toggle("hidden", trCount === 0);
    }
  },

  async updateAgentBadge() {
    const status = await window.Api.getWindowsAgentStatus();
    window.AppState.agentStatus = status;
    const el = document.getElementById("windows-agent-pill");
    if (!el) return;
    if (status?.running) {
      el.className = "px-2.5 py-1 rounded-full text-[11px] font-semibold bg-emerald-500/20 text-emerald-300 border border-emerald-500/30";
      el.textContent = "● App de Escritorio Activa";
    } else {
      el.className = "px-2.5 py-1 rounded-full text-[11px] font-semibold bg-slate-700 text-slate-300";
      el.textContent = "☁️ Conectado a la Nube";
    }
  },

  startPeriodicAlerts() {
    if (this.alertInterval) clearInterval(this.alertInterval);
    const mins = Math.max(5, window.AppState.config?.intervalo_alerta_minutos || 15);
    this.alertInterval = setInterval(async () => {
      try {
        await this.refreshData();
        const excedidos = (window.AppState.clientes || []).filter((c) => c.activo && c.excede_limite);
        if (excedidos.length > 0) {
          this.notifyBrowser(
            `⚠️ ${excedidos.length} mayorista(s) exceden su límite`,
            excedidos.map((c) => c.nombre).slice(0, 4).join(", ")
          );
        }
      } catch {
        // Silencioso en segundo plano
      }
    }, mins * 60 * 1000);
  },

  notifyBrowser(title, body) {
    if (!("Notification" in window)) return;
    if (Notification.permission === "granted") {
      new Notification(title, { body });
    }
  },

  async requestBrowserNotifications() {
    if (!("Notification" in window)) {
      window.Utils.toast("Este navegador no soporta notificaciones de escritorio.", "warning");
      return;
    }
    const perm = await Notification.requestPermission();
    window.Utils.toast(
      perm === "granted" ? "¡Notificaciones del navegador activadas!" : "Permiso de notificaciones denegado.",
      perm === "granted" ? "success" : "warning"
    );
  },

  navigate(view, opts = {}) {
    window.AppState.currentView = view;
    location.hash = view;

    const views = ["dashboard", "scanner", "clients", "movements", "checks", "reports", "settings"];
    views.forEach((v) => {
      document.getElementById(`view-${v}`)?.classList.toggle("hidden", v !== view);
    });

    document.querySelectorAll("[data-nav]").forEach((btn) => {
      const active = btn.getAttribute("data-nav") === view;
      btn.classList.toggle("bg-blue-600", active);
      btn.classList.toggle("text-white", active);
      btn.classList.toggle("text-slate-300", !active);
      btn.classList.toggle("hover:bg-slate-800", !active);
    });

    if (view !== "clients") window.ClientsView.selectedClientId = null;

    if (view === "dashboard") window.DashboardView.render();
    else if (view === "scanner") window.ScannerView.render(opts.clientId || null);
    else if (view === "clients") window.ClientsView.render(opts);
    else if (view === "movements") window.MovementsView.render();
    else if (view === "checks") window.ChecksView.render();
    else if (view === "reports") window.ReportsView.render();
    else if (view === "settings") this.renderSettings();

    window.scrollTo({ top: 0, behavior: "smooth" });
  },

  renderCurrentView() {
    this.navigate(window.AppState.currentView || "dashboard");
  },

  openClientDetail(clientId) {
    window.ClientsView.selectedClientId = clientId;
    this.navigate("clients");
  },

  openQuickPayment(clientId = null) {
    window.MovementsView.openPaymentModal(clientId);
  },

  // ---------------- VISTA CONFIGURACIÓN ----------------
  async renderSettings() {
    const container = document.getElementById("view-settings");
    const cfg = window.AppState.config || {};
    const savedGeminiKey = localStorage.getItem("cm_gemini_api_key") || "";
    const [agent, equipo] = await Promise.all([
      window.Api.getWindowsAgentStatus(),
      window.Api.getEquipoAutorizado().catch(() => []),
    ]);
    window.AppState.agentStatus = agent;
    this.updateAgentBadge();

    container.innerHTML = `
      <div class="space-y-6 max-w-4xl">
        <div>
          <h1 class="text-2xl font-bold text-slate-900">Configuración, IA y Respaldos</h1>
          <p class="text-sm text-slate-500">Ajustá alertas, tu API Key de Google Gemini, el agente de segundo plano de Windows y copias de seguridad</p>
        </div>

        <!-- Datos del negocio y alertas -->
        <form id="form-settings" class="bg-white rounded-2xl border border-slate-200 shadow-sm p-6 space-y-4">
          <h2 class="font-bold text-slate-800 text-base">Datos del Negocio y Reglas de Alertas</h2>
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Nombre de tu Negocio / Distribuidora (aparece en los PDF)</label>
              <input type="text" name="nombre_negocio" value="${window.Utils.escapeHtml(cfg.nombre_negocio || "")}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Símbolo de Moneda</label>
              <input type="text" name="simbolo_moneda" value="${window.Utils.escapeHtml(cfg.simbolo_moneda || "$")}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Días de Mora por Defecto (clientes nuevos)</label>
              <input type="number" min="0" name="dias_alerta_mora_default" value="${cfg.dias_alerta_mora_default ?? 30}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Avisar Cheques con Anticipación (días)</label>
              <input type="number" min="0" name="dias_aviso_cheque" value="${cfg.dias_aviso_cheque ?? 3}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Intervalo de Revisión de Alertas (minutos)</label>
              <input type="number" min="5" name="intervalo_alerta_minutos" value="${cfg.intervalo_alerta_minutos ?? 15}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
          </div>
          <div class="flex flex-wrap gap-3 pt-2">
            <button type="submit" class="px-5 py-2.5 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-sm font-semibold">Guardar Configuración</button>
            <button type="button" onclick="App.requestBrowserNotifications()" class="px-4 py-2.5 bg-slate-100 hover:bg-slate-200 text-slate-800 rounded-xl text-sm font-semibold">🔔 Activar Notificaciones del Navegador</button>
          </div>
        </form>

        <!-- Equipo / Cuentas autorizadas (Multi-PC) -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-6 space-y-4">
          <div>
            <h2 class="font-bold text-slate-800 text-base">👥 Equipo y PCs con Acceso Compartido en Vivo</h2>
            <p class="text-xs text-slate-500 mt-0.5">Todas las cuentas listadas abajo comparten exactamente los mismos clientes, tiques, pagos, cheques y fotos en tiempo real.</p>
          </div>
          <div class="divide-y divide-slate-100 border border-slate-200 rounded-xl overflow-hidden">
            ${equipo.length === 0 ? `<div class="p-3 text-xs text-slate-400">Sin miembros cargados.</div>` : equipo.map((m) => `
              <div class="px-4 py-2.5 flex items-center justify-between text-xs bg-white">
                <div>
                  <span class="font-semibold text-slate-800">${window.Utils.escapeHtml(m.email)}</span>
                  <span class="ml-2 px-2 py-0.5 rounded-full text-[10px] font-bold ${m.rol === "admin" ? "bg-blue-100 text-blue-800" : "bg-slate-100 text-slate-600"}">${window.Utils.escapeHtml(m.rol)}</span>
                </div>
                ${m.rol !== "admin" ? `<button onclick="App.removeTeamMember(${m.id}, '${window.Utils.escapeHtml(m.email)}')" class="text-rose-600 hover:underline font-semibold">Quitar</button>` : `<span class="text-slate-400">Principal</span>`}
              </div>
            `).join("")}
          </div>
          <div class="flex flex-col sm:flex-row gap-2">
            <input type="email" id="cfg-team-email" placeholder="Agregar correo de otra PC / empleado..." class="flex-1 px-3 py-2 text-sm border border-slate-300 rounded-xl">
            <button onclick="App.addTeamMember()" class="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-xs font-bold">+ Autorizar Correo</button>
          </div>
        </div>

        <!-- API Key de Google Gemini -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-6 space-y-3">
          <h2 class="font-bold text-slate-800 text-base">✨ Motor de IA para Lectura de Tiques (Google Gemini)</h2>
          <p class="text-xs text-slate-600">
            Obtené tu API Key gratuita en <a href="https://aistudio.google.com/apikey" target="_blank" class="text-blue-600 font-semibold underline">Google AI Studio (aistudio.google.com/apikey)</a>.
            Podés guardarla acá en este dispositivo (para empezar al instante) o cargarla una sola vez como secreto <code>GEMINI_API_KEY</code> en Supabase Edge Functions para que funcione automáticamente en tu PC y celulares sin ingresarla en cada uno.
          </p>
          <div class="flex flex-col sm:flex-row gap-2">
            <input type="password" id="cfg-gemini-key" value="${window.Utils.escapeHtml(savedGeminiKey)}" placeholder="Pegá tu clave AIzaSy..." class="flex-1 px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            <button onclick="App.saveGeminiKey()" class="px-5 py-2.5 bg-indigo-600 hover:bg-indigo-700 text-white rounded-xl text-sm font-semibold">Guardar Key</button>
          </div>
        </div>

        <!-- Agente de Windows en Segundo Plano y Respaldos -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-6 space-y-4">
          <div class="flex items-center justify-between flex-wrap gap-2">
            <h2 class="font-bold text-slate-800 text-base">🖥️ Agente en Segundo Plano de Windows y Respaldos Diarios</h2>
            <span class="px-3 py-1 rounded-full text-xs font-bold ${agent?.running ? "bg-emerald-100 text-emerald-800" : "bg-slate-100 text-slate-600"}">
              ${agent?.running ? "● Conectado en esta PC" : "No detectado en este dispositivo"}
            </span>
          </div>

          ${agent?.running ? `
            <div class="text-xs bg-emerald-50 border border-emerald-200 rounded-xl p-4 text-emerald-900 space-y-1">
              <div><b>Estado:</b> Corriendo en la bandeja del sistema (junto al reloj de Windows).</div>
              <div><b>Sesión sincronizada:</b> ${window.Utils.escapeHtml(agent.email || "Pendiente")}</div>
              <div><b>Último respaldo local (BD + fotos):</b> ${window.Utils.escapeHtml(agent.last_backup || "Todavía no ejecutado hoy")}</div>
              <div><b>Carpeta de respaldos:</b> <code>${window.Utils.escapeHtml(agent.backup_dir || "")}</code></div>
            </div>
            <div class="flex flex-wrap gap-2">
              <button onclick="App.runAgentAlerts()" class="px-4 py-2 bg-amber-500 hover:bg-amber-600 text-white rounded-xl text-xs font-bold">🔔 Probar Alerta de Escritorio Ahora</button>
              <button onclick="App.runAgentBackup()" class="px-4 py-2 bg-emerald-600 hover:bg-emerald-700 text-white rounded-xl text-xs font-bold">💾 Ejecutar Respaldo Local (BD + Fotos) Ahora</button>
            </div>
          ` : `
            <p class="text-xs text-slate-600">
              Si estás desde el celular o abriste el archivo sin el agente, podés igualmente descargar un respaldo completo manual abajo. En tu PC con Windows, ejecutá <code>windows-agent\\Instalar-Inicio-Automatico.bat</code> para que corra siempre en segundo plano al encender la PC, tire notificaciones nativas de Windows y haga copias de seguridad diarias automáticas de la base de datos y fotos.
            </p>
          `}

          <div class="pt-2 border-t border-slate-100">
            <button onclick="App.downloadManualBackup()" class="px-4 py-2.5 bg-slate-900 hover:bg-slate-800 text-white rounded-xl text-xs font-semibold">
              ⬇️ Descargar Respaldo Completo de Datos (.json)
            </button>
          </div>
        </div>
      </div>
    `;

    document.getElementById("form-settings").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      try {
        await window.Api.saveConfig({
          nombre_negocio: String(fd.get("nombre_negocio") || "").trim() || "Mi Distribuidora Mayorista",
          simbolo_moneda: String(fd.get("simbolo_moneda") || "$").trim() || "$",
          dias_alerta_mora_default: Math.max(0, parseInt(fd.get("dias_alerta_mora_default"), 10) || 30),
          dias_aviso_cheque: Math.max(0, parseInt(fd.get("dias_aviso_cheque"), 10) || 3),
          intervalo_alerta_minutos: Math.max(5, parseInt(fd.get("intervalo_alerta_minutos"), 10) || 15),
        });
        await this.refreshData();
        this.startPeriodicAlerts();
        window.Utils.toast("Configuración guardada.", "success");
      } catch (err) {
        window.Utils.toast("Error guardando configuración: " + err.message, "error");
      }
    };
  },

  async addTeamMember() {
    const input = document.getElementById("cfg-team-email");
    const email = input?.value?.trim();
    if (!email) return;
    try {
      await window.Api.addMiembroEquipo(email);
      window.Utils.toast(`Correo ${email} autorizado para compartir los datos.`, "success");
      this.renderSettings();
    } catch (err) {
      window.Utils.toast("No se pudo agregar: " + err.message, "error");
    }
  },

  async removeTeamMember(id, email) {
    if (!confirm(`¿Quitar acceso compartido a ${email}? (No borra ningún dato cargado)`)) return;
    try {
      await window.Api.removeMiembroEquipo(id);
      window.Utils.toast("Acceso revocado.", "info");
      this.renderSettings();
    } catch (err) {
      window.Utils.toast("Error: " + err.message, "error");
    }
  },

  saveGeminiKey() {
    const val = document.getElementById("cfg-gemini-key")?.value?.trim() || "";
    if (val) {
      localStorage.setItem("cm_gemini_api_key", val);
      window.Utils.toast("API Key de Gemini guardada en este dispositivo.", "success");
    } else {
      localStorage.removeItem("cm_gemini_api_key");
      window.Utils.toast("API Key local eliminada (se usará el secreto de Supabase si está configurado).", "info");
    }
  },

  async runAgentAlerts() {
    try {
      const res = await window.Api.triggerWindowsAgentAlertCheck();
      window.Utils.toast(res.message || "Verificación de alertas enviada al agente.", "success");
    } catch (err) {
      window.Utils.toast(err.message, "error");
    }
  },

  async runAgentBackup() {
    try {
      window.Utils.toast("Iniciando respaldo de base de datos y fotos...", "info");
      const res = await window.Api.triggerWindowsAgentBackup();
      window.Utils.toast(res.message || "Respaldo completado.", "success");
      this.renderSettings();
    } catch (err) {
      window.Utils.toast(err.message, "error");
    }
  },

  async downloadManualBackup() {
    try {
      const data = await window.Api.exportFullBackupJSON();
      window.Utils.downloadFile(
        JSON.stringify(data, null, 2),
        `Respaldo_Mayoristas_${window.Utils.todayISO()}.json`,
        "application/json"
      );
      window.Utils.toast("Respaldo JSON descargado.", "success");
    } catch (err) {
      window.Utils.toast("Error exportando respaldo: " + err.message, "error");
    }
  },

  // ---------------- MODALES Y LIGHTBOX ----------------
  openModal(title, htmlContent) {
    document.getElementById("modal-title").textContent = title;
    document.getElementById("modal-body").innerHTML = htmlContent;
    document.getElementById("modal-overlay").classList.remove("hidden");
  },

  closeModal() {
    if (window.MovementsView?.cleanupPaymentModal) window.MovementsView.cleanupPaymentModal();
    document.getElementById("modal-overlay").classList.add("hidden");
    document.getElementById("modal-body").innerHTML = "";
  },

  openImageLightbox(src, caption = "") {
    document.getElementById("lightbox-img").src = src;
    document.getElementById("lightbox-caption").textContent = caption;
    document.getElementById("lightbox-overlay").classList.remove("hidden");
  },

  closeLightbox() {
    document.getElementById("lightbox-overlay").classList.add("hidden");
    document.getElementById("lightbox-img").src = "";
  },
};

document.addEventListener("DOMContentLoaded", () => {
  window.App.bootstrap();
});
