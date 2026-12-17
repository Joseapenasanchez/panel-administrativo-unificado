// Vista de Reportes y Exportación en PDF (jsPDF + AutoTable) y Excel (.xlsx SheetJS)

window.ReportsView = {
  render() {
    const container = document.getElementById("view-reports");
    const { clientes } = window.AppState;
    const today = window.Utils.todayISO();
    const firstOfMonth = today.slice(0, 8) + "01";

    const activos = (clientes || []).filter((c) => c.activo !== false);
    container.innerHTML = `
      <div class="space-y-6">
        <div>
          <h1 class="text-2xl font-bold text-slate-900">Reportes y Exportación (PDF / Excel)</h1>
          <p class="text-sm text-slate-500">Generá estados de cuenta profesionales por cliente o globales, filtrados por fecha, listos para imprimir o enviar</p>
        </div>

        <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-6 space-y-5">
          <div class="grid grid-cols-1 md:grid-cols-3 gap-4">
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Cliente Mayorista</label>
              <select id="rep-client" onchange="ReportsView.renderPreview()" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white">
                <option value="">Todos los clientes (Resumen General)</option>
                ${activos.map((c) => `<option value="${c.id}">${window.Utils.escapeHtml(c.nombre)}</option>`).join("")}
              </select>
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha Desde</label>
              <input type="date" id="rep-from" value="${firstOfMonth}" onchange="ReportsView.renderPreview()" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
            <div>
              <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha Hasta</label>
              <input type="date" id="rep-to" value="${today}" onchange="ReportsView.renderPreview()" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl">
            </div>
          </div>

          <!-- Atajos de rango -->
          <div class="flex flex-wrap gap-2 text-xs">
            <span class="text-slate-500 self-center">Atajos:</span>
            <button onclick="ReportsView.setQuickRange('mes')" class="px-3 py-1.5 rounded-lg bg-slate-100 hover:bg-slate-200 font-semibold text-slate-700">Este mes</button>
            <button onclick="ReportsView.setQuickRange('30d')" class="px-3 py-1.5 rounded-lg bg-slate-100 hover:bg-slate-200 font-semibold text-slate-700">Últimos 30 días</button>
            <button onclick="ReportsView.setQuickRange('90d')" class="px-3 py-1.5 rounded-lg bg-slate-100 hover:bg-slate-200 font-semibold text-slate-700">Últimos 90 días</button>
            <button onclick="ReportsView.setQuickRange('todo')" class="px-3 py-1.5 rounded-lg bg-slate-100 hover:bg-slate-200 font-semibold text-slate-700">Histórico completo</button>
          </div>

          <div class="flex flex-wrap gap-3 pt-2 border-t border-slate-100">
            <button onclick="ReportsView.runPDF()" class="px-5 py-3 bg-rose-600 hover:bg-rose-700 text-white rounded-xl text-sm font-bold shadow-sm flex items-center gap-2">
              📄 Exportar Estado de Cuenta en PDF
            </button>
            <button onclick="ReportsView.runExcel()" class="px-5 py-3 bg-emerald-600 hover:bg-emerald-700 text-white rounded-xl text-sm font-bold shadow-sm flex items-center gap-2">
              📊 Exportar Libro Completo en Excel (.xlsx)
            </button>
          </div>
        </div>

        <div id="rep-preview" class="bg-white rounded-2xl border border-slate-200 shadow-sm p-5"></div>
      </div>
    `;

    this.renderPreview();
  },

  setQuickRange(mode) {
    const today = window.Utils.todayISO();
    const fromEl = document.getElementById("rep-from");
    const toEl = document.getElementById("rep-to");
    if (mode === "mes") {
      fromEl.value = today.slice(0, 8) + "01";
      toEl.value = today;
    } else if (mode === "30d") {
      fromEl.value = window.Utils.addDaysISO(today, -30);
      toEl.value = today;
    } else if (mode === "90d") {
      fromEl.value = window.Utils.addDaysISO(today, -90);
      toEl.value = today;
    } else {
      fromEl.value = "";
      toEl.value = "";
    }
    this.renderPreview();
  },

  buildStatementData(clientId, dateFrom, dateTo) {
    const { clientes, movimientos } = window.AppState;
    const activeMovs = (movimientos || [])
      .filter((m) => !m.anulado && (!clientId || String(m.cliente_id) === String(clientId)))
      .sort((a, b) => (a.fecha === b.fecha ? a.id - b.id : a.fecha.localeCompare(b.fecha)));

    let saldoAnterior = 0;
    const inRange = [];
    let running = 0;

    activeMovs.forEach((m) => {
      const delta = window.Utils.isDebit(m.tipo) ? Number(m.monto) : -Number(m.monto);
      if (dateFrom && m.fecha < dateFrom) {
        saldoAnterior = Number((saldoAnterior + delta).toFixed(2));
        running = saldoAnterior;
      } else if (!dateTo || m.fecha <= dateTo) {
        running = Number((running + delta).toFixed(2));
        inRange.push({ ...m, saldo_acumulado: running });
      }
    });

    const totalDebe = inRange.filter((m) => window.Utils.isDebit(m.tipo)).reduce((s, m) => s + Number(m.monto), 0);
    const totalHaber = inRange.filter((m) => !window.Utils.isDebit(m.tipo)).reduce((s, m) => s + Number(m.monto), 0);
    const client = clientId ? clientes.find((c) => String(c.id) === String(clientId)) : null;

    return {
      client,
      saldoAnterior,
      movimientos: inRange,
      totalDebe,
      totalHaber,
      saldoFinal: Number((saldoAnterior + totalDebe - totalHaber).toFixed(2)),
    };
  },

  renderPreview() {
    const box = document.getElementById("rep-preview");
    if (!box) return;
    const clientId = document.getElementById("rep-client")?.value || "";
    const from = document.getElementById("rep-from")?.value || "";
    const to = document.getElementById("rep-to")?.value || "";
    const sym = window.AppState.config?.simbolo_moneda || "$";

    const st = this.buildStatementData(clientId, from, to);

    box.innerHTML = `
      <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2 mb-4">
        <h3 class="font-bold text-slate-800">Vista Previa: ${st.client ? window.Utils.escapeHtml(st.client.nombre) : "Todos los Mayoristas"}</h3>
        <div class="flex flex-wrap gap-3 text-xs font-semibold">
          ${from ? `<span class="text-slate-500">Saldo Anterior: <b>${window.Utils.formatMoney(st.saldoAnterior, sym)}</b></span>` : ""}
          <span class="text-rose-700">Debe: ${window.Utils.formatMoney(st.totalDebe, sym)}</span>
          <span class="text-emerald-700">Haber: ${window.Utils.formatMoney(st.totalHaber, sym)}</span>
          <span class="text-slate-900 bg-slate-100 px-2.5 py-0.5 rounded-lg">Saldo Final: ${window.Utils.formatMoney(st.saldoFinal, sym)}</span>
        </div>
      </div>
      <div class="overflow-x-auto max-h-96">
        <table class="w-full text-xs">
          <thead class="bg-slate-50 text-slate-600 uppercase border-b border-slate-200 sticky top-0">
            <tr>
              <th class="p-2.5 text-left">Fecha</th>
              ${!st.client ? `<th class="p-2.5 text-left">Cliente</th>` : ""}
              <th class="p-2.5 text-left">Concepto / Comprobante</th>
              <th class="p-2.5 text-right">Debe</th>
              <th class="p-2.5 text-right">Haber</th>
              <th class="p-2.5 text-right">Saldo</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-slate-100">
            ${st.movimientos.length === 0 ? `
              <tr><td colspan="6" class="p-6 text-center text-slate-400">Sin movimientos en el rango seleccionado.</td></tr>
            ` : st.movimientos.map((m) => {
              const isDeb = window.Utils.isDebit(m.tipo);
              return `
                <tr>
                  <td class="p-2.5 whitespace-nowrap">${window.Utils.formatDate(m.fecha)}</td>
                  ${!st.client ? `<td class="p-2.5 font-semibold">${window.Utils.escapeHtml(m.clientes?.nombre || "")}</td>` : ""}
                  <td class="p-2.5">
                    <b>${window.Utils.tipoLabel(m.tipo)}</b>
                    ${m.medio_pago ? ` (${window.Utils.medioPagoLabel(m.medio_pago)})` : ""}
                    ${m.numero_comprobante ? ` · #${window.Utils.escapeHtml(m.numero_comprobante)}` : ""}
                    ${m.banco ? ` · ${window.Utils.escapeHtml(m.banco)}` : ""}
                    ${m.descripcion ? ` — ${window.Utils.escapeHtml(m.descripcion)}` : ""}
                  </td>
                  <td class="p-2.5 text-right text-rose-700">${isDeb ? window.Utils.formatMoney(m.monto, sym) : "-"}</td>
                  <td class="p-2.5 text-right text-emerald-700">${!isDeb ? window.Utils.formatMoney(m.monto, sym) : "-"}</td>
                  <td class="p-2.5 text-right font-bold">${window.Utils.formatMoney(m.saldo_acumulado, sym)}</td>
                </tr>
              `;
            }).join("")}
          </tbody>
        </table>
      </div>
    `;
  },

  runPDF() {
    const clientId = document.getElementById("rep-client")?.value || "";
    const from = document.getElementById("rep-from")?.value || "";
    const to = document.getElementById("rep-to")?.value || "";
    this.exportClientPDF(clientId || null, from, to);
  },

  runExcel() {
    const clientId = document.getElementById("rep-client")?.value || "";
    const from = document.getElementById("rep-from")?.value || "";
    const to = document.getElementById("rep-to")?.value || "";
    this.exportExcel(clientId || null, from, to);
  },

  exportClientPDF(clientId = null, dateFrom = "", dateTo = "") {
    if (!window.jspdf?.jsPDF) {
      window.Utils.toast("No se cargó la librería jsPDF.", "error");
      return;
    }
    const { jsPDF } = window.jspdf;
    const doc = new jsPDF({ orientation: "portrait", unit: "mm", format: "a4" });
    const { config, clientes } = window.AppState;
    const sym = config?.simbolo_moneda || "$";
    const negocio = config?.nombre_negocio || "Cuentas Corrientes Mayoristas";
    const st = this.buildStatementData(clientId, dateFrom, dateTo);

    // Encabezado
    doc.setFillColor(30, 58, 138);
    doc.rect(0, 0, 210, 28, "F");
    doc.setTextColor(255, 255, 255);
    doc.setFontSize(16);
    doc.setFont(undefined, "bold");
    doc.text(negocio, 14, 12);
    doc.setFontSize(10);
    doc.setFont(undefined, "normal");
    doc.text(st.client ? `ESTADO DE CUENTA CORRIENTE — ${st.client.nombre}` : "RESUMEN GENERAL DE CUENTAS CORRIENTES", 14, 19);
    doc.text(`Emitido: ${window.Utils.formatDate(window.Utils.todayISO())}  |  Período: ${dateFrom ? window.Utils.formatDate(dateFrom) : "Inicio"} a ${dateTo ? window.Utils.formatDate(dateTo) : "Hoy"}`, 14, 24.5);

    doc.setTextColor(30, 41, 59);
    let y = 35;

    if (st.client) {
      doc.setFontSize(9.5);
      doc.text(`Cliente: ${st.client.nombre}${st.client.razon_social ? " (" + st.client.razon_social + ")" : ""}`, 14, y);
      y += 5;
      if (st.client.cuit_dni || st.client.telefono) {
        doc.text(`CUIT/DNI: ${st.client.cuit_dni || "-"}   |   Teléfono: ${st.client.telefono || "-"}   |   Límite: ${Number(st.client.limite_credito) > 0 ? window.Utils.formatMoney(st.client.limite_credito, sym) : "Sin límite"}`, 14, y);
        y += 6;
      }

      const rows = [];
      if (dateFrom) {
        rows.push(["-", "Saldo anterior al período", "-", "-", window.Utils.formatMoney(st.saldoAnterior, sym)]);
      }
      st.movimientos.forEach((m) => {
        const isDeb = window.Utils.isDebit(m.tipo);
        const det = [
          window.Utils.tipoLabel(m.tipo),
          m.medio_pago ? `(${window.Utils.medioPagoLabel(m.medio_pago)})` : "",
          m.numero_comprobante ? `#${m.numero_comprobante}` : "",
          m.banco || "",
          m.descripcion || "",
        ].filter(Boolean).join(" ");
        rows.push([
          window.Utils.formatDate(m.fecha),
          det,
          isDeb ? window.Utils.formatMoney(m.monto, sym) : "-",
          !isDeb ? window.Utils.formatMoney(m.monto, sym) : "-",
          window.Utils.formatMoney(m.saldo_acumulado, sym),
        ]);
      });

      doc.autoTable({
        startY: y,
        head: [["Fecha", "Detalle / Comprobante", "Debe (+)", "Haber (-)", "Saldo"]],
        body: rows,
        styles: { fontSize: 8.5, cellPadding: 2.5 },
        headStyles: { fillColor: [37, 99, 235] },
        columnStyles: { 2: { halign: "right" }, 3: { halign: "right" }, 4: { halign: "right", fontStyle: "bold" } },
      });

      const finalY = doc.lastAutoTable.finalY + 8;
      doc.setFontSize(11);
      doc.setFont(undefined, "bold");
      doc.text(`SALDO FINAL A LA FECHA: ${window.Utils.formatMoney(st.saldoFinal, sym)}`, 14, finalY);
    } else {
      // Resumen de todos los clientes
      const summaryRows = clientes.filter((c) => c.activo !== false).map((c) => [
        c.nombre,
        c.cuit_dni || "-",
        window.Utils.formatMoney(c.total_facturado, sym),
        window.Utils.formatMoney(c.total_pagado, sym),
        Number(c.limite_credito) > 0 ? window.Utils.formatMoney(c.limite_credito, sym) : "-",
        window.Utils.formatMoney(c.saldo_actual, sym),
        c.excede_limite ? "EXCEDE LÍMITE" : c.en_mora ? `MORA ${c.dias_sin_pagar}d` : "OK",
      ]);

      doc.autoTable({
        startY: y,
        head: [["Mayorista", "CUIT/DNI", "Facturado", "Pagado", "Límite", "Saldo Actual", "Estado"]],
        body: summaryRows,
        styles: { fontSize: 8, cellPadding: 2.2 },
        headStyles: { fillColor: [37, 99, 235] },
        columnStyles: { 2: { halign: "right" }, 3: { halign: "right" }, 4: { halign: "right" }, 5: { halign: "right", fontStyle: "bold" } },
      });

      const totalDeuda = clientes.reduce((s, c) => s + Math.max(0, Number(c.saldo_actual) || 0), 0);
      doc.setFontSize(11);
      doc.setFont(undefined, "bold");
      doc.text(`DEUDA TOTAL CONSOLIDADA: ${window.Utils.formatMoney(totalDeuda, sym)}`, 14, doc.lastAutoTable.finalY + 8);
    }

    const safeName = (st.client ? st.client.nombre : "General").replace(/[^a-zA-Z0-9_-]/g, "_");
    doc.save(`Estado_Cuenta_${safeName}_${window.Utils.todayISO()}.pdf`);
    window.Utils.toast("PDF descargado correctamente.", "success");
  },

  exportExcel(clientId = null, dateFrom = "", dateTo = "") {
    if (!window.XLSX) {
      window.Utils.toast("No se cargó la librería Excel (SheetJS).", "error");
      return;
    }
    const { clientes, tiqueItems, cheques } = window.AppState;
    const st = this.buildStatementData(clientId, dateFrom, dateTo);
    const wb = window.XLSX.utils.book_new();

    // Hoja 1: Estado de Cuenta / Movimientos
    const movRows = st.movimientos.map((m) => ({
      Fecha: m.fecha,
      Cliente: m.clientes?.nombre || st.client?.nombre || "",
      Tipo: window.Utils.tipoLabel(m.tipo),
      "Medio de Pago": window.Utils.medioPagoLabel(m.medio_pago),
      Banco: m.banco || "",
      "N° Comprobante": m.numero_comprobante || "",
      Referencia: m.referencia_pago || "",
      Detalle: m.descripcion || "",
      Debe: window.Utils.isDebit(m.tipo) ? Number(m.monto) : 0,
      Haber: !window.Utils.isDebit(m.tipo) ? Number(m.monto) : 0,
      "Saldo Acumulado": Number(m.saldo_acumulado),
    }));
    const wsMovs = window.XLSX.utils.json_to_sheet(movRows.length ? movRows : [{ Info: "Sin movimientos en el rango" }]);
    window.XLSX.utils.book_append_sheet(wb, wsMovs, "Estado de Cuenta");

    // Hoja 2: Resumen Clientes
    const cliRows = (clientId ? clientes.filter((c) => String(c.id) === String(clientId)) : clientes).map((c) => ({
      Mayorista: c.nombre,
      "Razón Social": c.razon_social || "",
      "CUIT/DNI": c.cuit_dni || "",
      Teléfono: c.telefono || "",
      "Saldo Actual": Number(c.saldo_actual || 0),
      "Límite Crédito": Number(c.limite_credito || 0),
      "Excede Límite": c.excede_limite ? "SI" : "NO",
      "Días Sin Pagar": Number(c.dias_sin_pagar || 0),
      "En Mora": c.en_mora ? "SI" : "NO",
      "Total Facturado": Number(c.total_facturado || 0),
      "Total Pagado": Number(c.total_pagado || 0),
    }));
    const wsCli = window.XLSX.utils.json_to_sheet(cliRows.length ? cliRows : [{ Info: "Sin clientes" }]);
    window.XLSX.utils.book_append_sheet(wb, wsCli, "Resumen Clientes");

    // Hoja 3: Productos comprados
    const filteredItems = (tiqueItems || []).filter((it) => {
      if (clientId && String(it.cliente_id) !== String(clientId)) return false;
      const f = it.movimientos?.fecha || "";
      if (dateFrom && f < dateFrom) return false;
      if (dateTo && f > dateTo) return false;
      return true;
    });
    const prodRows = filteredItems.map((it) => ({
      Fecha: it.movimientos?.fecha || "",
      Cliente: it.clientes?.nombre || "",
      Producto: it.producto,
      Cantidad: Number(it.cantidad || 0),
      Unidad: it.unidad || "u",
      "Precio Unitario": Number(it.precio_unitario || 0),
      Subtotal: Number(it.subtotal || 0),
    }));
    const wsProd = window.XLSX.utils.json_to_sheet(prodRows.length ? prodRows : [{ Info: "Sin productos detallados" }]);
    window.XLSX.utils.book_append_sheet(wb, wsProd, "Productos Tiques");

    // Hoja 4: Cartera de Cheques
    const filteredCheques = (cheques || []).filter((ch) => !clientId || String(ch.cliente_id) === String(clientId));
    const chqRows = filteredCheques.map((ch) => ({
      Cliente: ch.clientes?.nombre || "",
      "N° Cheque": ch.numero_cheque,
      Banco: ch.banco,
      Tipo: ch.tipo_cheque,
      "Fecha Emisión": ch.fecha_emision,
      "Fecha Cobro": ch.fecha_cobro,
      Monto: Number(ch.monto || 0),
      Estado: window.Utils.chequeEstadoLabel(ch.estado),
      Titular: ch.titular || "",
      Observaciones: ch.observaciones || "",
    }));
    const wsChq = window.XLSX.utils.json_to_sheet(chqRows.length ? chqRows : [{ Info: "Sin cheques" }]);
    window.XLSX.utils.book_append_sheet(wb, wsChq, "Cartera Cheques");

    const safeName = (st.client ? st.client.nombre : "General").replace(/[^a-zA-Z0-9_-]/g, "_");
    window.XLSX.writeFile(wb, `Cuentas_Mayoristas_${safeName}_${window.Utils.todayISO()}.xlsx`);
    window.Utils.toast("Archivo Excel (.xlsx) descargado.", "success");
  },
};
