// Vista Cartera de Cheques (Diferidos, Comunes, eCheq, Vencimientos y Rechazos)

window.ChecksView = {
  filterEstado: "todos",
  filterClient: "",

  render() {
    const container = document.getElementById("view-checks");
    const { cheques, clientes, config } = window.AppState;
    const sym = config?.simbolo_moneda || "$";
    const today = window.Utils.todayISO();
    const diasAviso = config?.dias_aviso_cheque ?? 3;
    const fechaLimiteAviso = window.Utils.addDaysISO(today, diasAviso);

    const enCartera = cheques.filter((c) => c.estado === "en_cartera");
    const totalEnCartera = enCartera.reduce((s, c) => s + Number(c.monto || 0), 0);
    const porVencer = enCartera.filter((c) => c.fecha_cobro <= fechaLimiteAviso);
    const totalDepositados = cheques.filter((c) => c.estado === "depositado").reduce((s, c) => s + Number(c.monto || 0), 0);
    const totalRechazados = cheques.filter((c) => c.estado === "rechazado").reduce((s, c) => s + Number(c.monto || 0), 0);

    const filtered = cheques.filter((ch) => {
      if (this.filterEstado !== "todos" && ch.estado !== this.filterEstado) return false;
      if (this.filterClient && String(ch.cliente_id) !== String(this.filterClient)) return false;
      return true;
    });

    container.innerHTML = `
      <div class="space-y-5">
        <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-3 pb-4 border-b border-slate-200">
          <div>
            <h1 class="text-xl font-bold text-slate-900">Cartera de Cheques</h1>
            <p class="text-xs text-slate-500 mt-0.5">Seguimiento de fechas de depósito, vencimientos y reversión automática por rechazo</p>
          </div>
          <button onclick="MovementsView.openPaymentModal()" class="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white rounded-xl text-xs font-semibold shadow-sm">
            + Cargar Pago con Cheque
          </button>
        </div>

        <div class="grid grid-cols-2 lg:grid-cols-4 gap-4">
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs font-semibold text-slate-500">En Cartera (${enCartera.length})</div>
            <div class="text-xl font-bold text-amber-600 mt-1">${window.Utils.formatMoney(totalEnCartera, sym)}</div>
          </div>
          <div class="bg-white rounded-2xl p-4 border ${porVencer.length > 0 ? "border-amber-300 bg-amber-50/40" : "border-slate-200"} shadow-sm">
            <div class="text-xs font-semibold text-slate-500">Próximos ${diasAviso}d / Vencidos</div>
            <div class="text-xl font-bold ${porVencer.length > 0 ? "text-rose-600" : "text-slate-800"} mt-1">${porVencer.length} cheque${porVencer.length === 1 ? "" : "s"}</div>
          </div>
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs font-semibold text-slate-500">Depositados (pend. acreditar)</div>
            <div class="text-xl font-bold text-blue-700 mt-1">${window.Utils.formatMoney(totalDepositados, sym)}</div>
          </div>
          <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm">
            <div class="text-xs font-semibold text-slate-500">Rechazados</div>
            <div class="text-xl font-bold text-rose-700 mt-1">${window.Utils.formatMoney(totalRechazados, sym)}</div>
          </div>
        </div>

        <div class="bg-white rounded-2xl p-4 border border-slate-200 shadow-sm flex flex-col sm:flex-row gap-3 justify-between">
          <div class="flex flex-wrap gap-1.5">
            ${[
              ["todos", "Todos"],
              ["en_cartera", "En cartera"],
              ["depositado", "Depositados"],
              ["cobrado", "Cobrados"],
              ["entregado", "Entregados"],
              ["rechazado", "Rechazados"],
            ].map(([k, lbl]) => `
              <button onclick="ChecksView.filterEstado='${k}'; ChecksView.render()" class="px-3 py-1.5 text-xs font-semibold rounded-xl ${this.filterEstado === k ? "bg-blue-600 text-white" : "bg-slate-100 text-slate-700 hover:bg-slate-200"}">${lbl}</button>
            `).join("")}
          </div>
          <select onchange="ChecksView.filterClient=this.value; ChecksView.render()" class="px-3 py-1.5 text-sm border border-slate-300 rounded-xl bg-white">
            <option value="">Todos los clientes</option>
            ${clientes.map((c) => `<option value="${c.id}" ${String(this.filterClient) === String(c.id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
          </select>
        </div>

        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm overflow-hidden">
          <div class="overflow-x-auto">
            <table class="w-full text-sm">
              <thead class="bg-slate-50 text-xs uppercase text-slate-500 border-b border-slate-200">
                <tr>
                  <th class="px-4 py-3 text-left">Fecha Cobro</th>
                  <th class="px-4 py-3 text-left">Cliente</th>
                  <th class="px-4 py-3 text-left">Cheque / Banco / Librador</th>
                  <th class="px-4 py-3 text-right">Monto</th>
                  <th class="px-4 py-3 text-center">Estado</th>
                  <th class="px-4 py-3 text-right">Acciones</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${filtered.length === 0 ? `
                  <tr><td colspan="6" class="p-8 text-center text-slate-400">No hay cheques en esta vista.</td></tr>
                ` : filtered.map((ch) => {
                  const diasRest = window.Utils.daysBetween(today, ch.fecha_cobro);
                  const alertaVenc = ch.estado === "en_cartera" && diasRest <= diasAviso;
                  return `
                    <tr class="hover:bg-slate-50 ${alertaVenc ? "bg-amber-50/50" : ""}">
                      <td class="px-4 py-3 whitespace-nowrap">
                        <div class="font-bold text-slate-900">${window.Utils.formatDate(ch.fecha_cobro)}</div>
                        ${ch.estado === "en_cartera" ? `
                          <div class="text-[11px] font-semibold ${diasRest < 0 ? "text-rose-600" : diasRest <= diasAviso ? "text-amber-700" : "text-slate-400"}">
                            ${diasRest < 0 ? `Vencido hace ${Math.abs(diasRest)}d` : diasRest === 0 ? "Vence HOY" : `En ${diasRest} días`}
                          </div>
                        ` : ""}
                      </td>
                      <td class="px-4 py-3 font-semibold text-slate-900">
                        <button onclick="App.openClientDetail(${ch.cliente_id})" class="hover:text-blue-600 hover:underline text-left">${window.Utils.escapeHtml(ch.clientes?.nombre || "Cliente")}</button>
                      </td>
                      <td class="px-4 py-3 text-xs text-slate-600">
                        <div class="font-bold text-slate-800">#${window.Utils.escapeHtml(ch.numero_cheque)} · ${window.Utils.escapeHtml(ch.banco)} <span class="uppercase text-[10px] px-1.5 py-0.5 rounded bg-slate-100">${window.Utils.escapeHtml(ch.tipo_cheque)}</span></div>
                        ${ch.titular ? `<div>Titular: ${window.Utils.escapeHtml(ch.titular)} ${ch.cuit_librador ? `(${window.Utils.escapeHtml(ch.cuit_librador)})` : ""}</div>` : ""}
                        ${ch.observaciones ? `<div class="text-slate-400">${window.Utils.escapeHtml(ch.observaciones)}</div>` : ""}
                      </td>
                      <td class="px-4 py-3 text-right font-bold text-slate-900 whitespace-nowrap">${window.Utils.formatMoney(ch.monto, sym)}</td>
                      <td class="px-4 py-3 text-center whitespace-nowrap">
                        <span class="px-2.5 py-1 text-xs font-bold rounded-full ${window.Utils.chequeEstadoBadge(ch.estado)}">${window.Utils.chequeEstadoLabel(ch.estado)}</span>
                      </td>
                      <td class="px-4 py-3 text-right whitespace-nowrap">
                        <div class="flex justify-end gap-1.5">
                          ${ch.comprobante_path ? `<button onclick="ClientsView.viewComprobante('${window.Utils.escapeHtml(ch.comprobante_path)}')" class="px-2.5 py-1 text-xs font-semibold rounded-lg bg-slate-100 hover:bg-slate-200 text-slate-700">Adjunto</button>` : ""}
                          <button onclick="ChecksView.openStatusModal(${ch.id})" class="px-2.5 py-1 text-xs font-semibold rounded-lg bg-blue-600 hover:bg-blue-700 text-white">Cambiar estado</button>
                        </div>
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

  openStatusModal(chequeId) {
    const ch = (window.AppState.cheques || []).find((c) => c.id === chequeId);
    if (!ch) return;
    const sym = window.AppState.config?.simbolo_moneda || "$";

    window.App.openModal(
      `Cheque #${ch.numero_cheque} (${ch.banco})`,
      `
        <form id="form-cheque-status" class="space-y-4">
          <div class="bg-slate-50 p-3.5 rounded-xl text-sm flex justify-between">
            <span>Cliente: <b>${window.Utils.escapeHtml(ch.clientes?.nombre || "")}</b></span>
            <span>Monto: <b>${window.Utils.formatMoney(ch.monto, sym)}</b></span>
          </div>
          <div>
            <label class="block text-xs font-semibold text-slate-700 mb-1">Nuevo Estado</label>
            <select name="estado" id="chq-new-status" onchange="document.getElementById('chq-rechazo-box').classList.toggle('hidden', this.value !== 'rechazado')" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white font-semibold">
              <option value="en_cartera" ${ch.estado === "en_cartera" ? "selected" : ""}>En cartera</option>
              <option value="depositado" ${ch.estado === "depositado" ? "selected" : ""}>Depositado en banco</option>
              <option value="cobrado" ${ch.estado === "cobrado" ? "selected" : ""}>Cobrado / Acreditado</option>
              <option value="entregado" ${ch.estado === "entregado" ? "selected" : ""}>Entregado a proveedor</option>
              <option value="rechazado" ${ch.estado === "rechazado" ? "selected" : ""}>Rechazado (vuelve a cargar deuda al cliente)</option>
            </select>
          </div>
          <div id="chq-rechazo-box" class="${ch.estado === "rechazado" ? "" : "hidden"} bg-rose-50 border border-rose-200 p-3.5 rounded-xl space-y-2">
            <p class="text-xs text-rose-800 font-semibold">Al marcar como RECHAZADO se generará automáticamente un débito en la cuenta corriente del cliente por el monto del cheque más los gastos bancarios que indiques.</p>
            <div>
              <label class="block text-xs font-semibold text-rose-900 mb-1">Gastos bancarios por rechazo (opcional)</label>
              <input type="number" step="0.01" min="0" name="gastos" value="0" class="w-full px-3 py-2 text-sm border border-rose-300 rounded-xl bg-white">
            </div>
          </div>
          <div>
            <label class="block text-xs font-semibold text-slate-700 mb-1">Observaciones</label>
            <input type="text" name="observaciones" value="${window.Utils.escapeHtml(ch.observaciones || "")}" class="w-full px-3 py-2 text-sm border border-slate-300 rounded-xl">
          </div>
          <div class="flex justify-end gap-2">
            <button type="button" onclick="App.closeModal()" class="px-4 py-2 text-sm font-semibold rounded-xl bg-slate-100 text-slate-700">Cancelar</button>
            <button type="submit" class="px-5 py-2 text-sm font-semibold rounded-xl bg-blue-600 hover:bg-blue-700 text-white">Actualizar Cheque</button>
          </div>
        </form>
      `
    );

    document.getElementById("form-cheque-status").onsubmit = async (e) => {
      e.preventDefault();
      const fd = new FormData(e.target);
      const nuevoEstado = String(fd.get("estado"));
      const gastos = Number(fd.get("gastos")) || 0;
      const obs = String(fd.get("observaciones") || "").trim();
      try {
        await window.Api.updateChequeEstado(ch, nuevoEstado, { gastosRechazo: gastos, observaciones: obs });
        window.App.closeModal();
        await window.App.refreshData();
        window.Utils.toast(
          nuevoEstado === "rechazado"
            ? "Cheque marcado como rechazado y deuda recargada en la cuenta del cliente."
            : "Estado del cheque actualizado.",
          nuevoEstado === "rechazado" ? "warning" : "success"
        );
        window.App.renderCurrentView();
      } catch (err) {
        window.Utils.toast("Error al actualizar cheque: " + err.message, "error");
      }
    };
  },
};
