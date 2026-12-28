// Vista de Clientes Mayoristas y Ficha Individual de Cuenta Corriente

window.ClientsView = {
  filterMode: "todos",
  searchQuery: "",
  selectedClientId: null,
  detailTab: "movimientos", // movimientos | productos
  detailBranchFilter: "TODAS",
  detailDateFrom: "",
  detailDateTo: "",

  onSearchInput(val) {
    this.searchQuery = val;
    this.renderCardsOnly();
  },

  setFilter(mode) {
    this.filterMode = mode;
    document.querySelectorAll("[data-client-filter]").forEach((btn) => {
      const active = btn.getAttribute("data-client-filter") === mode;
      btn.className = "px-3 py-1.5 text-xs font-semibold rounded-xl transition " +
        (active ? "bg-blue-600 text-white" : "bg-slate-100 text-slate-700 hover:bg-slate-200");
    });
    this.renderCardsOnly();
  },

  getFilteredClients() {
    const clientes = (window.AppState.clientes || []).filter((c) => c.activo !== false);
    return clientes.filter((c) => {
      if (this.filterMode === "excedidos" && !c.excede_limite && !c.en_mora) return false;
      if (this.filterMode === "limite" && !c.excede_limite) return false;
      if (this.filterMode === "mora" && !c.en_mora) return false;
      if (this.filterMode === "deudores" && Number(c.saldo_actual) <= 0) return false;
      if (this.searchQuery) {
        const q = window.Utils.normalizeProduct(this.searchQuery);
        const hay = window.Utils.normalizeProduct(`${c.nombre} ${c.razon_social || ""} ${c.cuit_dni || ""} ${c.telefono || ""}`);
        if (!hay.includes(q)) return false;
      }
      return true;
    });
  },

  renderCardsHtml(filtered, sym) {
    if (filtered.length === 0) {
      return `
        <div class="bg-white rounded-xl p-10 border border-slate-200 text-center text-slate-500">
          <p class="font-semibold text-slate-700">No hay clientes para mostrar</p>
          <p class="text-xs mt-1">${this.searchQuery ? "No se encontraron coincidencias para la búsqueda." : "Agregue su primer cliente para comenzar a registrar comprobantes y pagos."}</p>
        </div>
      `;
    }
    return `
      <div class="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-4">
        ${filtered.map((c) => {
          const saldo = Number(c.saldo_actual) || 0;
          const limite = Number(c.limite_credito) || 0;
          const pct = limite > 0 ? Math.min(100, Math.max(0, Math.round((saldo / limite) * 100))) : 0;
          const barColor = c.excede_limite ? "bg-rose-500" : pct >= 80 ? "bg-amber-500" : "bg-blue-500";
          return `
            <div class="bg-white rounded-2xl border ${c.excede_limite ? "border-rose-300 ring-1 ring-rose-200" : c.en_mora ? "border-amber-300" : "border-slate-200"} shadow-sm p-5 flex flex-col justify-between gap-4 hover:shadow-md transition">
              <div>
                <div class="flex items-start justify-between gap-2">
                  <div>
                    <h3 class="font-bold text-slate-900 text-base leading-tight">${window.Utils.escapeHtml(c.nombre)}</h3>
                    ${c.cuit_dni ? `<div class="text-xs text-slate-500 mt-0.5">CUIT/DNI: ${window.Utils.escapeHtml(c.cuit_dni)}</div>` : ""}
                  </div>
                  <div class="flex flex-col items-end gap-1">
                    ${c.excede_limite ? `<span class="px-2 py-0.5 text-[11px] font-bold rounded-full bg-rose-100 text-rose-800">EXCEDE LÍMITE</span>` : ""}
                    ${c.en_mora ? `<span class="px-2 py-0.5 text-[11px] font-bold rounded-full bg-amber-100 text-amber-800">MORA ${c.dias_sin_pagar}d</span>` : ""}
                    ${!c.excede_limite && !c.en_mora && saldo > 0 ? `<span class="px-2 py-0.5 text-[11px] font-semibold rounded-full bg-blue-50 text-blue-700">Al día</span>` : ""}
                    ${saldo <= 0 ? `<span class="px-2 py-0.5 text-[11px] font-semibold rounded-full bg-emerald-100 text-emerald-800">${saldo < 0 ? "A favor" : "Sin deuda"}</span>` : ""}
                  </div>
                </div>

                <div class="mt-4">
                  <div class="text-xs text-slate-500">${saldo < 0 ? "Saldo a Favor del Cliente" : "Saldo Actual"}</div>
                  <div class="text-2xl font-bold ${saldo > 0 ? (c.excede_limite ? "text-rose-600" : "text-slate-900") : "text-emerald-600"}">
                    ${saldo < 0 ? `${window.Utils.formatMoney(Math.abs(saldo), sym)} <span class="text-xs font-extrabold uppercase align-middle">a favor</span>` : window.Utils.formatMoney(saldo, sym)}
                  </div>
                  ${limite > 0 ? `
                    <div class="mt-2">
                      <div class="flex justify-between text-[11px] text-slate-500 mb-1">
                        <span>Uso del límite (${pct}%)</span>
                        <span>Límite: ${window.Utils.formatMoney(limite, sym)}</span>
                      </div>
                      <div class="w-full h-2 bg-slate-100 rounded-full overflow-hidden">
                        <div class="h-2 ${barColor} rounded-full" style="width:${pct}%"></div>
                      </div>
                    </div>
                  ` : `<div class="text-[11px] text-slate-400 mt-1">Sin límite configurado</div>`}
                </div>

                <div class="mt-3 pt-3 border-t border-slate-100 flex justify-between text-xs text-slate-500">
                  <span>Últ. compra: ${window.Utils.formatDate(c.ultima_compra_fecha)}</span>
                  <span>Últ. pago: ${window.Utils.formatDate(c.ultimo_pago_fecha)}</span>
                </div>
              </div>

              <div class="flex flex-wrap gap-2">
                <button onclick="ClientsView.openDetail(${c.id})" class="flex-1 py-2 text-xs font-semibold rounded-xl bg-slate-900 hover:bg-slate-800 text-white">Ver Cuenta</button>
                <button onclick="App.openQuickPayment(${c.id})" class="px-3 py-2 text-xs font-semibold rounded-xl bg-blue-600 hover:bg-blue-700 text-white">Pago</button>
                <button onclick="App.sendWhatsAppReminder(${c.id})" class="px-2.5 py-2 text-xs font-semibold rounded-xl border border-slate-200 bg-white hover:bg-slate-100 text-slate-700" title="Enviar saldo por WhatsApp">WhatsApp</button>
                <button onclick="ClientsView.openClientModal(${c.id})" class="px-2.5 py-2 text-xs font-semibold rounded-xl bg-slate-100 hover:bg-slate-200 text-slate-700" title="Editar cliente">Editar</button>
              </div>
            </div>
          `;
        }).join("")}
      </div>
    `;
  },

  renderCardsOnly() {
    const slot = document.getElementById("clients-cards-slot");
    if (!slot) return;
    const sym = window.AppState.config?.simbolo_moneda || "$";
    slot.innerHTML = this.renderCardsHtml(this.getFilteredClients(), sym);
  },

  render(opts = {}) {
    if (opts.filter) this.filterMode = opts.filter;
    const container = document.getElementById("view-clients");
    if (this.selectedClientId) {
      this.renderClientDetail(container, this.selectedClientId);
      return;
    }

    const sym = window.AppState.config?.simbolo_moneda || "$";
    const filtered = this.getFilteredClients();

    if (document.getElementById("clients-search-input") && document.getElementById("clients-cards-slot")) {
      const inp = document.getElementById("clients-search-input");
      if (document.activeElement !== inp) inp.value = this.searchQuery;
      document.querySelectorAll("[data-client-filter]").forEach((btn) => {
        const active = btn.getAttribute("data-client-filter") === this.filterMode;
        btn.className = "px-3 py-1.5 text-xs font-semibold rounded-xl transition " +
          (active ? "bg-blue-600 text-white" : "bg-slate-100 text-slate-700 hover:bg-slate-200");
      });
      this.renderCardsOnly();
      return;
    }

    container.innerHTML = `
      <div class="space-y-5">
        <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 pb-4 border-b border-slate-200">
          <div>
            <h1 class="text-xl font-bold text-slate-900">Clientes y Cuentas Corrientes</h1>
            <p class="text-xs text-slate-500 mt-0.5">Control de saldos, límites de crédito, antigüedad de deuda y detalle por cliente</p>
          </div>
          <button onclick="ClientsView.openClientModal()" class="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-xs font-semibold shadow-sm">
            + Nuevo Cliente
          </button>
        </div>

        <!-- Buscador y filtros -->
        <div class="bg-white rounded-xl p-4 border border-slate-200 shadow-sm flex flex-col md:flex-row gap-3 md:items-center justify-between">
          <input type="text" id="clients-search-input" value="${window.Utils.escapeHtml(this.searchQuery)}" oninput="ClientsView.onSearchInput(this.value)" placeholder="Buscar por nombre, razón social, CUIT o teléfono..." class="flex-1 px-3.5 py-2 text-sm border border-slate-300 rounded-xl focus:ring-2 focus:ring-blue-500 outline-none">
          <div class="flex flex-wrap gap-1.5">
            ${[
              ["todos", "Todos"],
              ["excedidos", "Con alertas"],
              ["limite", "Excede límite"],
              ["mora", "En mora"],
              ["deudores", "Con saldo"],
            ].map(([k, label]) => `
              <button data-client-filter="${k}" onclick="ClientsView.setFilter('${k}')" class="px-3 py-1.5 text-xs font-semibold rounded-xl transition ${this.filterMode === k ? "bg-blue-600 text-white" : "bg-slate-100 text-slate-700 hover:bg-slate-200"}">${label}</button>
            `).join("")}
          </div>
        </div>

        <!-- Lista de clientes -->
        <div id="clients-cards-slot">${this.renderCardsHtml(filtered, sym)}</div>
      </div>
    `;
  },

  openDetail(clientId) {
    this.selectedClientId = clientId;
    this.detailTab = "movimientos";
    this.detailBranchFilter = "TODAS";
    this.render();
  },

  closeDetail() {
    this.selectedClientId = null;
    this.render();
  },

  renderClientDetail(container, clientId) {
    const client = (window.AppState.clientes || []).find((c) => c.id === clientId);
    if (!client) {
      this.selectedClientId = null;
      this.render();
      return;
    }

    const sym = window.AppState.config?.simbolo_moneda || "$";
    const allClientMovs = (window.AppState.movimientos || [])
      .filter((m) => m.cliente_id === clientId && !m.anulado)
      .sort((a, b) => (a.fecha === b.fecha ? a.id - b.id : a.fecha.localeCompare(b.fecha)));

    const getBr = (m) => (window.MovementsView && window.MovementsView.getMovBranch) ? window.MovementsView.getMovBranch(m) : { sucursal_key: "", sucursal_nombre: "" };

    // Resumen de cuentas corrientes por sucursal del cliente
    const ownBranches = ((window.AppState.clientBranchesMap || {})[String(clientId)] || []).filter((b) => b && b.key);
    const branchSummaryMap = new Map();
    ownBranches.forEach((b) => {
      branchSummaryMap.set(String(b.key), { key: String(b.key), nombre: b.nombre || b.key, direccion: b.direccion || "", compras: 0, pagos: 0, saldo: 0, count: 0, isOwn: true });
    });
    let hasUnassigned = false;
    allClientMovs.forEach((m) => {
      const br = getBr(m);
      const isDeb = window.Utils.isDebit(m.tipo);
      const amt = Number(m.monto || 0);
      const k = br.sucursal_key || "__SIN_SUCURSAL__";
      if (!br.sucursal_key) hasUnassigned = true;
      if (!branchSummaryMap.has(k)) {
        branchSummaryMap.set(k, {
          key: k,
          nombre: br.sucursal_key ? (br.sucursal_nombre || br.sucursal_key) : "General / Sin sucursal",
          direccion: "",
          compras: 0,
          pagos: 0,
          saldo: 0,
          count: 0,
          isOwn: false,
        });
      }
      const st = branchSummaryMap.get(k);
      if (isDeb) st.compras += amt;
      else st.pagos += amt;
      st.saldo = Number((st.saldo + (isDeb ? amt : -amt)).toFixed(2));
      st.count += 1;
    });
    if (!hasUnassigned && branchSummaryMap.has("__SIN_SUCURSAL__")) branchSummaryMap.delete("__SIN_SUCURSAL__");
    const branchSummaries = Array.from(branchSummaryMap.values());
    if (this.detailBranchFilter !== "TODAS" && !branchSummaryMap.has(this.detailBranchFilter)) {
      this.detailBranchFilter = "TODAS";
    }

    const movsForBalance = this.detailBranchFilter === "TODAS"
      ? allClientMovs
      : allClientMovs.filter((m) => {
          const br = getBr(m);
          return this.detailBranchFilter === "__SIN_SUCURSAL__" ? !br.sucursal_key : br.sucursal_key === this.detailBranchFilter;
        });

    // Calcular saldo acumulado cronológico real (total o de la sucursal filtrada)
    let running = 0;
    const withBalance = movsForBalance.map((m) => {
      const delta = window.Utils.isDebit(m.tipo) ? Number(m.monto) : -Number(m.monto);
      running = Number((running + delta).toFixed(2));
      return { ...m, saldo_acumulado: running };
    });

    const filteredMovs = withBalance
      .filter((m) => {
        if (this.detailDateFrom && m.fecha < this.detailDateFrom) return false;
        if (this.detailDateTo && m.fecha > this.detailDateTo) return false;
        return true;
      })
      .reverse();

    // Ranking de productos del cliente
    const clientItems = (window.AppState.tiqueItems || []).filter((it) => it.cliente_id === clientId);
    const prodMap = new Map();
    clientItems.forEach((it) => {
      const k = it.producto_normalizado || window.Utils.normalizeProduct(it.producto);
      if (!prodMap.has(k)) {
        prodMap.set(k, { producto: it.producto, unidad: it.unidad || "u", cantidad: 0, monto: 0, movs: new Set(), ultimoPrecio: 0, ultimaFecha: "" });
      }
      const acc = prodMap.get(k);
      acc.cantidad += Number(it.cantidad || 0);
      acc.monto += Number(it.subtotal || 0);
      acc.movs.add(it.movimiento_id);
      const f = it.movimientos?.fecha || "";
      if (f >= acc.ultimaFecha) {
        acc.ultimaFecha = f;
        acc.ultimoPrecio = Number(it.precio_unitario || 0);
      }
    });
    const topProducts = Array.from(prodMap.values()).sort((a, b) => b.monto - a.monto);

    container.innerHTML = `
      <div class="space-y-5">
        <div class="flex flex-col md:flex-row md:items-center justify-between gap-3">
          <div class="flex items-center gap-3">
            <button onclick="ClientsView.closeDetail()" class="px-3 py-2 rounded-xl bg-white border border-slate-300 hover:bg-slate-50 text-sm font-semibold text-slate-700">← Volver</button>
            <div>
              <h1 class="text-2xl font-bold text-slate-900 flex items-center gap-2 flex-wrap">
                ${window.Utils.escapeHtml(client.nombre)}
                ${client.excede_limite ? `<span class="px-2.5 py-0.5 text-xs font-bold rounded-full bg-rose-100 text-rose-800">EXCEDE LÍMITE</span>` : ""}
                ${client.en_mora ? `<span class="px-2.5 py-0.5 text-xs font-bold rounded-full bg-amber-100 text-amber-800">MORA ${client.dias_sin_pagar} DÍAS</span>` : ""}
              </h1>
              <p class="text-xs text-slate-500">
                ${client.razon_social ? window.Utils.escapeHtml(client.razon_social) + " · " : ""}
                ${client.cuit_dni ? "CUIT/DNI: " + window.Utils.escapeHtml(client.cuit_dni) + " · " : ""}
                ${client.telefono ? "Tel: " + window.Utils.escapeHtml(client.telefono) : ""}
              </p>
            </div>
          </div>
          <div class="flex flex-wrap gap-2">
            <button onclick="ClientsView.openClientBranchesModal(${client.id})" class="px-3.5 py-2 border border-blue-300 bg-blue-50 hover:bg-blue-100 text-blue-800 rounded-xl text-xs font-semibold">+ Sucursales del Cliente</button>
            <button onclick="App.navigate('scanner', { clientId: ${client.id} })" class="px-3.5 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-xs font-semibold">+ Comprobante</button>
            <button onclick="App.openQuickPayment(${client.id}, '${this.detailBranchFilter !== "TODAS" && this.detailBranchFilter !== "__SIN_SUCURSAL__" ? window.Utils.escapeHtml(this.detailBranchFilter) : ""}')" class="px-3.5 py-2 bg-slate-900 hover:bg-slate-800 text-white rounded-xl text-xs font-semibold">Registrar Pago</button>
            <button onclick="MovementsView.openAdjustmentModal(${client.id})" class="px-3.5 py-2 border border-slate-300 bg-white hover:bg-slate-100 text-slate-700 rounded-xl text-xs font-semibold">Nota Créd. / Ajuste</button>
            <button onclick="App.sendWhatsAppReminder(${client.id})" class="px-3.5 py-2 border border-slate-300 bg-white hover:bg-slate-100 text-slate-700 rounded-xl text-xs font-semibold">WhatsApp</button>
            <button onclick="ReportsView.exportClientPDF(${client.id}, ClientsView.detailDateFrom, ClientsView.detailDateTo)" class="px-3.5 py-2 border border-slate-300 bg-white hover:bg-slate-100 text-slate-700 rounded-xl text-xs font-semibold">PDF</button>
            <button onclick="ReportsView.exportExcel(${client.id}, ClientsView.detailDateFrom, ClientsView.detailDateTo)" class="px-3.5 py-2 border border-slate-300 bg-white hover:bg-slate-100 text-slate-700 rounded-xl text-xs font-semibold">Excel</button>
          </div>
        </div>

        <!-- Tarjetas resumen del cliente -->
        <div class="grid grid-cols-2 lg:grid-cols-4 gap-4">
          <div class="bg-white rounded-2xl p-4 border ${client.excede_limite ? "border-rose-300 bg-rose-50/40" : Number(client.saldo_actual) < 0 ? "border-emerald-300 bg-emerald-50/40" : "border-slate-200"} shadow-sm">
            <div class="text-xs text-slate-500 font-semibold">${Number(client.saldo_actual) < 0 ? "Saldo a Favor" : "Saldo Actual"}</div>
            <div class="text-xl font-bold mt-1 ${Number(client.saldo_actual) > 0 ? (client.excede_limite ? "text-rose-600" : "text-slate-900") : "text-emerald-600"}">
              ${Number(client.saldo_actual) < 0 ? `${window.Utils.formatMoney(Math.abs(Number(client.saldo_actual)), sym)} <span class="text-xs font-extrabold">A FAVOR</span>` : window.Utils.formatMoney(client.saldo_actual, sym)}
            </div>
          </div>
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs text-slate-500 font-semibold">Límite de Crédito</div>
            <div class="text-xl font-bold mt-1 text-slate-800">${Number(client.limite_credito) > 0 ? window.Utils.formatMoney(client.limite_credito, sym) : "Sin límite"}</div>
          </div>
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs text-slate-500 font-semibold">Total Comprado (${client.cantidad_tiques} tiques)</div>
            <div class="text-xl font-bold mt-1 text-blue-700">${window.Utils.formatMoney(client.total_facturado, sym)}</div>
          </div>
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs text-slate-500 font-semibold">Total Pagado</div>
            <div class="text-xl font-bold mt-1 text-emerald-700">${window.Utils.formatMoney(client.total_pagado, sym)}</div>
          </div>
        </div>

        <!-- Cuenta Corriente por Sucursal -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-4 space-y-3">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div>
              <h2 class="text-sm font-bold text-slate-900">Cuenta Corriente por Sucursal</h2>
              <p class="text-[11px] text-slate-500">Hacé clic en una sucursal para ver sus movimientos y saldo por separado.</p>
            </div>
            <button onclick="ClientsView.openClientBranchesModal(${client.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg border border-slate-200 bg-slate-50 hover:bg-slate-100 text-slate-700">Administrar sucursales</button>
          </div>
          <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3">
            <button type="button" onclick="ClientsView.detailBranchFilter='TODAS'; ClientsView.render()" class="text-left rounded-xl border p-3 transition cursor-pointer ${this.detailBranchFilter === "TODAS" ? "border-blue-600 bg-blue-50/70 ring-1 ring-blue-300" : "border-slate-200 bg-slate-50/50 hover:bg-slate-100"}">
              <div class="text-xs font-bold text-slate-900">Todas las sucursales</div>
              <div class="text-[11px] text-slate-500 mt-0.5">${allClientMovs.length} movimiento(s)</div>
              <div class="text-base font-bold mt-1.5 ${Number(client.saldo_actual) > 0 ? "text-rose-700" : "text-emerald-700"} tabular-nums">${window.Utils.formatMoney(client.saldo_actual, sym)}</div>
            </button>
            ${branchSummaries.map((bs) => {
              const active = this.detailBranchFilter === bs.key;
              return `
                <div onclick="ClientsView.detailBranchFilter='${window.Utils.escapeHtml(bs.key)}'; ClientsView.render()" class="rounded-xl border p-3 transition cursor-pointer flex flex-col justify-between gap-2 ${active ? "border-blue-600 bg-blue-50/70 ring-1 ring-blue-300" : "border-slate-200 bg-white hover:bg-slate-50"}">
                  <div>
                    <div class="flex items-start justify-between gap-1">
                      <div class="text-xs font-bold text-slate-900 leading-tight">${window.Utils.escapeHtml(bs.nombre)}</div>
                      ${bs.isOwn ? `<span class="px-1.5 py-0.5 rounded bg-indigo-50 text-indigo-700 text-[9px] font-bold shrink-0">Cliente</span>` : ""}
                    </div>
                    ${bs.direccion ? `<div class="text-[10.5px] text-slate-400 truncate">${window.Utils.escapeHtml(bs.direccion)}</div>` : ""}
                    <div class="text-[11px] text-slate-500 mt-1">${bs.count} mov. · Compra ${window.Utils.formatMoney(bs.compras, sym)}</div>
                  </div>
                  <div class="flex items-center justify-between gap-2 pt-1 border-t border-slate-100">
                    <span class="text-sm font-bold tabular-nums ${bs.saldo > 0 ? "text-rose-700" : "text-emerald-700"}">${bs.saldo < 0 ? `${window.Utils.formatMoney(Math.abs(bs.saldo), sym)} a favor` : window.Utils.formatMoney(bs.saldo, sym)}</span>
                    ${bs.key !== "__SIN_SUCURSAL__" ? `<button type="button" onclick="event.stopPropagation(); App.openQuickPayment(${client.id}, '${window.Utils.escapeHtml(bs.key)}')" class="px-2 py-1 rounded-md bg-slate-900 hover:bg-slate-800 text-white text-[10.5px] font-semibold">Pagar</button>` : ""}
                  </div>
                </div>`;
            }).join("")}
          </div>
        </div>

        <!-- Pestañas -->
        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm overflow-hidden">
          <div class="px-5 pt-4 border-b border-slate-200 flex flex-col sm:flex-row sm:items-center justify-between gap-3">
            <div class="flex gap-4">
              <button onclick="ClientsView.detailTab='movimientos'; ClientsView.render()" class="pb-3 text-sm font-bold border-b-2 transition ${this.detailTab === "movimientos" ? "border-blue-600 text-blue-600" : "border-transparent text-slate-500 hover:text-slate-800"}">
                Cuenta Corriente (${filteredMovs.length})
              </button>
              <button onclick="ClientsView.detailTab='productos'; ClientsView.render()" class="pb-3 text-sm font-bold border-b-2 transition ${this.detailTab === "productos" ? "border-blue-600 text-blue-600" : "border-transparent text-slate-500 hover:text-slate-800"}">
                Productos más llevados (${topProducts.length})
              </button>
            </div>
            ${this.detailTab === "movimientos" ? `
              <div class="flex items-center gap-2 pb-3 text-xs">
                <input type="date" value="${this.detailDateFrom}" onchange="ClientsView.detailDateFrom=this.value; ClientsView.render()" class="px-2.5 py-1.5 border border-slate-300 rounded-lg">
                <span>a</span>
                <input type="date" value="${this.detailDateTo}" onchange="ClientsView.detailDateTo=this.value; ClientsView.render()" class="px-2.5 py-1.5 border border-slate-300 rounded-lg">
                ${(this.detailDateFrom || this.detailDateTo) ? `<button onclick="ClientsView.detailDateFrom=''; ClientsView.detailDateTo=''; ClientsView.render()" class="text-blue-600 font-semibold">Limpiar</button>` : ""}
              </div>
            ` : ""}
          </div>

          ${this.detailTab === "movimientos" ? `
            <div class="overflow-x-auto">
              <table class="w-full text-sm">
                <thead class="bg-slate-50 text-xs uppercase text-slate-500 border-b border-slate-200">
                  <tr>
                    <th class="px-4 py-3 text-left">Fecha</th>
                    <th class="px-4 py-3 text-left">Tipo / Detalle</th>
                    <th class="px-4 py-3 text-left">Comprobante / Medio</th>
                    <th class="px-4 py-3 text-right">Debe (+)</th>
                    <th class="px-4 py-3 text-right">Haber (-)</th>
                    <th class="px-4 py-3 text-right">Saldo</th>
                    <th class="px-4 py-3 text-center">Acciones</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-slate-100">
                  ${filteredMovs.length === 0 ? `
                    <tr><td colspan="7" class="p-8 text-center text-slate-400">No hay movimientos en este período.</td></tr>
                  ` : filteredMovs.map((m) => {
                    const isDeb = window.Utils.isDebit(m.tipo);
                    return `
                      <tr class="hover:bg-slate-50">
                        <td class="px-4 py-3 whitespace-nowrap font-medium text-slate-700">${window.Utils.formatDate(m.fecha)}</td>
                        <td class="px-4 py-3">
                          <span class="inline-block px-2 py-0.5 text-xs font-semibold rounded-full ${window.Utils.tipoBadgeClass(m.tipo)}">${window.Utils.tipoLabel(m.tipo)}</span>
                          ${m.descripcion ? `<div class="text-xs text-slate-500 mt-0.5">${window.Utils.escapeHtml(m.descripcion)}</div>` : ""}
                        </td>
                        <td class="px-4 py-3 text-xs text-slate-600">
                          ${(() => {
                            const br = getBr(m);
                            if (m.tipo === "tique" && window.MovementsView?.getTiqueImp) {
                              const imp = window.MovementsView.getTiqueImp(m);
                              const lbl = (imp && imp.sucursal_nombre) ? imp.sucursal_nombre : br.sucursal_nombre;
                              return lbl
                                ? `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-bold bg-blue-50 text-blue-700 border border-blue-200">${window.Utils.escapeHtml(lbl)} · ${window.Utils.escapeHtml((imp && imp.sector) || "Carne")}</span></div>`
                                : `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-semibold bg-amber-50 text-amber-700 border border-amber-200">Sin sucursal</span></div>`;
                            }
                            if (br && br.sucursal_nombre) {
                              return `<div class="mb-0.5"><span class="inline-flex items-center px-2 py-0.5 rounded-md text-[11px] font-bold bg-indigo-50 text-indigo-700 border border-indigo-200">${window.Utils.escapeHtml(br.sucursal_nombre)}</span></div>`;
                            }
                            return "";
                          })()}
                          ${m.medio_pago ? `<div><b>${window.Utils.medioPagoLabel(m.medio_pago)}</b>${m.banco ? " · " + window.Utils.escapeHtml(m.banco) : ""}</div>` : ""}
                          ${m.numero_comprobante ? `<div>N°: ${window.Utils.escapeHtml(m.numero_comprobante)}</div>` : ""}
                          ${m.referencia_pago ? `<div class="text-slate-400">${window.Utils.escapeHtml(m.referencia_pago)}</div>` : ""}
                        </td>
                        <td class="px-4 py-3 text-right font-semibold text-rose-700 whitespace-nowrap">${isDeb ? window.Utils.formatMoney(m.monto, sym) : "-"}</td>
                        <td class="px-4 py-3 text-right font-semibold text-emerald-700 whitespace-nowrap">${!isDeb ? window.Utils.formatMoney(m.monto, sym) : "-"}</td>
                        <td class="px-4 py-3 text-right font-bold whitespace-nowrap ${m.saldo_acumulado < 0 ? "text-emerald-700" : "text-slate-900"}">
                          ${m.saldo_acumulado < 0 ? `${window.Utils.formatMoney(Math.abs(m.saldo_acumulado), sym)} <span class="text-[10px] font-bold uppercase text-emerald-600">(a favor)</span>` : window.Utils.formatMoney(m.saldo_acumulado, sym)}
                        </td>
                        <td class="px-4 py-3 text-center whitespace-nowrap">
                          <div class="flex items-center justify-center gap-1.5">
                            <button onclick="MovementsView.openEditMovementModal(${m.id})" class="px-2.5 py-1 text-xs rounded-lg bg-slate-100 text-slate-700 hover:bg-slate-200 font-semibold" title="Editar comprobante o sucursal">Editar</button>
                            ${m.tipo === "tique" ? `<button onclick="ClientsView.viewMovementDetail(${m.id})" class="px-2.5 py-1 text-xs rounded-lg bg-blue-50 text-blue-700 hover:bg-blue-100 font-semibold" title="Ver ítems y foto">Ver</button>` : ""}
                            ${m.comprobante_path && m.tipo !== "tique" ? `<button onclick="ClientsView.viewComprobante('${window.Utils.escapeHtml(m.comprobante_path)}')" class="px-2.5 py-1 text-xs rounded-lg bg-slate-100 text-slate-700 hover:bg-slate-200 font-semibold" title="Ver comprobante">Comprob.</button>` : ""}
                            <button onclick="ClientsView.anularMovimiento(${m.id})" class="px-2.5 py-1 text-xs rounded-lg bg-slate-100 text-slate-600 hover:bg-rose-100 hover:text-rose-700 font-semibold" title="Anular movimiento">Anular</button>
                          </div>
                        </td>
                      </tr>
                    `;
                  }).join("")}
                </tbody>
              </table>
            </div>
          ` : `
            <div class="p-5 overflow-x-auto">
              ${topProducts.length === 0 ? `
                <div class="text-center py-8 text-slate-400 text-sm">Este cliente todavía no tiene productos detallados en tiques.</div>
              ` : `
                <table class="w-full text-sm">
                  <thead class="text-xs uppercase text-slate-500 border-b border-slate-200">
                    <tr>
                      <th class="py-2 text-left">#</th>
                      <th class="py-2 text-left">Producto</th>
                      <th class="py-2 text-right">Cantidad Acumulada</th>
                      <th class="py-2 text-right">Veces Comprado</th>
                      <th class="py-2 text-right">Último Precio</th>
                      <th class="py-2 text-right">Última Compra</th>
                      <th class="py-2 text-right">Total Gastado</th>
                    </tr>
                  </thead>
                  <tbody class="divide-y divide-slate-100">
                    ${topProducts.map((p, idx) => `
                      <tr class="hover:bg-slate-50">
                        <td class="py-2.5 font-bold text-slate-400">${idx + 1}</td>
                        <td class="py-2.5 font-semibold text-slate-800">${window.Utils.escapeHtml(p.producto)}</td>
                        <td class="py-2.5 text-right">${window.Utils.formatNumber(p.cantidad, 3)} ${window.Utils.escapeHtml(p.unidad)}</td>
                        <td class="py-2.5 text-right">${p.movs.size}</td>
                        <td class="py-2.5 text-right">${window.Utils.formatMoney(p.ultimoPrecio, sym)}</td>
                        <td class="py-2.5 text-right text-slate-500">${window.Utils.formatDate(p.ultimaFecha)}</td>
                        <td class="py-2.5 text-right font-bold text-slate-900">${window.Utils.formatMoney(p.monto, sym)}</td>
                      </tr>
                    `).join("")}
                  </tbody>
                </table>
              `}
            </div>
          `}
        </div>
      </div>
    `;
  },

  async viewComprobante(path) {
    try {
      const url = await window.Api.getComprobanteSignedUrl(path);
      if (path.toLowerCase().endsWith(".pdf")) {
        window.open(url, "_blank");
      } else {
        window.App.openImageLightbox(url, "Comprobante adjunto");
      }
    } catch (err) {
      window.Utils.toast("No se pudo abrir el comprobante: " + err.message, "error");
    }
  },

  async viewMovementDetail(movId) {
    const mov = (window.AppState.movimientos || []).find((m) => m.id === movId);
    if (!mov) return;
    const sym = window.AppState.config?.simbolo_moneda || "$";
    try {
      const [items, imgUrl] = await Promise.all([
        window.Api.getTiqueItemsByMovimiento(movId),
        mov.comprobante_path ? window.Api.getComprobanteSignedUrl(mov.comprobante_path) : Promise.resolve(null),
      ]);

      window.App.openModal(
        `Detalle del Tique #${mov.numero_comprobante || mov.id}`,
        `
          <div class="space-y-4">
            <div class="flex flex-wrap justify-between gap-2 text-sm bg-slate-50 p-3 rounded-xl">
              <div><span class="text-slate-500">Fecha:</span> <b>${window.Utils.formatDate(mov.fecha)}</b></div>
              <div><span class="text-slate-500">Total:</span> <b class="text-blue-700">${window.Utils.formatMoney(mov.monto, sym)}</b></div>
            </div>
            ${mov.descripcion ? `<div class="text-xs text-slate-600"><b>Nota:</b> ${window.Utils.escapeHtml(mov.descripcion)}</div>` : ""}
            ${items.length > 0 ? `
              <div class="border border-slate-200 rounded-xl overflow-hidden">
                <table class="w-full text-xs">
                  <thead class="bg-slate-100 text-slate-600">
                    <tr>
                      <th class="p-2 text-left">Producto</th>
                      <th class="p-2 text-right">Cant.</th>
                      <th class="p-2 text-right">P. Unit.</th>
                      <th class="p-2 text-right">Subtotal</th>
                    </tr>
                  </thead>
                  <tbody class="divide-y divide-slate-100">
                    ${items.map((it) => `
                      <tr>
                        <td class="p-2 font-medium text-slate-800">${window.Utils.escapeHtml(it.producto)}</td>
                        <td class="p-2 text-right">${window.Utils.formatNumber(it.cantidad, 3)} ${window.Utils.escapeHtml(it.unidad)}</td>
                        <td class="p-2 text-right">${window.Utils.formatMoney(it.precio_unitario, sym)}</td>
                        <td class="p-2 text-right font-semibold">${window.Utils.formatMoney(it.subtotal, sym)}</td>
                      </tr>
                    `).join("")}
                  </tbody>
                </table>
              </div>
            ` : `<p class="text-xs text-slate-400">Sin ítems detallados.</p>`}
            ${imgUrl ? `
              <div>
                <div class="text-xs font-semibold text-slate-600 mb-1">Foto original del tique:</div>
                <img src="${imgUrl}" class="w-full max-h-96 object-contain rounded-xl border border-slate-200 bg-slate-900 cursor-zoom-in" onclick="App.openImageLightbox('${imgUrl}', 'Foto del tique')">
              </div>
            ` : ""}
          </div>
        `
      );
    } catch (err) {
      window.Utils.toast("Error cargando detalle: " + err.message, "error");
    }
  },

  async anularMovimiento(movId) {
    const motivo = window.SuiteDialog
      ? await window.SuiteDialog.prompt("Ingresá el motivo de la anulación de este movimiento (no se borra del registro, queda anulado):", { title: "Anular movimiento", placeholder: "Ej: Cargado por error", type: "error" })
      : prompt("¿Motivo de la anulación de este movimiento? (No se borra del registro, queda anulado):");
    if (motivo === null) return;
    try {
      await window.Api.anularMovimiento(movId, motivo);
      await window.App.refreshData();
      window.Utils.toast("Movimiento anulado y saldo recalculado.", "success");
      this.render();
    } catch (err) {
      window.Utils.toast("Error al anular: " + err.message, "error");
    }
  },

  openClientBranchesModal(clientId) {
    const client = (window.AppState.clientes || []).find((c) => c.id === clientId);
    if (!client) return;
    const current = Array.isArray((window.AppState.clientBranchesMap || {})[String(clientId)])
      ? (window.AppState.clientBranchesMap[String(clientId)]).slice()
      : [];

    const renderModalHtml = (list) => `
      <div class="space-y-4 text-xs">
        <p class="text-slate-500">Agregá las sucursales o locales de <b>${window.Utils.escapeHtml(client.nombre)}</b> para llevar la cuenta corriente y los pagos por separado.</p>

        <div class="border border-slate-200 rounded-xl divide-y divide-slate-100 max-h-56 overflow-y-auto">
          ${list.length === 0 ? `<div class="p-5 text-center text-slate-400">Todavía no cargaste sucursales para este cliente.</div>` : list.map((b, idx) => `
            <div class="px-3.5 py-2.5 flex items-center justify-between gap-2">
              <div>
                <div class="font-bold text-slate-900">${window.Utils.escapeHtml(b.nombre)}</div>
                ${b.direccion ? `<div class="text-[11px] text-slate-500">${window.Utils.escapeHtml(b.direccion)}</div>` : ""}
              </div>
              <button type="button" onclick="ClientsView._removeClientBranch(${clientId}, ${idx})" class="px-2.5 py-1 rounded-lg bg-rose-50 hover:bg-rose-100 text-rose-700 border border-rose-200 font-semibold">Quitar</button>
            </div>
          `).join("")}
        </div>

        <form id="form-cli-branch" class="bg-slate-50 border border-slate-200 rounded-xl p-3.5 space-y-2.5">
          <div class="font-bold text-slate-800">Agregar nueva sucursal</div>
          <input name="nombre" required placeholder="Nombre de la sucursal (ej: Local Centro, Depósito Norte) *" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white" />
          <input name="direccion" placeholder="Dirección (opcional)" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white" />
          <button type="submit" class="w-full py-2.5 rounded-xl bg-blue-600 hover:bg-blue-700 text-white font-semibold">Guardar sucursal</button>
        </form>
      </div>`;

    window.App.openModal(`Sucursales de ${client.nombre}`, renderModalHtml(current));

    document.getElementById("form-cli-branch").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      const nombre = String(fd.get("nombre") || "").trim();
      const direccion = String(fd.get("direccion") || "").trim();
      if (!nombre) return;
      const slug = nombre.toLowerCase()
        .replace(/á/g, "a").replace(/é/g, "e").replace(/í/g, "i").replace(/ó/g, "o").replace(/ú/g, "u").replace(/ñ/g, "n")
        .replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "").slice(0, 32) || ("suc_" + Date.now());
      const key = `cli_${clientId}_${slug}`;
      if (current.some((x) => x.key === key)) {
        window.Utils.toast("Ya existe una sucursal con ese nombre para este cliente.", "warning");
        return;
      }
      const nextList = current.concat([{ key, nombre, direccion }]);
      try {
        await window.Api.saveClientBranches(clientId, nextList);
        await window.App.refreshData();
        window.Utils.toast("Sucursal agregada correctamente.", "success");
        this.openClientBranchesModal(clientId);
        this.render();
      } catch (err) {
        window.Utils.toast("No se pudo guardar: " + err.message, "error");
      }
    };
  },

  async _removeClientBranch(clientId, idx) {
    const current = Array.isArray((window.AppState.clientBranchesMap || {})[String(clientId)])
      ? (window.AppState.clientBranchesMap[String(clientId)]).slice()
      : [];
    if (idx < 0 || idx >= current.length) return;
    const ok = window.SuiteDialog
      ? await window.SuiteDialog.confirm(`¿Quitar la sucursal "${current[idx].nombre}" de este cliente? (Los movimientos históricos no se borran).`, { title: "Quitar sucursal", type: "danger" })
      : confirm(`¿Quitar la sucursal "${current[idx].nombre}" de este cliente? (Los movimientos históricos no se borran).`);
    if (!ok) return;
    current.splice(idx, 1);
    try {
      await window.Api.saveClientBranches(clientId, current);
      await window.App.refreshData();
      window.Utils.toast("Sucursal quitada.", "info");
      this.openClientBranchesModal(clientId);
      this.render();
    } catch (err) {
      window.Utils.toast("Error: " + err.message, "error");
    }
  },

  openClientModal(clientId = null, onSaved = null) {
    const existing = clientId ? (window.AppState.clientes || []).find((c) => c.id === clientId) : null;
    const defaultMora = window.AppState.config?.dias_alerta_mora_default ?? 30;

    window.App.openModal(
      existing ? "Editar Mayorista" : "Nuevo Mayorista",
      `
        <form id="form-client" class="space-y-4">
          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Nombre Comercial / Alias *</label>
              <input type="text" name="nombre" required value="${window.Utils.escapeHtml(existing?.nombre || "")}" placeholder="Ej: Autoservicio Don Pedro" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Razón Social</label>
              <input type="text" name="razon_social" value="${window.Utils.escapeHtml(existing?.razon_social || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">CUIT / DNI</label>
              <input type="text" name="cuit_dni" value="${window.Utils.escapeHtml(existing?.cuit_dni || "")}" placeholder="20-12345678-9" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Teléfono / WhatsApp</label>
              <input type="text" name="telefono" value="${window.Utils.escapeHtml(existing?.telefono || "")}" placeholder="+54 9 ..." class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Email</label>
              <input type="email" name="email" value="${window.Utils.escapeHtml(existing?.email || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Dirección</label>
              <input type="text" name="direccion" value="${window.Utils.escapeHtml(existing?.direccion || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Límite de Crédito (Alerta)</label>
              <input type="number" step="0.01" min="0" name="limite_credito" value="${existing?.limite_credito ?? 0}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl font-semibold">
              <p class="text-[11px] text-slate-400 mt-0.5">0 = sin alerta de monto límite</p>
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Alerta de Mora (días sin pagar)</label>
              <input type="number" min="0" name="dias_alerta_mora" value="${existing?.dias_alerta_mora ?? defaultMora}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl font-semibold">
              <p class="text-[11px] text-slate-400 mt-0.5">0 = desactivar alerta de días</p>
            </div>
            <div class="sm:col-span-2">
              <label class="block text-xs font-semibold text-slate-700 mb-1">Notas</label>
              <textarea name="notas" rows="2" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">${window.Utils.escapeHtml(existing?.notas || "")}</textarea>
            </div>
          </div>
          <div class="flex justify-end gap-2 pt-2">
            <button type="button" onclick="App.closeModal()" class="px-4 py-2 text-sm font-semibold rounded-xl bg-slate-100 text-slate-700 hover:bg-slate-200">Cancelar</button>
            <button type="submit" class="px-5 py-2 text-sm font-semibold rounded-xl bg-blue-600 text-white hover:bg-blue-700">Guardar Mayorista</button>
          </div>
        </form>
      `
    );

    document.getElementById("form-client").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      const payload = {
        nombre: String(fd.get("nombre") || "").trim(),
        razon_social: String(fd.get("razon_social") || "").trim() || null,
        cuit_dni: String(fd.get("cuit_dni") || "").trim() || null,
        telefono: String(fd.get("telefono") || "").trim() || null,
        email: String(fd.get("email") || "").trim() || null,
        direccion: String(fd.get("direccion") || "").trim() || null,
        limite_credito: Math.max(0, Number(fd.get("limite_credito")) || 0),
        dias_alerta_mora: Math.max(0, parseInt(fd.get("dias_alerta_mora"), 10) || 0),
        notas: String(fd.get("notas") || "").trim() || null,
      };
      try {
        const saved = await window.Api.saveCliente(payload, existing?.id || null);
        window.App.closeModal();
        await window.App.refreshData();
        window.Utils.toast(existing ? "Cliente actualizado." : "Mayorista creado con éxito.", "success");
        if (onSaved) onSaved(saved);
        else window.App.renderCurrentView();
      } catch (err) {
        window.Utils.toast("Error al guardar cliente: " + err.message, "error");
      }
    };
  },
};
