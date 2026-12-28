// Gestión de Pagos (Efectivo, Transferencia, Cheque) + Notas de Crédito, Devoluciones y Ajustes

window.MovementsView = {
  filterClient: "",
  filterTipo: "",
  filterFrom: "",
  filterTo: "",
  paymentFileData: null,
  paymentRawAI: null,
  paymentPasteHandler: null,
  isReadingTransferAI: false,

  getTiqueImp(mov) {
    if (!mov || mov.tipo !== "tique") return null;
    const saved = (window.AppState.tiquesImputacion || {})[String(mov.id)] || {};
    const raw = (mov.ia_raw_json && typeof mov.ia_raw_json === "object" && mov.ia_raw_json._imputacion_ventas) || {};
    return {
      sucursal_key: saved.sucursal_key || raw.sucursal_key || "",
      sucursal_nombre: saved.sucursal_nombre || raw.sucursal_nombre || "",
      sector: saved.sector || raw.sector || "Carne",
    };
  },

  getAvailableBranchesForClient(clientId) {
    const out = [];
    const seen = new Set();
    const own = (window.AppState.clientBranchesMap || {})[String(clientId)] || [];
    if (Array.isArray(own)) {
      own.forEach((b) => {
        if (!b || !b.key) return;
        const k = String(b.key);
        if (seen.has(k)) return;
        seen.add(k);
        out.push({ key: k, nombre: b.nombre || k, direccion: b.direccion || "", isClientBranch: true });
      });
    }
    const comp = window.AppState.branches || [];
    comp.forEach((b) => {
      if (!b || !b.key) return;
      const k = String(b.key);
      if (seen.has(k)) return;
      seen.add(k);
      out.push({ key: k, nombre: b.nombre || k, direccion: "", isClientBranch: false });
    });
    return out;
  },

  getMovBranch(mov) {
    if (!mov) return { sucursal_key: "", sucursal_nombre: "" };
    const mapped = (window.AppState.movSucursalMap || {})[String(mov.id)];
    if (mapped && mapped.sucursal_key) {
      return { sucursal_key: String(mapped.sucursal_key), sucursal_nombre: String(mapped.sucursal_nombre || mapped.sucursal_key) };
    }
    const rawSuc = mov.ia_raw_json && typeof mov.ia_raw_json === "object" && mov.ia_raw_json._imputacion_sucursal;
    if (rawSuc && rawSuc.sucursal_key) {
      return { sucursal_key: String(rawSuc.sucursal_key), sucursal_nombre: String(rawSuc.sucursal_nombre || rawSuc.sucursal_key) };
    }
    if (mov.tipo === "tique") {
      const imp = this.getTiqueImp(mov);
      if (imp && imp.sucursal_key) {
        return { sucursal_key: String(imp.sucursal_key), sucursal_nombre: String(imp.sucursal_nombre || imp.sucursal_key) };
      }
    }
    return { sucursal_key: "", sucursal_nombre: "" };
  },

  getClientBranchBalance(clientId, branchKey) {
    if (!clientId || !branchKey) return 0;
    const movs = (window.AppState.movimientos || []).filter((m) => Number(m.cliente_id) === Number(clientId) && !m.anulado);
    let bal = 0;
    movs.forEach((m) => {
      const br = this.getMovBranch(m);
      if (branchKey === "__SIN_SUCURSAL__") {
        if (br.sucursal_key) return;
      } else if (br.sucursal_key !== branchKey) {
        return;
      }
      bal += window.Utils.isDebit(m.tipo) ? Number(m.monto || 0) : -Number(m.monto || 0);
    });
    return Number(bal.toFixed(2));
  },

  populateBranchSelect(selectEl, clientId, selectedKey = "", emptyLabel = "-- Sin sucursal específica --") {
    if (!selectEl) return;
    const opts = this.getAvailableBranchesForClient(clientId);
    const own = opts.filter((b) => b.isClientBranch);
    const comp = opts.filter((b) => !b.isClientBranch);
    let html = `<option value="">${emptyLabel}</option>`;
    if (own.length) {
      html += `<optgroup label="Sucursales del cliente">` + own.map((b) =>
        `<option value="${window.Utils.escapeHtml(b.key)}" data-name="${window.Utils.escapeHtml(b.nombre)}" ${b.key === selectedKey ? "selected" : ""}>${window.Utils.escapeHtml(b.nombre)}${b.direccion ? " (" + window.Utils.escapeHtml(b.direccion) + ")" : ""}</option>`
      ).join("") + `</optgroup>`;
    }
    if (comp.length) {
      html += `<optgroup label="Sucursales de la empresa">` + comp.map((b) =>
        `<option value="${window.Utils.escapeHtml(b.key)}" data-name="${window.Utils.escapeHtml(b.nombre)}" ${b.key === selectedKey ? "selected" : ""}>${window.Utils.escapeHtml(b.nombre)}</option>`
      ).join("") + `</optgroup>`;
    }
    selectEl.innerHTML = html;
    if (selectedKey && Array.from(selectEl.options).some((o) => o.value === selectedKey)) {
      selectEl.value = selectedKey;
    }
  },

  refreshPaymentBranches(preselectedBranchKey = "") {
    const cliId = document.getElementById("pay-cliente")?.value || "";
    const sel = document.getElementById("pay-sucursal");
    const keepKey = preselectedBranchKey !== undefined && preselectedBranchKey !== null && preselectedBranchKey !== "" ? preselectedBranchKey : (sel?.value || "");
    this.populateBranchSelect(sel, cliId, keepKey, "-- Pago general (todas) --");
    this.updatePayBalanceHint();
  },

  updatePayBalanceHint() {
    const btn = document.getElementById("btn-fill-pay-bal");
    if (!btn) return;
    const sKey = document.getElementById("pay-sucursal")?.value || "";
    btn.textContent = sKey ? "Saldar esta sucursal" : "Saldar total del cliente";
  },

  render() {
    const container = document.getElementById("view-movements");
    const { clientes, movimientos, config, pendingTreasuryPayments } = window.AppState;
    const sym = config?.simbolo_moneda || "$";
    const pendingList = pendingTreasuryPayments || [];

    const filtered = (movimientos || []).filter((m) => {
      if (m.anulado) return false;
      if (this.filterClient && String(m.cliente_id) !== String(this.filterClient)) return false;
      if (this.filterTipo && m.tipo !== this.filterTipo) return false;
      if (this.filterFrom && m.fecha < this.filterFrom) return false;
      if (this.filterTo && m.fecha > this.filterTo) return false;
      return true;
    });

    container.innerHTML = `
      <div class="space-y-5">
        <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 pb-4 border-b border-slate-200">
          <div>
            <h1 class="text-xl font-bold text-slate-900">Pagos y Movimientos</h1>
            <p class="text-xs text-slate-500 mt-0.5">Cobros en efectivo, cheques o transferencias, notas de crédito, devoluciones y ajustes</p>
          </div>
          <div class="flex flex-wrap gap-2">
            <button onclick="MovementsView.openPaymentModal()" class="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-xs font-semibold shadow-sm">
              Registrar Pago
            </button>
            <button onclick="MovementsView.openAdjustmentModal()" class="px-4 py-2 bg-slate-900 hover:bg-slate-800 text-white rounded-xl text-xs font-semibold shadow-sm">
              Nota Créd. / Devolución / Ajuste
            </button>
          </div>
        </div>

        ${pendingList.length > 0 ? `
          <div class="rounded-2xl border-2 border-amber-300 bg-amber-50 p-4 space-y-3">
            <div>
              <h2 class="text-sm font-bold text-amber-950">Pagos ingresados desde Tesorería pendientes de aprobación (${pendingList.length})</h2>
              <p class="text-xs text-amber-800">Al aprobar, el pago se acreditará en la cuenta corriente del cliente.</p>
            </div>
            <div class="divide-y divide-amber-200 rounded-xl border border-amber-200 bg-white">
              ${pendingList.map((p) => `
                <div class="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
                  <div>
                    <div class="font-bold text-slate-900">${window.Utils.escapeHtml(p.client_name)}</div>
                    <div class="text-xs text-slate-500">${window.Utils.formatDate(p.payment_date)} · ${window.Utils.escapeHtml((p.method || "efectivo").toUpperCase())}${p.notes ? " · " + window.Utils.escapeHtml(p.notes) : ""}</div>
                  </div>
                  <div class="flex items-center gap-2.5">
                    <span class="font-extrabold text-emerald-700">${window.Utils.formatMoney(p.amount, sym)}</span>
                    <button onclick="MovementsView.approveTreasury('${p.id}')" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-blue-600 hover:bg-blue-700 text-white">Aprobar</button>
                    <button onclick="MovementsView.rejectTreasury('${p.id}')" class="px-3 py-1.5 text-xs font-bold rounded-lg border border-rose-200 bg-rose-50 hover:bg-rose-100 text-rose-700">Rechazar</button>
                  </div>
                </div>
              `).join("")}
            </div>
          </div>
        ` : ""}

        <!-- Filtros -->
        <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-5 gap-3">
          <select onchange="MovementsView.filterClient=this.value; MovementsView.render()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
            <option value="">Todos los clientes</option>
            ${clientes.filter((c) => c.activo !== false).map((c) => `<option value="${c.id}" ${String(this.filterClient) === String(c.id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
          </select>
          <select onchange="MovementsView.filterTipo=this.value; MovementsView.render()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
            <option value="">Todos los tipos</option>
            <option value="tique" ${this.filterTipo === "tique" ? "selected" : ""}>Tiques</option>
            <option value="pago" ${this.filterTipo === "pago" ? "selected" : ""}>Pagos</option>
            <option value="nota_credito" ${this.filterTipo === "nota_credito" ? "selected" : ""}>Notas de Crédito</option>
            <option value="devolucion" ${this.filterTipo === "devolucion" ? "selected" : ""}>Devoluciones</option>
            <option value="ajuste_debito" ${this.filterTipo === "ajuste_debito" ? "selected" : ""}>Ajuste Débito</option>
            <option value="ajuste_credito" ${this.filterTipo === "ajuste_credito" ? "selected" : ""}>Ajuste Crédito</option>
            <option value="cheque_rechazado" ${this.filterTipo === "cheque_rechazado" ? "selected" : ""}>Cheque Rechazado</option>
          </select>
          <input type="date" value="${this.filterFrom}" onchange="MovementsView.filterFrom=this.value; MovementsView.render()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl">
          <input type="date" value="${this.filterTo}" onchange="MovementsView.filterTo=this.value; MovementsView.render()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl">
          <button onclick="MovementsView.filterClient=''; MovementsView.filterTipo=''; MovementsView.filterFrom=''; MovementsView.filterTo=''; MovementsView.render()" class="px-3 py-2 text-xs font-semibold rounded-xl bg-slate-100 hover:bg-slate-200 text-slate-700">Limpiar filtros</button>
        </div>

        <!-- Tabla -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm overflow-hidden">
          <div class="overflow-x-auto">
            <table class="w-full text-sm">
              <thead class="bg-slate-50 text-xs uppercase text-slate-500 border-b border-slate-200">
                <tr>
                  <th class="px-4 py-3 text-left">Fecha</th>
                  <th class="px-4 py-3 text-left">Cliente</th>
                  <th class="px-4 py-3 text-left">Tipo</th>
                  <th class="px-4 py-3 text-left">Medio / Comprobante / Detalle</th>
                  <th class="px-4 py-3 text-right">Monto</th>
                  <th class="px-4 py-3 text-center">Comprobante</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${filtered.length === 0 ? `
                  <tr><td colspan="6" class="p-8 text-center text-slate-400">No hay movimientos registrados con estos filtros.</td></tr>
                ` : filtered.slice(0, 150).map((m) => {
                  const isDeb = window.Utils.isDebit(m.tipo);
                  return `
                    <tr class="hover:bg-slate-50">
                      <td class="px-4 py-3 whitespace-nowrap text-slate-700">${window.Utils.formatDate(m.fecha)}</td>
                      <td class="px-4 py-3 font-semibold text-slate-900">
                        <button onclick="App.openClientDetail(${m.cliente_id})" class="hover:text-blue-600 hover:underline text-left">${window.Utils.escapeHtml(m.clientes?.nombre || "Cliente")}</button>
                      </td>
                      <td class="px-4 py-3 whitespace-nowrap">
                        <span class="px-2 py-0.5 text-xs font-semibold rounded-full ${window.Utils.tipoBadgeClass(m.tipo)}">${window.Utils.tipoLabel(m.tipo)}</span>
                      </td>
                      <td class="px-4 py-3 text-xs text-slate-600">
                        ${(() => {
                          const br = MovementsView.getMovBranch(m);
                          if (m.tipo === "tique") {
                            const imp = MovementsView.getTiqueImp(m);
                            const brLabel = (imp && imp.sucursal_nombre) ? imp.sucursal_nombre : br.sucursal_nombre;
                            return brLabel
                              ? `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-bold bg-blue-50 text-blue-700 border border-blue-200">${window.Utils.escapeHtml(brLabel)} · ${window.Utils.escapeHtml((imp && imp.sector) || "Carne")}</span></div>`
                              : `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-semibold bg-amber-50 text-amber-700 border border-amber-200">Sin sucursal asignada</span></div>`;
                          }
                          if (br && br.sucursal_nombre) {
                            return `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-bold bg-indigo-50 text-indigo-700 border border-indigo-200">${window.Utils.escapeHtml(br.sucursal_nombre)}</span></div>`;
                          }
                          return "";
                        })()}
                        ${m.medio_pago ? `<b>${window.Utils.medioPagoLabel(m.medio_pago)}</b>` : ""}
                        ${m.banco ? ` · ${window.Utils.escapeHtml(m.banco)}` : ""}
                        ${m.numero_comprobante ? ` · N° ${window.Utils.escapeHtml(m.numero_comprobante)}` : ""}
                        ${m.referencia_pago ? `<div class="text-slate-400">${window.Utils.escapeHtml(m.referencia_pago)}</div>` : ""}
                        ${m.descripcion ? `<div class="text-slate-500">${window.Utils.escapeHtml(m.descripcion)}</div>` : ""}
                      </td>
                      <td class="px-4 py-3 text-right font-bold whitespace-nowrap ${isDeb ? "text-rose-700" : "text-emerald-700"}">
                        ${isDeb ? "+" : "-"}${window.Utils.formatMoney(m.monto, sym)}
                      </td>
                      <td class="px-4 py-3 text-center whitespace-nowrap space-x-1">
                        <button onclick="MovementsView.openEditMovementModal(${m.id})" class="px-2.5 py-1 text-xs rounded-lg bg-slate-100 text-slate-700 hover:bg-slate-200 font-semibold">Editar</button>
                        ${m.tipo === "tique" ? `<button onclick="ClientsView.viewMovementDetail(${m.id})" class="px-2.5 py-1 text-xs rounded-lg bg-blue-50 text-blue-700 hover:bg-blue-100 font-semibold">Detalle</button>` : ""}
                        ${m.comprobante_path && m.tipo !== "tique" ? `<button onclick="ClientsView.viewComprobante('${window.Utils.escapeHtml(m.comprobante_path)}')" class="px-2.5 py-1 text-xs rounded-lg bg-emerald-50 text-emerald-700 hover:bg-emerald-100 font-semibold">Ver</button>` : ""}
                      </td>
                    </tr>
                  `;
                }).join("")}
              </tbody>
            </table>
          </div>
        </div>
      </div>
    `;
  },

  openPaymentModal(preselectedClientId = null, preselectedBranchKey = "") {
    const clientes = (window.AppState.clientes || []).filter((c) => c.activo);
    const today = window.Utils.todayISO();
    const sym = window.AppState.config?.simbolo_moneda || "$";
    this.paymentFileData = null;
    this.paymentRawAI = null;
    this.isReadingTransferAI = false;

    window.App.openModal(
      "Registrar Pago de Mayorista",
      `
        <form id="form-payment" class="space-y-4">
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Cliente Mayorista *</label>
              <select name="cliente_id" id="pay-cliente" required onchange="MovementsView.refreshPaymentBranches('')" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white">
                <option value="">-- Seleccionar cliente --</option>
                ${clientes.map((c) => {
                  const s = Number(c.saldo_actual || 0);
                  const txt = s < 0 ? `A favor: ${window.Utils.formatMoney(Math.abs(s), sym)}` : `Debe: ${window.Utils.formatMoney(s, sym)}`;
                  return `<option value="${c.id}" ${String(preselectedClientId) === String(c.id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)} (${txt})</option>`;
                }).join("")}
              </select>
            </div>

            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Sucursal del Cliente / Imputación (opcional)</label>
              <select name="sucursal_key" id="pay-sucursal" onchange="MovementsView.updatePayBalanceHint()" class="w-full px-3 py-2 text-sm border border-blue-200 bg-blue-50/30 rounded-xl font-semibold text-slate-800">
                <option value="">-- Pago general (todas) --</option>
              </select>
            </div>

            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Medio de Pago *</label>
              <select name="medio_pago" id="pay-medio" onchange="MovementsView.togglePaymentFields()" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white font-semibold">
                <option value="efectivo">Efectivo</option>
                <option value="transferencia">Transferencia Bancaria</option>
                <option value="cheque">Cheque (Común / Diferido / eCheq)</option>
              </select>
            </div>

            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha de Pago *</label>
              <input type="date" name="fecha" id="pay-fecha" required value="${today}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>

            <div class="sm:col-span-2">
              <div class="flex items-center justify-between mb-1">
                <label class="text-xs font-semibold text-slate-700">Monto Pagado *</label>
                <button type="button" id="btn-fill-pay-bal" onclick="MovementsView.fillFullBalance()" class="text-xs font-semibold text-blue-600 hover:underline">Saldar total del cliente</button>
              </div>
              <input type="number" step="0.01" min="0.01" name="monto" id="pay-monto" required placeholder="0.00" class="w-full px-3 py-2.5 text-base font-bold border border-slate-300 rounded-xl">
            </div>
          </div>

          <!-- Campos para Efectivo -->
          <div id="pay-fields-efectivo" class="grid grid-cols-1 gap-3 bg-slate-50 p-3.5 rounded-xl border border-slate-200">
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">N° de Recibo Interno (opcional)</label>
              <input type="text" name="nro_recibo" placeholder="Ej: REC-00124" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
            </div>
          </div>

          <!-- Campos para Transferencia (con lectura automática) -->
          <div id="pay-fields-transferencia" class="hidden space-y-3 bg-blue-50/60 p-3.5 rounded-xl border border-blue-200">
            <div class="bg-white border border-blue-200 rounded-xl p-3 space-y-2.5">
              <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
                <div>
                  <div class="text-xs font-bold text-slate-900">Autocompletar transferencia desde imagen</div>
                  <div class="text-[11px] text-slate-500">Suba el comprobante o pegue una captura con <b>Ctrl+V</b></div>
                </div>
                <label class="px-3 py-1.5 bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold rounded-lg cursor-pointer text-center shrink-0">
                  Leer imagen
                  <input type="file" id="pay-transfer-ai-file" accept="image/*,application/pdf" class="hidden" onchange="MovementsView.onTransferFileSelected(event)">
                </label>
              </div>
              <div id="pay-transfer-preview-row" class="hidden flex items-center gap-3 pt-1">
                <img id="pay-transfer-thumb" class="w-14 h-14 object-cover rounded-lg border border-slate-200 cursor-zoom-in hidden" onclick="MovementsView.zoomTransferPreview()" alt="Comprobante">
                <div id="pay-transfer-pdf-badge" class="hidden px-2.5 py-2 rounded-lg bg-slate-100 text-xs font-bold text-slate-700">PDF</div>
                <div class="flex-1 min-w-0">
                  <div id="pay-transfer-filename" class="text-xs font-semibold text-slate-700 truncate"></div>
                  <button type="button" id="btn-reread-transfer" onclick="MovementsView.analyzeTransferWithAI()" class="mt-1 text-[11px] font-bold text-blue-600 hover:underline">Volver a leer comprobante</button>
                </div>
              </div>
              <div id="pay-transfer-ai-status" class="hidden text-xs rounded-lg p-2.5"></div>
            </div>

            <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">N° de Comprobante / COELSA *</label>
                <input type="text" name="trans_nro" id="pay-trans-nro" placeholder="Ej: COELSA 98451230" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Banco / Billetera</label>
                <input type="text" name="trans_banco" id="pay-trans-banco" placeholder="Ej: Banco Galicia / Mercado Pago" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div class="sm:col-span-2">
                <label class="block text-xs font-semibold text-slate-700 mb-1">Emisor / CUIT / Alias / CBU</label>
                <input type="text" name="trans_ref" id="pay-trans-ref" placeholder="Ej: De Juan Perez -> Alias CARNES.MIGNANI" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
            </div>
          </div>

          <!-- Campos para Cheque -->
          <div id="pay-fields-cheque" class="hidden space-y-3 bg-slate-50 p-3.5 rounded-xl border border-slate-200">
            <div class="bg-white border border-blue-200 rounded-xl p-3 flex flex-col sm:flex-row sm:items-center justify-between gap-2">
              <div>
                <div class="text-xs font-bold text-slate-900">Autocompletar cheque desde fotografía o captura</div>
                <div id="pay-check-ai-status" class="text-[11px] text-slate-500">Suba una foto del cheque o pegue una imagen con Ctrl+V</div>
              </div>
              <label class="px-3 py-1.5 bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold rounded-lg cursor-pointer text-center shrink-0">
                Leer imagen de cheque
                <input type="file" accept="image/*" class="hidden" onchange="MovementsView.scanCheckImage(this.files[0])">
              </label>
            </div>
            <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">N° de Cheque *</label>
                <input type="text" name="chq_nro" id="chq-nro" placeholder="Ej: 45892103" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Banco Emisor *</label>
                <input type="text" name="chq_banco" id="chq-banco" placeholder="Ej: Banco Nación / Santander" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Tipo de Cheque</label>
                <select name="chq_tipo" id="chq-tipo" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
                  <option value="diferido">Cheque Diferido</option>
                  <option value="comun">Cheque Común (al día)</option>
                  <option value="echeq">eCheq (electrónico)</option>
                </select>
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha de Cobro / Depósito *</label>
                <input type="date" name="chq_fecha_cobro" id="chq-cobro" value="${window.Utils.addDaysISO(today, 30)}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Titular / Librador</label>
                <input type="text" name="chq_titular" id="chq-titular" placeholder="Nombre o razón social" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">CUIT Librador</label>
                <input type="text" name="chq_cuit" id="chq-cuit" placeholder="30-xxxxxxxx-x" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
              </div>
            </div>
          </div>

          <div id="pay-generic-file-box">
            <label class="block text-xs font-semibold text-slate-700 mb-1">Adjuntar Foto o PDF del Comprobante (opcional)</label>
            <input type="file" id="pay-file" accept="image/*,application/pdf" class="w-full text-xs text-slate-600 file:mr-3 file:py-2 file:px-3 file:rounded-xl file:border-0 file:text-xs file:font-semibold file:bg-slate-100 file:text-slate-700 hover:file:bg-slate-200">
          </div>

          <div>
            <label class="block text-xs font-semibold text-slate-700 mb-1">Observaciones</label>
            <input type="text" name="descripcion" id="pay-desc" placeholder="Notas adicionales del cobro..." class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
          </div>

          <div class="flex justify-end gap-2 pt-2">
            <button type="button" onclick="MovementsView.cleanupPaymentModal(); App.closeModal()" class="px-4 py-2 text-sm font-semibold rounded-xl bg-slate-100 text-slate-700">Cancelar</button>
            <button type="submit" id="btn-save-payment" class="px-5 py-2 text-sm font-semibold rounded-xl bg-blue-600 hover:bg-blue-700 text-white">Guardar Pago</button>
          </div>
        </form>
      `
    );

    // Permitir pegar captura de transferencia con Ctrl+V desde WhatsApp/Portapapeles
    this.cleanupPaymentModal();
    this.paymentPasteHandler = (ev) => {
      if (document.getElementById("modal-overlay")?.classList.contains("hidden")) {
        this.cleanupPaymentModal();
        return;
      }
      const items = ev.clipboardData?.items;
      if (!items) return;
      for (const item of items) {
        if (item.type && item.type.startsWith("image/")) {
          const file = item.getAsFile();
          if (file) {
            const medioEl = document.getElementById("pay-medio");
            if (medioEl && medioEl.value === "cheque") {
              this.scanCheckImage(file);
              ev.preventDefault();
              break;
            }
            if (medioEl && medioEl.value !== "transferencia") {
              medioEl.value = "transferencia";
              this.togglePaymentFields();
            }
            this.loadTransferFile(file);
            ev.preventDefault();
            break;
          }
        }
      }
    };
    window.addEventListener("paste", this.paymentPasteHandler);
    this.refreshPaymentBranches(preselectedBranchKey || "");

    document.getElementById("form-payment").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      const medio = fd.get("medio_pago");
      const clienteId = Number(fd.get("cliente_id"));
      const monto = Number(fd.get("monto"));
      const fecha = String(fd.get("fecha"));
      const btn = document.getElementById("btn-save-payment");

      if (medio === "cheque" && (!fd.get("chq_nro") || !fd.get("chq_banco") || !fd.get("chq_fecha_cobro"))) {
        window.Utils.toast("Completá N° de cheque, banco y fecha de cobro.", "warning");
        return;
      }

      btn.disabled = true;
      btn.textContent = "⏳ Guardando...";

      try {
        let comprobantePath = null;
        if ((medio === "transferencia" || medio === "cheque") && this.paymentFileData?.blob) {
          comprobantePath = await window.Api.uploadComprobante(this.paymentFileData.blob, medio === "cheque" ? "cheques" : "pagos", this.paymentFileData.filename);
        } else {
          const file = document.getElementById("pay-file")?.files?.[0];
          if (file) {
            const compressed = await window.Utils.compressImage(file);
            comprobantePath = await window.Api.uploadComprobante(compressed.blob, medio === "cheque" ? "cheques" : "pagos", compressed.filename);
          }
        }

        const sucSel = document.getElementById("pay-sucursal");
        const sKey = sucSel?.value || "";
        const sName = sKey ? (sucSel.options?.[sucSel.selectedIndex]?.dataset?.name || sKey) : "";
        let rawPayload = (medio === "transferencia" && this.paymentRawAI && typeof this.paymentRawAI === "object") ? { ...this.paymentRawAI } : null;
        if (sKey) {
          rawPayload = rawPayload || {};
          rawPayload._imputacion_sucursal = { sucursal_key: sKey, sucursal_nombre: sName };
        }

        const movPayload = {
          cliente_id: clienteId,
          tipo: "pago",
          fecha,
          monto,
          medio_pago: medio,
          descripcion: String(fd.get("descripcion") || "").trim() || null,
          comprobante_path: comprobantePath,
          ia_raw_json: rawPayload,
          numero_comprobante: null,
          banco: null,
          referencia_pago: null,
        };

        let chequePayload = null;
        if (medio === "efectivo") {
          movPayload.numero_comprobante = String(fd.get("nro_recibo") || "").trim() || null;
        } else if (medio === "transferencia") {
          movPayload.numero_comprobante = String(fd.get("trans_nro") || "").trim() || null;
          movPayload.banco = String(fd.get("trans_banco") || "").trim() || null;
          movPayload.referencia_pago = String(fd.get("trans_ref") || "").trim() || null;
        } else if (medio === "cheque") {
          const nro = String(fd.get("chq_nro") || "").trim();
          const banco = String(fd.get("chq_banco") || "").trim();
          const fechaCobro = String(fd.get("chq_fecha_cobro"));
          movPayload.numero_comprobante = nro;
          movPayload.banco = banco;
          movPayload.referencia_pago = `Cobro: ${window.Utils.formatDate(fechaCobro)}${fd.get("chq_titular") ? " · " + String(fd.get("chq_titular")).trim() : ""}`;
          chequePayload = {
            numero_cheque: nro,
            banco,
            tipo_cheque: String(fd.get("chq_tipo") || "diferido"),
            fecha_emision: fecha,
            fecha_cobro: fechaCobro,
            monto,
            titular: String(fd.get("chq_titular") || "").trim() || null,
            cuit_librador: String(fd.get("chq_cuit") || "").trim() || null,
            observaciones: movPayload.descripcion,
            comprobante_path: comprobantePath,
            estado: "en_cartera",
          };
        }

        const savedMov = await window.Api.createMovimientoYCheque(movPayload, chequePayload);
        if (savedMov && savedMov.id && sKey && window.Api.saveMovSucursalImputacion) {
          await window.Api.saveMovSucursalImputacion(savedMov.id, { sucursal_key: sKey, sucursal_nombre: sName });
        }
        this.cleanupPaymentModal();
        window.App.closeModal();
        await window.App.refreshData();
        window.Utils.toast(
          medio === "cheque"
            ? "Pago registrado y cheque agregado a la Cartera de Cheques."
            : "¡Pago registrado y descontado de la cuenta corriente!",
          "success"
        );
        window.App.renderCurrentView();
      } catch (err) {
        window.Utils.toast("Error al registrar pago: " + err.message, "error");
        btn.disabled = false;
        btn.textContent = "Guardar Pago";
      }
    };
  },

  cleanupPaymentModal() {
    if (this.paymentPasteHandler) {
      window.removeEventListener("paste", this.paymentPasteHandler);
      this.paymentPasteHandler = null;
    }
  },

  async onTransferFileSelected(event) {
    const file = event.target.files?.[0];
    if (!file) return;
    await this.loadTransferFile(file);
  },

  async loadTransferFile(file) {
    try {
      const compressed = await window.Utils.compressImage(file);
      this.paymentFileData = compressed;

      const row = document.getElementById("pay-transfer-preview-row");
      const thumb = document.getElementById("pay-transfer-thumb");
      const pdfBadge = document.getElementById("pay-transfer-pdf-badge");
      const nameEl = document.getElementById("pay-transfer-filename");
      if (row) row.classList.remove("hidden");
      if (nameEl) nameEl.textContent = compressed.filename || "comprobante.jpg";

      if (compressed.mimeType === "application/pdf") {
        thumb?.classList.add("hidden");
        pdfBadge?.classList.remove("hidden");
      } else {
        pdfBadge?.classList.add("hidden");
        if (thumb) {
          thumb.src = compressed.base64;
          thumb.classList.remove("hidden");
        }
      }

      await this.analyzeTransferWithAI();
    } catch (err) {
      window.Utils.toast("No se pudo cargar el comprobante: " + err.message, "error");
    }
  },

  zoomTransferPreview() {
    if (this.paymentFileData?.base64 && this.paymentFileData.mimeType !== "application/pdf") {
      window.App.openImageLightbox(this.paymentFileData.base64, "Comprobante de transferencia");
    }
  },

  async analyzeTransferWithAI() {
    if (!this.paymentFileData || this.isReadingTransferAI) return;
    this.isReadingTransferAI = true;

    const statusBox = document.getElementById("pay-transfer-ai-status");
    const btn = document.getElementById("btn-reread-transfer");
    if (btn) btn.disabled = true;
    if (statusBox) {
      statusBox.className = "text-xs rounded-lg p-2.5 bg-blue-50 text-blue-800 border border-blue-200";
      statusBox.textContent = "Leyendo datos del comprobante de transferencia...";
      statusBox.classList.remove("hidden");
    }

    try {
      const res = await window.Api.parseTransferWithAI(this.paymentFileData.base64, this.paymentFileData.mimeType);
      this.paymentRawAI = res;

      if (res.fecha) {
        const el = document.getElementById("pay-fecha");
        if (el) el.value = res.fecha;
      }
      if (Number(res.monto) > 0) {
        const el = document.getElementById("pay-monto");
        if (el) el.value = Number(res.monto).toFixed(2);
      }
      if (res.numero_comprobante) {
        const el = document.getElementById("pay-trans-nro");
        if (el) el.value = res.numero_comprobante;
      }
      if (res.banco) {
        const el = document.getElementById("pay-trans-banco");
        if (el) el.value = res.banco;
      }
      if (res.referencia_pago) {
        const el = document.getElementById("pay-trans-ref");
        if (el) el.value = res.referencia_pago;
      }
      if (res.observaciones) {
        const el = document.getElementById("pay-desc");
        if (el && !el.value.trim()) el.value = res.observaciones;
      }

      // Intentar preseleccionar cliente coincidente si todavía no eligió uno
      const cliSel = document.getElementById("pay-cliente");
      if (res.cliente_sugerido && cliSel && !cliSel.value) {
        const sug = window.Utils.normalizeProduct(res.cliente_sugerido);
        const tokens = sug.split(" ").filter((t) => t.length >= 3);
        const match = (window.AppState.clientes || []).find((c) => {
          const n = window.Utils.normalizeProduct(c.nombre + " " + (c.razon_social || ""));
          if (n.includes(sug) || sug.includes(n)) return true;
          return tokens.length > 0 && tokens.some((tk) => n.includes(tk));
        });
        if (match) cliSel.value = String(match.id);
      }

      const sym = window.AppState.config?.simbolo_moneda || "$";
      if (statusBox) {
        statusBox.className = "text-xs rounded-lg p-2.5 bg-emerald-50 text-emerald-800 border border-emerald-200";
        statusBox.innerHTML = `<b>Comprobante leído:</b> ${res.monto ? `<b>${window.Utils.formatMoney(res.monto, sym)}</b>` : "Monto a revisar"}${res.banco ? ` · ${window.Utils.escapeHtml(res.banco)}` : ""}${res.numero_comprobante ? ` · #${window.Utils.escapeHtml(res.numero_comprobante)}` : ""}${res.cliente_sugerido ? `<br>Remitente detectado: <i>${window.Utils.escapeHtml(res.cliente_sugerido)}</i>` : ""}. Revise los campos y guarde.`;
      }
      window.Utils.toast("Datos del comprobante completados automáticamente.", "success");
    } catch (err) {
      if (statusBox) {
        statusBox.className = "text-xs rounded-lg p-2.5 bg-rose-50 text-rose-800 border border-rose-200";
        statusBox.textContent = err.message || "No se pudo leer el comprobante.";
      }
      window.Utils.toast(err.message || "Error leyendo comprobante.", "error");
    } finally {
      this.isReadingTransferAI = false;
      if (btn) btn.disabled = false;
    }
  },

  togglePaymentFields() {
    const medio = document.getElementById("pay-medio")?.value;
    document.getElementById("pay-fields-efectivo")?.classList.toggle("hidden", medio !== "efectivo");
    document.getElementById("pay-fields-transferencia")?.classList.toggle("hidden", medio !== "transferencia");
    document.getElementById("pay-fields-cheque")?.classList.toggle("hidden", medio !== "cheque");
    document.getElementById("pay-generic-file-box")?.classList.toggle("hidden", medio === "transferencia");
  },

  fillFullBalance() {
    const sel = document.querySelector("#form-payment select[name='cliente_id']");
    const client = (window.AppState.clientes || []).find((c) => String(c.id) === String(sel?.value));
    if (!client) {
      window.Utils.toast("Primero seleccioná un cliente.", "warning");
      return;
    }
    const sKey = document.getElementById("pay-sucursal")?.value || "";
    let saldo = Number(client.saldo_actual || 0);
    if (sKey) {
      const bBal = this.getClientBranchBalance(client.id, sKey);
      if (bBal > 0) {
        saldo = bBal;
      } else {
        window.Utils.toast("Esta sucursal no tiene saldo pendiente.", "info");
        return;
      }
    }
    if (saldo <= 0) {
      window.Utils.toast("Este cliente no tiene saldo pendiente.", "info");
      return;
    }
    const input = document.getElementById("pay-monto");
    if (input) input.value = saldo.toFixed(2);
  },

  openAdjustmentModal(preselectedClientId = null, preselectedBranchKey = "") {
    const clientes = (window.AppState.clientes || []).filter((c) => c.activo);
    const today = window.Utils.todayISO();

    window.App.openModal(
      "Nota de Crédito, Devolución o Ajuste Manual",
      `
        <form id="form-adjustment" class="space-y-4">
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Cliente Mayorista *</label>
              <select name="cliente_id" id="adj-cliente" required onchange="MovementsView.populateBranchSelect(document.getElementById('adj-sucursal'), this.value, '', '-- Sin sucursal específica --')" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white">
                <option value="">-- Seleccionar cliente --</option>
                ${clientes.map((c) => `<option value="${c.id}" ${String(preselectedClientId) === String(c.id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
              </select>
            </div>
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Sucursal del Cliente (opcional)</label>
              <select name="sucursal_key" id="adj-sucursal" class="w-full px-3 py-2 text-sm border border-blue-200 bg-blue-50/30 rounded-xl font-semibold text-slate-800">
                <option value="">-- Sin sucursal específica --</option>
              </select>
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Tipo de Movimiento *</label>
              <select name="tipo" required class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white font-semibold">
                <option value="nota_credito">Nota de Crédito (resta deuda)</option>
                <option value="devolucion">Devolución de Mercadería (resta deuda)</option>
                <option value="ajuste_credito">Ajuste a Favor / Bonificación (resta deuda)</option>
                <option value="ajuste_debito">Ajuste Débito / Interés / Recargo (suma deuda)</option>
              </select>
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha *</label>
              <input type="date" name="fecha" required value="${today}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Monto *</label>
              <input type="number" step="0.01" min="0.01" name="monto" required placeholder="0.00" class="w-full px-3 py-2.5 text-base font-bold border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">N° Comprobante (opcional)</label>
              <input type="text" name="numero_comprobante" placeholder="Ej: NC-00012" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Motivo / Detalle *</label>
              <textarea name="descripcion" required rows="2" placeholder="Ej: Devolución 3 cajas mercadería vencida / Bonificación por volumen..." class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl"></textarea>
            </div>
          </div>
          <div class="flex justify-end gap-2 pt-2">
            <button type="button" onclick="App.closeModal()" class="px-4 py-2 text-sm font-semibold rounded-xl bg-slate-100 text-slate-700">Cancelar</button>
            <button type="submit" class="px-5 py-2 text-sm font-semibold rounded-xl bg-blue-600 hover:bg-blue-700 text-white">Guardar Movimiento</button>
          </div>
        </form>
      `
    );

    this.populateBranchSelect(document.getElementById("adj-sucursal"), preselectedClientId || "", preselectedBranchKey || "", "-- Sin sucursal específica --");

    document.getElementById("form-adjustment").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      try {
        const adjSucSel = document.getElementById("adj-sucursal");
        const sKey = adjSucSel?.value || "";
        const sName = sKey ? (adjSucSel.options?.[adjSucSel.selectedIndex]?.dataset?.name || sKey) : "";
        const savedAdj = await window.Api.createMovimientoYCheque({
          cliente_id: Number(fd.get("cliente_id")),
          tipo: String(fd.get("tipo")),
          fecha: String(fd.get("fecha")),
          monto: Number(fd.get("monto")),
          numero_comprobante: String(fd.get("numero_comprobante") || "").trim() || null,
          descripcion: String(fd.get("descripcion") || "").trim(),
          ia_raw_json: sKey ? { _imputacion_sucursal: { sucursal_key: sKey, sucursal_nombre: sName } } : null,
        });
        if (savedAdj && savedAdj.id && sKey && window.Api.saveMovSucursalImputacion) {
          await window.Api.saveMovSucursalImputacion(savedAdj.id, { sucursal_key: sKey, sucursal_nombre: sName });
        }
        window.App.closeModal();
        await window.App.refreshData();
        window.Utils.toast("Movimiento registrado correctamente.", "success");
        window.App.renderCurrentView();
      } catch (err) {
        window.Utils.toast("Error al guardar ajuste: " + err.message, "error");
      }
    };
  },

  async approveTreasury(pendId) {
    const pend = (window.AppState.pendingTreasuryPayments || []).find((p) => p.id === pendId);
    if (!pend) return;
    try {
      await window.Api.approveTreasuryPayment(pend);
      if (window.SuiteAudit) window.SuiteAudit.log("Cuentas Corrientes", "APROBACIÓN", `Pago Tesorería (${pend.client_name})`, `Aprobado por $${pend.amount}`);
      await window.App.refreshData();
      window.Utils.toast("Pago aprobado y aplicado a la cuenta corriente.", "success");
      window.App.renderCurrentView();
    } catch (err) {
      window.Utils.toast("Error al aprobar pago: " + err.message, "error");
    }
  },

  async scanCheckImage(file) {
    if (!file || !window.SuiteAI) return;
    const st = document.getElementById("pay-check-ai-status");
    if (st) st.textContent = "Analizando y adjuntando imagen del cheque...";
    try {
      const compressed = await window.Utils.compressImage(file);
      this.paymentFileData = compressed;
      const d = await window.SuiteAI.scanCheck(file);
      if (d.numero_cheque && document.getElementById("chq-nro")) document.getElementById("chq-nro").value = d.numero_cheque;
      if (d.banco && document.getElementById("chq-banco")) document.getElementById("chq-banco").value = d.banco;
      if (Number(d.monto) > 0 && document.getElementById("pay-monto")) document.getElementById("pay-monto").value = Number(d.monto).toFixed(2);
      if (d.fecha_emision && document.getElementById("pay-fecha")) document.getElementById("pay-fecha").value = d.fecha_emision;
      if (d.fecha_cobro && document.getElementById("chq-cobro")) document.getElementById("chq-cobro").value = d.fecha_cobro;
      if (d.titular && document.getElementById("chq-titular")) document.getElementById("chq-titular").value = d.titular;
      if (d.cuit_librador && document.getElementById("chq-cuit")) document.getElementById("chq-cuit").value = d.cuit_librador;
      if (d.tipo_cheque && document.getElementById("chq-tipo")) document.getElementById("chq-tipo").value = d.tipo_cheque;
      if (st) st.innerHTML = `<span class="text-emerald-700 font-semibold">Cheque leído y archivo adjuntado (${window.Utils.escapeHtml(compressed.filename)}).</span> Verifique los datos antes de guardar.`;
      window.Utils.toast("Datos del cheque completados e imagen adjuntada.", "success");
    } catch (err) {
      if (st) st.textContent = err.message;
      window.Utils.toast(err.message, "error");
    }
  },

  async rejectTreasury(pendId) {
    const ok = window.SuiteDialog
      ? await window.SuiteDialog.confirm("¿Rechazar este pago pendiente? No afectará el saldo del cliente.", { title: "Rechazar pago", type: "danger" })
      : confirm("¿Rechazar este pago pendiente? No afectará el saldo del cliente.");
    if (!ok) return;
    try {
      await window.Api.rejectTreasuryPayment(pendId, "Rechazado desde Cuentas Corrientes");
      await window.App.refreshData();
      window.Utils.toast("Pago pendiente rechazado.", "info");
      window.App.renderCurrentView();
    } catch (err) {
      window.Utils.toast("Error al rechazar pago: " + err.message, "error");
    }
  },

  async openEditMovementModal(movId) {
    const mov = (window.AppState.movimientos || []).find((m) => Number(m.id) === Number(movId));
    if (!mov) return;
    const clientes = (window.AppState.clientes || []).filter((c) => c.activo !== false);
    let items = [];
    if (mov.tipo === "tique") {
      try { items = await window.Api.getTiqueItemsByMovimiento(mov.id); } catch {}
    }
    const branches = window.AppState.branches || [];
    const sectors = (window.AppState.sectors && window.AppState.sectors.length) ? window.AppState.sectors : ["Carne", "Fiambre", "Verduras", "Panadería", "Almacén"];
    const curImp = mov.tipo === "tique" ? (this.getTiqueImp(mov) || { sucursal_key: "", sucursal_nombre: "", sector: "Carne" }) : null;
    if (curImp && !curImp.sector && window.SuiteCtaCteSales) {
      curImp.sector = window.SuiteCtaCteSales.detectSectorFromProducts(items, sectors);
    }

    window.App.openModal(
      `Editar ${window.Utils.tipoLabel(mov.tipo)} #${mov.id}`,
      `
        <form id="form-edit-mov" class="space-y-4">
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Cliente</label>
              <select name="cliente_id" required class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
                ${clientes.map((c) => `<option value="${c.id}" ${Number(c.id) === Number(mov.cliente_id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
              </select>
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha</label>
              <input type="date" name="fecha" required value="${mov.fecha || ""}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Monto Total ($)</label>
              <input type="number" step="0.01" min="0.01" name="monto" required value="${mov.monto}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl font-bold">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">N° Comprobante</label>
              <input type="text" name="numero_comprobante" value="${window.Utils.escapeHtml(mov.numero_comprobante || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            ${mov.tipo === "tique" ? `
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Sucursal de Venta / Cliente</label>
                <select name="tique_sucursal" id="edit-tique-suc" class="w-full px-3 py-2 text-sm border border-blue-300 bg-blue-50/40 font-semibold rounded-xl"></select>
              </div>
              <div class="sm:col-span-2">
                <label class="block text-xs font-semibold text-slate-700 mb-1">Sector (imputación en Ventas)</label>
                <select name="tique_sector" id="edit-tique-sec" class="w-full px-3 py-2 text-sm border border-slate-300 bg-white font-semibold rounded-xl">
                  ${sectors.map((s) => `<option value="${window.Utils.escapeHtml(s)}" ${s === (curImp.sector || "Carne") ? "selected" : ""}>${window.Utils.escapeHtml(s)}</option>`).join("")}
                </select>
              </div>
            ` : `
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Sucursal del Cliente (imputación)</label>
                <select name="mov_sucursal" id="edit-mov-suc" class="w-full px-3 py-2 text-sm border border-blue-200 bg-blue-50/30 font-semibold rounded-xl"></select>
              </div>
            `}
            ${mov.tipo === "pago" ? `
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Medio de Pago</label>
                <select name="medio_pago" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
                  <option value="efectivo" ${mov.medio_pago === "efectivo" ? "selected" : ""}>Efectivo</option>
                  <option value="transferencia" ${mov.medio_pago === "transferencia" ? "selected" : ""}>Transferencia</option>
                  <option value="cheque" ${mov.medio_pago === "cheque" ? "selected" : ""}>Cheque</option>
                  <option value="otro" ${mov.medio_pago === "otro" ? "selected" : ""}>Otro</option>
                </select>
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Banco</label>
                <input type="text" name="banco" value="${window.Utils.escapeHtml(mov.banco || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
              </div>
              <div>
                <label class="block text-xs font-semibold text-slate-700 mb-1">Referencia</label>
                <input type="text" name="referencia_pago" value="${window.Utils.escapeHtml(mov.referencia_pago || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
              </div>
            ` : ""}
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Detalle / Observaciones</label>
              <textarea name="descripcion" rows="2" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">${window.Utils.escapeHtml(mov.descripcion || "")}</textarea>
            </div>
          </div>

          ${items.length > 0 ? `
            <div class="border-t border-slate-200 pt-3 space-y-2">
              <div class="text-xs font-bold uppercase text-slate-500">Artículos del Comprobante</div>
              <div class="space-y-2 max-h-56 overflow-y-auto pr-1">
                ${items.map((it, i) => `
                  <div class="grid grid-cols-12 gap-2 items-center bg-slate-50 p-2 rounded-lg border border-slate-200">
                    <input type="hidden" name="item_id_${i}" value="${it.id}">
                    <input type="text" name="item_prod_${i}" value="${window.Utils.escapeHtml(it.producto)}" class="col-span-5 px-2 py-1 text-xs border border-slate-300 rounded bg-white" required>
                    <input type="number" step="0.001" name="item_cant_${i}" value="${it.cantidad}" class="col-span-2 px-2 py-1 text-xs border border-slate-300 rounded bg-white text-right" required>
                    <input type="text" name="item_uni_${i}" value="${window.Utils.escapeHtml(it.unidad || "u")}" class="col-span-2 px-2 py-1 text-xs border border-slate-300 rounded bg-white text-center">
                    <input type="number" step="0.01" name="item_pu_${i}" value="${it.precio_unitario}" class="col-span-3 px-2 py-1 text-xs border border-slate-300 rounded bg-white text-right font-semibold" required>
                  </div>
                `).join("")}
              </div>
              <p class="text-[11px] text-slate-500">Al editar artículos, el monto total del comprobante se recalculará automáticamente si la suma cambia.</p>
            </div>
          ` : ""}

          <div class="flex justify-end gap-2 pt-2">
            <button type="button" onclick="App.closeModal()" class="px-4 py-2 text-sm font-semibold rounded-xl bg-slate-100 text-slate-700">Cancelar</button>
            <button type="submit" class="px-5 py-2 text-sm font-semibold rounded-xl bg-blue-600 hover:bg-blue-700 text-white">Guardar Cambios</button>
          </div>
        </form>
      `
    );

    const curMovBr = this.getMovBranch(mov);
    if (mov.tipo === "tique") {
      this.populateBranchSelect(document.getElementById("edit-tique-suc"), mov.cliente_id, curImp.sucursal_key || curMovBr.sucursal_key || "", "-- Sin sucursal asignada --");
    } else {
      this.populateBranchSelect(document.getElementById("edit-mov-suc"), mov.cliente_id, curMovBr.sucursal_key || "", "-- Sin sucursal específica --");
    }

    document.getElementById("form-edit-mov").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      try {
        let newMonto = Number(fd.get("monto"));
        if (items.length > 0) {
          let sumItems = 0;
          for (let i = 0; i < items.length; i++) {
            const itemId = Number(fd.get(`item_id_${i}`));
            const prod = String(fd.get(`item_prod_${i}`) || "").trim();
            const cant = Number(fd.get(`item_cant_${i}`) || 0);
            const uni = String(fd.get(`item_uni_${i}`) || "u").trim();
            const pu = Number(fd.get(`item_pu_${i}`) || 0);
            const sub = Number((cant * pu).toFixed(2));
            sumItems += sub;
            await window.Api.updateTiqueItem(itemId, {
              producto: prod,
              producto_normalizado: prod.toLowerCase(),
              cantidad: cant,
              unidad: uni,
              precio_unitario: pu,
              subtotal: sub,
            });
          }
          if (sumItems > 0 && Math.abs(sumItems - Number(mov.monto)) > 0.01 && Math.abs(newMonto - Number(mov.monto)) < 0.01) {
            newMonto = Number(sumItems.toFixed(2));
          }
        }
        const patch = {
          cliente_id: Number(fd.get("cliente_id")),
          fecha: String(fd.get("fecha")),
          monto: newMonto,
          numero_comprobante: String(fd.get("numero_comprobante") || "").trim() || null,
          descripcion: String(fd.get("descripcion") || "").trim() || null,
        };
        if (mov.tipo === "pago") {
          patch.medio_pago = String(fd.get("medio_pago") || "efectivo");
          patch.banco = String(fd.get("banco") || "").trim() || null;
          patch.referencia_pago = String(fd.get("referencia_pago") || "").trim() || null;
        }
        if (mov.tipo === "tique") {
          const sucSel = document.getElementById("edit-tique-suc");
          const sKey = sucSel?.value || "";
          const sName = sucSel?.options?.[sucSel.selectedIndex]?.dataset?.name || "";
          const sSec = document.getElementById("edit-tique-sec")?.value || "Carne";
          const nextRaw = (mov.ia_raw_json && typeof mov.ia_raw_json === "object") ? { ...mov.ia_raw_json } : {};
          nextRaw._imputacion_ventas = { sucursal_key: sKey, sucursal_nombre: sName, sector: sSec };
          if (sKey) nextRaw._imputacion_sucursal = { sucursal_key: sKey, sucursal_nombre: sName };
          else delete nextRaw._imputacion_sucursal;
          patch.ia_raw_json = nextRaw;
          if (window.Api.saveMovSucursalImputacion) {
            await window.Api.saveMovSucursalImputacion(mov.id, { sucursal_key: sKey, sucursal_nombre: sName });
          }
          if (window.SuiteCtaCteSales) {
            const cli = (window.AppState.clientes || []).find((c) => Number(c.id) === Number(patch.cliente_id));
            await window.SuiteCtaCteSales.saveImputacion(mov.id, {
              cliente_id: patch.cliente_id,
              cliente_nombre: cli?.nombre || "Cliente",
              fecha: patch.fecha,
              monto: patch.monto,
              numero_comprobante: patch.numero_comprobante || "",
              sucursal_key: sKey,
              sucursal_nombre: sName,
              sector: sSec,
              anulado: false,
            });
          }
        } else {
          const sucSel = document.getElementById("edit-mov-suc");
          const sKey = sucSel?.value || "";
          const sName = sKey ? (sucSel.options?.[sucSel.selectedIndex]?.dataset?.name || sKey) : "";
          const nextRaw = (mov.ia_raw_json && typeof mov.ia_raw_json === "object") ? { ...mov.ia_raw_json } : {};
          if (sKey) nextRaw._imputacion_sucursal = { sucursal_key: sKey, sucursal_nombre: sName };
          else delete nextRaw._imputacion_sucursal;
          patch.ia_raw_json = Object.keys(nextRaw).length ? nextRaw : null;
          if (window.Api.saveMovSucursalImputacion) {
            await window.Api.saveMovSucursalImputacion(mov.id, { sucursal_key: sKey, sucursal_nombre: sName });
          }
        }
        await window.Api.updateMovimiento(mov.id, patch);
        window.App.closeModal();
        await window.App.refreshData();
        window.Utils.toast("Movimiento actualizado correctamente.", "success");
        window.App.renderCurrentView();
      } catch (err) {
        window.Utils.toast("Error al actualizar: " + err.message, "error");
      }
    };
  },
};
