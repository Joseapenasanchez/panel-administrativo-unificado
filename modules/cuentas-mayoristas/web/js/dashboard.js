// Vista Dashboard: KPIs, Alertas activas, Gráficos y Ranking de Productos

window.DashboardView = {
  charts: {},

  destroyCharts() {
    Object.values(this.charts).forEach((ch) => {
      if (ch && typeof ch.destroy === "function") ch.destroy();
    });
    this.charts = {};
  },

  render() {
    const container = document.getElementById("view-dashboard");
    const { clientes, movimientos, cheques, tiqueItems, config } = window.AppState;
    const sym = config?.simbolo_moneda || "$";
    const today = window.Utils.todayISO();
    const diasAvisoCheque = config?.dias_aviso_cheque ?? 3;
    const limiteAvisoCheque = window.Utils.addDaysISO(today, diasAvisoCheque);

    const activos = clientes.filter((c) => c.activo);
    const deudaTotal = activos.reduce((s, c) => s + Math.max(0, Number(c.saldo_actual) || 0), 0);
    const saldoAFavorTotal = activos.reduce((s, c) => s + Math.max(0, -(Number(c.saldo_actual) || 0)), 0);
    const excedidos = activos.filter((c) => c.excede_limite);
    const enMora = activos.filter((c) => c.en_mora);
    const chequesPorVencer = cheques.filter(
      (ch) => ch.estado === "en_cartera" && ch.fecha_cobro <= limiteAvisoCheque
    );

    const currentMonth = today.slice(0, 7);
    const facturadoMes = movimientos
      .filter((m) => !m.anulado && m.tipo === "tique" && String(m.fecha).startsWith(currentMonth))
      .reduce((s, m) => s + Number(m.monto || 0), 0);
    const cobradoMes = movimientos
      .filter((m) => !m.anulado && m.tipo === "pago" && String(m.fecha).startsWith(currentMonth))
      .reduce((s, m) => s + Number(m.monto || 0), 0);

    const totalAlertas = excedidos.length + enMora.length + chequesPorVencer.length;

    container.innerHTML = `
      <div class="space-y-6">
        <!-- Encabezado y accesos rápidos -->
        <div class="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3">
          <div>
            <h1 class="text-2xl font-bold text-slate-900">Panel de Control</h1>
            <p class="text-sm text-slate-500">Resumen de cuentas corrientes, alertas de cobro y productos más vendidos</p>
          </div>
          <div class="flex flex-wrap gap-2">
            <button onclick="App.navigate('scanner')" class="px-4 py-2.5 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-sm font-semibold shadow-sm flex items-center gap-2 transition">
              <span>📷</span> Cargar Tique con IA
            </button>
            <button onclick="App.openQuickPayment()" class="px-4 py-2.5 bg-emerald-600 hover:bg-emerald-700 text-white rounded-xl text-sm font-semibold shadow-sm flex items-center gap-2 transition">
              <span>💵</span> Registrar Pago
            </button>
          </div>
        </div>

        <!-- Buscador rápido de cliente -->
        <div class="bg-white rounded-2xl p-3.5 border border-slate-200 shadow-sm flex flex-col sm:flex-row gap-2.5 items-stretch sm:items-center">
          <div class="text-xs font-bold text-slate-600 whitespace-nowrap px-1">⚡ Acceso rápido:</div>
          <select id="dash-quick-client" onchange="if(this.value) App.openClientDetail(Number(this.value))" class="flex-1 px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
            <option value="">Elegí un mayorista para ver su cuenta corriente al instante...</option>
            ${activos.map((c) => `<option value="${c.id}">${window.Utils.escapeHtml(c.nombre)} — Saldo: ${window.Utils.formatMoney(c.saldo_actual, sym)}${c.excede_limite ? " ⚠️ EXCEDE LÍMITE" : ""}</option>`).join("")}
          </select>
        </div>

        <!-- KPIs -->
        <div class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-4">
          <div class="bg-white rounded-2xl p-5 border border-slate-200 shadow-sm">
            <div class="text-xs font-semibold uppercase tracking-wide text-slate-500">Deuda Total a Cobrar</div>
            <div class="mt-2 text-2xl font-bold text-slate-900">${window.Utils.formatMoney(deudaTotal, sym)}</div>
            <div class="mt-1 text-xs text-slate-500">${activos.filter(c => Number(c.saldo_actual) > 0).length} clientes con saldo${saldoAFavorTotal > 0 ? ` · <span class="text-emerald-700 font-semibold">A favor: ${window.Utils.formatMoney(saldoAFavorTotal, sym)}</span>` : ""}</div>
          </div>

          <div class="bg-white rounded-2xl p-5 border ${excedidos.length > 0 ? "border-rose-300 bg-rose-50/40" : "border-slate-200"} shadow-sm cursor-pointer hover:shadow transition" onclick="App.navigate('clients', { filter: 'excedidos' })">
            <div class="text-xs font-semibold uppercase tracking-wide ${excedidos.length > 0 ? "text-rose-700" : "text-slate-500"}">Exceden Límite / En Mora</div>
            <div class="mt-2 flex items-baseline gap-2">
              <span class="text-2xl font-bold ${excedidos.length > 0 || enMora.length > 0 ? "text-rose-600" : "text-emerald-600"}">${excedidos.length}</span>
              <span class="text-xs text-slate-500">límite</span>
              <span class="text-slate-300">|</span>
              <span class="text-2xl font-bold ${enMora.length > 0 ? "text-amber-600" : "text-emerald-600"}">${enMora.length}</span>
              <span class="text-xs text-slate-500">mora</span>
            </div>
            <div class="mt-1 text-xs text-slate-500">Clic para ver clientes con alertas</div>
          </div>

          <div class="bg-white rounded-2xl p-5 border border-slate-200 shadow-sm">
            <div class="text-xs font-semibold uppercase tracking-wide text-slate-500">Facturado vs Cobrado (Mes)</div>
            <div class="mt-2 text-lg font-bold text-blue-700">${window.Utils.formatMoney(facturadoMes, sym)}</div>
            <div class="text-xs font-semibold text-emerald-700">Cobrado: ${window.Utils.formatMoney(cobradoMes, sym)}</div>
          </div>

          <div class="bg-white rounded-2xl p-5 border ${chequesPorVencer.length > 0 ? "border-amber-300 bg-amber-50/40" : "border-slate-200"} shadow-sm cursor-pointer hover:shadow transition" onclick="App.navigate('checks')">
            <div class="text-xs font-semibold uppercase tracking-wide ${chequesPorVencer.length > 0 ? "text-amber-700" : "text-slate-500"}">Cheques Próximos a Cobrar</div>
            <div class="mt-2 text-2xl font-bold ${chequesPorVencer.length > 0 ? "text-amber-600" : "text-slate-900"}">${chequesPorVencer.length}</div>
            <div class="mt-1 text-xs text-slate-500">En cartera próximos ${diasAvisoCheque} días o vencidos</div>
          </div>
        </div>

        <!-- Centro de Alertas Activas -->
        ${totalAlertas > 0 ? `
          <div class="bg-white rounded-2xl border border-rose-200 shadow-sm overflow-hidden">
            <div class="px-5 py-3.5 bg-rose-50 border-b border-rose-200 flex items-center justify-between">
              <div class="flex items-center gap-2">
                <span class="text-lg">🚨</span>
                <h2 class="font-bold text-rose-900 text-sm">Alertas Activas de Cobranza y Vencimientos (${totalAlertas})</h2>
              </div>
              <span class="text-xs text-rose-700 font-medium">No bloquean la carga de nuevos tiques</span>
            </div>
            <div class="divide-y divide-slate-100 max-h-72 overflow-y-auto">
              ${excedidos.map((c) => {
                const exceso = Number(c.saldo_actual) - Number(c.limite_credito);
                return `
                  <div class="px-5 py-3 flex flex-col sm:flex-row sm:items-center justify-between gap-2 hover:bg-rose-50/40">
                    <div>
                      <span class="inline-block px-2 py-0.5 text-xs font-bold rounded-full bg-rose-100 text-rose-800 mr-2">EXCEDE LÍMITE</span>
                      <span class="font-semibold text-slate-900">${window.Utils.escapeHtml(c.nombre)}</span>
                      <span class="text-xs text-slate-600 ml-2">Debe <b>${window.Utils.formatMoney(c.saldo_actual, sym)}</b> (Límite ${window.Utils.formatMoney(c.limite_credito, sym)} · +${window.Utils.formatMoney(exceso, sym)})</span>
                    </div>
                    <div class="flex gap-2">
                      <button onclick="App.sendWhatsAppReminder(${c.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-green-100 hover:bg-green-200 text-green-800" title="Enviar saldo por WhatsApp">💬 WhatsApp</button>
                      <button onclick="App.openClientDetail(${c.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-slate-100 hover:bg-slate-200 text-slate-700">Ver cuenta</button>
                      <button onclick="App.openQuickPayment(${c.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-emerald-600 hover:bg-emerald-700 text-white">Registrar pago</button>
                    </div>
                  </div>
                `;
              }).join("")}
              ${enMora.map((c) => `
                <div class="px-5 py-3 flex flex-col sm:flex-row sm:items-center justify-between gap-2 hover:bg-amber-50/40">
                  <div>
                    <span class="inline-block px-2 py-0.5 text-xs font-bold rounded-full bg-amber-100 text-amber-800 mr-2">MORA ${c.dias_sin_pagar} DÍAS</span>
                    <span class="font-semibold text-slate-900">${window.Utils.escapeHtml(c.nombre)}</span>
                    <span class="text-xs text-slate-600 ml-2">Saldo <b>${window.Utils.formatMoney(c.saldo_actual, sym)}</b> · Último pago: ${c.ultimo_pago_fecha ? window.Utils.formatDate(c.ultimo_pago_fecha) : "Sin pagos registrados"}</span>
                  </div>
                  <div class="flex gap-2">
                    <button onclick="App.openClientDetail(${c.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-slate-100 hover:bg-slate-200 text-slate-700">Ver cuenta</button>
                    <button onclick="App.openQuickPayment(${c.id})" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-emerald-600 hover:bg-emerald-700 text-white">Cobrar</button>
                  </div>
                </div>
              `).join("")}
              ${chequesPorVencer.map((ch) => {
                const vencido = ch.fecha_cobro < today;
                return `
                  <div class="px-5 py-3 flex flex-col sm:flex-row sm:items-center justify-between gap-2 hover:bg-blue-50/40">
                    <div>
                      <span class="inline-block px-2 py-0.5 text-xs font-bold rounded-full ${vencido ? "bg-rose-100 text-rose-800" : "bg-blue-100 text-blue-800"} mr-2">${vencido ? "CHEQUE VENCIDO" : "CHEQUE POR COBRAR"}</span>
                      <span class="font-semibold text-slate-900">${window.Utils.escapeHtml(ch.clientes?.nombre || "Cliente")}</span>
                      <span class="text-xs text-slate-600 ml-2">#${window.Utils.escapeHtml(ch.numero_cheque)} (${window.Utils.escapeHtml(ch.banco)}) · <b>${window.Utils.formatMoney(ch.monto, sym)}</b> · Cobro: ${window.Utils.formatDate(ch.fecha_cobro)}</span>
                    </div>
                    <button onclick="App.navigate('checks')" class="px-3 py-1.5 text-xs font-semibold rounded-lg bg-blue-600 hover:bg-blue-700 text-white">Ir a Cheques</button>
                  </div>
                `;
              }).join("")}
            </div>
          </div>
        ` : `
          <div class="bg-emerald-50 border border-emerald-200 rounded-2xl px-5 py-3.5 flex items-center gap-3 text-emerald-800 text-sm">
            <span class="text-lg">✅</span>
            <span><b>Todo al día:</b> Ningún cliente supera su límite de crédito ni registra alertas de mora o cheques por vencer hoy.</span>
          </div>
        `}

        <!-- Gráficos principales -->
        <div class="grid grid-cols-1 lg:grid-cols-2 gap-6">
          <div class="bg-white rounded-2xl p-5 border border-slate-200 shadow-sm">
            <h3 class="font-bold text-slate-800 mb-3 text-sm">Evolución Mensual: Facturado vs Cobrado (6 meses)</h3>
            <div class="h-64"><canvas id="chart-monthly"></canvas></div>
          </div>

          <div class="bg-white rounded-2xl p-5 border border-slate-200 shadow-sm">
            <h3 class="font-bold text-slate-800 mb-3 text-sm">Top Mayoristas con Mayor Saldo Pendiente</h3>
            <div class="h-64"><canvas id="chart-debtors"></canvas></div>
          </div>
        </div>

        <!-- Ranking de productos (qué lleva más cada cliente) -->
        <div class="bg-white rounded-2xl p-5 border border-slate-200 shadow-sm">
          <div class="flex flex-col md:flex-row md:items-center justify-between gap-3 mb-4">
            <div>
              <h3 class="font-bold text-slate-800">Análisis de Productos Más Llevados (desde Tiques IA)</h3>
              <p class="text-xs text-slate-500">Filtrá por cliente o período para ver exactamente qué productos compra más cada mayorista</p>
            </div>
            <div class="flex flex-wrap gap-2">
              <select id="dash-prod-client" onchange="DashboardView.renderProductsRanking()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
                <option value="">Todos los clientes</option>
                ${activos.map((c) => `<option value="${c.id}">${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
              </select>
              <select id="dash-prod-sort" onchange="DashboardView.renderProductsRanking()" class="px-3 py-2 text-sm border border-slate-300 rounded-xl bg-white">
                <option value="monto">Ordenar por Monto ($)</option>
                <option value="cantidad">Ordenar por Cantidad</option>
                <option value="veces">Ordenar por Frecuencia</option>
              </select>
            </div>
          </div>
          <div id="dash-products-body"></div>
        </div>
      </div>
    `;

    this.destroyCharts();
    this.renderMonthlyChart(movimientos, sym);
    this.renderDebtorsChart(activos, sym);
    this.renderProductsRanking();
  },

  renderMonthlyChart(movimientos, sym) {
    const canvas = document.getElementById("chart-monthly");
    if (!canvas || !window.Chart) return;
    const months = [];
    const now = new Date();
    for (let i = 5; i >= 0; i--) {
      const d = new Date(now.getFullYear(), now.getMonth() - i, 1);
      const key = `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
      const label = d.toLocaleDateString("es-AR", { month: "short", year: "2-digit" });
      months.push({ key, label, facturado: 0, cobrado: 0 });
    }
    const byKey = Object.fromEntries(months.map((m) => [m.key, m]));
    movimientos.forEach((mov) => {
      if (mov.anulado) return;
      const key = String(mov.fecha || "").slice(0, 7);
      if (!byKey[key]) return;
      if (mov.tipo === "tique") byKey[key].facturado += Number(mov.monto || 0);
      if (mov.tipo === "pago") byKey[key].cobrado += Number(mov.monto || 0);
    });

    this.charts.monthly = new Chart(canvas, {
      type: "bar",
      data: {
        labels: months.map((m) => m.label),
        datasets: [
          { label: "Facturado (Tiques)", data: months.map((m) => m.facturado), backgroundColor: "#3b82f6", borderRadius: 6 },
          { label: "Cobrado (Pagos)", data: months.map((m) => m.cobrado), backgroundColor: "#10b981", borderRadius: 6 },
        ],
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        plugins: {
          legend: { position: "bottom" },
          tooltip: {
            callbacks: {
              label: (ctx) => `${ctx.dataset.label}: ${window.Utils.formatMoney(ctx.raw, sym)}`,
            },
          },
        },
        scales: { y: { beginAtZero: true } },
      },
    });
  },

  renderDebtorsChart(clientes, sym) {
    const canvas = document.getElementById("chart-debtors");
    if (!canvas || !window.Chart) return;
    const top = clientes
      .filter((c) => Number(c.saldo_actual) > 0)
      .sort((a, b) => Number(b.saldo_actual) - Number(a.saldo_actual))
      .slice(0, 8);

    this.charts.debtors = new Chart(canvas, {
      type: "bar",
      data: {
        labels: top.map((c) => c.nombre.length > 18 ? c.nombre.slice(0, 18) + "…" : c.nombre),
        datasets: [
          {
            label: "Saldo Adeudado",
            data: top.map((c) => Number(c.saldo_actual)),
            backgroundColor: top.map((c) => (c.excede_limite ? "#ef4444" : "#6366f1")),
            borderRadius: 6,
          },
        ],
      },
      options: {
        indexAxis: "y",
        responsive: true,
        maintainAspectRatio: false,
        plugins: {
          legend: { display: false },
          tooltip: {
            callbacks: {
              label: (ctx) => `Saldo: ${window.Utils.formatMoney(ctx.raw, sym)}`,
            },
          },
        },
        scales: { x: { beginAtZero: true } },
      },
    });
  },

  renderProductsRanking() {
    const body = document.getElementById("dash-products-body");
    if (!body) return;
    const clientId = document.getElementById("dash-prod-client")?.value || "";
    const sortBy = document.getElementById("dash-prod-sort")?.value || "monto";
    const sym = window.AppState.config?.simbolo_moneda || "$";
    const items = window.AppState.tiqueItems || [];

    const filtered = clientId ? items.filter((it) => String(it.cliente_id) === String(clientId)) : items;
    const map = new Map();

    filtered.forEach((it) => {
      const key = it.producto_normalizado || window.Utils.normalizeProduct(it.producto);
      if (!map.has(key)) {
        map.set(key, {
          producto: it.producto,
          unidad: it.unidad || "u",
          cantidad: 0,
          monto: 0,
          movs: new Set(),
          ultimoPrecio: Number(it.precio_unitario || 0),
          ultimaFecha: it.movimientos?.fecha || "",
        });
      }
      const acc = map.get(key);
      acc.cantidad += Number(it.cantidad || 0);
      acc.monto += Number(it.subtotal || 0);
      acc.movs.add(it.movimiento_id);
      const fecha = it.movimientos?.fecha || "";
      if (fecha >= acc.ultimaFecha) {
        acc.ultimaFecha = fecha;
        acc.ultimoPrecio = Number(it.precio_unitario || 0);
      }
    });

    const list = Array.from(map.values()).map((x) => ({ ...x, veces: x.movs.size }));
    list.sort((a, b) => b[sortBy] - a[sortBy]);
    const top = list.slice(0, 15);

    if (top.length === 0) {
      body.innerHTML = `
        <div class="text-center py-8 text-slate-400 text-sm">
          Todavía no hay productos registrados en tiques para este filtro. Subí tu primer tique con IA para empezar a ver estadísticas.
        </div>
      `;
      return;
    }

    const maxVal = Math.max(...top.map((t) => t[sortBy]), 1);

    body.innerHTML = `
      <div class="overflow-x-auto">
        <table class="w-full text-sm">
          <thead>
            <tr class="text-left text-xs uppercase text-slate-500 border-b border-slate-200">
              <th class="py-2.5 pr-3">#</th>
              <th class="py-2.5 pr-3">Producto</th>
              <th class="py-2.5 pr-3 text-right">Cantidad Total</th>
              <th class="py-2.5 pr-3 text-right">Compras</th>
              <th class="py-2.5 pr-3 text-right">Último Precio</th>
              <th class="py-2.5 text-right">Total Facturado</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-slate-100">
            ${top.map((p, idx) => {
              const pct = Math.round((p[sortBy] / maxVal) * 100);
              return `
                <tr class="hover:bg-slate-50">
                  <td class="py-2.5 pr-3 font-bold text-slate-400">${idx + 1}</td>
                  <td class="py-2.5 pr-3">
                    <div class="font-semibold text-slate-800">${window.Utils.escapeHtml(p.producto)}</div>
                    <div class="w-full bg-slate-100 rounded-full h-1.5 mt-1 max-w-xs">
                      <div class="bg-blue-500 h-1.5 rounded-full" style="width:${pct}%"></div>
                    </div>
                  </td>
                  <td class="py-2.5 pr-3 text-right font-medium text-slate-700">${window.Utils.formatNumber(p.cantidad, 3)} ${window.Utils.escapeHtml(p.unidad)}</td>
                  <td class="py-2.5 pr-3 text-right text-slate-600">${p.veces} tique${p.veces === 1 ? "" : "s"}</td>
                  <td class="py-2.5 pr-3 text-right text-slate-600">${window.Utils.formatMoney(p.ultimoPrecio, sym)}</td>
                  <td class="py-2.5 text-right font-bold text-slate-900">${window.Utils.formatMoney(p.monto, sym)}</td>
                </tr>
              `;
            }).join("")}
          </tbody>
        </table>
      </div>
    `;
  },
};
