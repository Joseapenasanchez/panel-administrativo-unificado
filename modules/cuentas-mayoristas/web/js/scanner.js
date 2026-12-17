// Vista Escáner de Tiques con IA (Google Gemini) + Revisión Editable antes de Confirmar

window.ScannerView = {
  imageData: null, // { blob, base64, mimeType, filename }
  items: [],
  rawAI: null,
  isAnalyzing: false,
  isSaving: false,

  render(preselectedClientId = null) {
    const container = document.getElementById("view-scanner");
    const clientes = (window.AppState.clientes || []).filter((c) => c.activo);
    const today = window.Utils.todayISO();

    container.innerHTML = `
      <div class="space-y-6">
        <div class="flex flex-col sm:flex-row sm:items-center justify-between gap-2">
          <div>
            <h1 class="text-2xl font-bold text-slate-900">Cargar Tique con IA (Gemini)</h1>
            <p class="text-sm text-slate-500">Subí o sacá una foto del tique. La IA lee fecha, productos y montos; vos revisás/modificás todo antes de sumar a la cuenta.</p>
          </div>
          <button onclick="ScannerView.reset()" class="px-3.5 py-2 text-xs font-semibold rounded-xl border border-slate-300 bg-white hover:bg-slate-50 text-slate-700 self-start">
            🔄 Limpiar formulario
          </button>
        </div>

        <div class="grid grid-cols-1 lg:grid-cols-12 gap-6">
          <!-- Columna izquierda: Foto del tique -->
          <div class="lg:col-span-5 space-y-4">
            <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-5 space-y-4">
              <div class="text-sm font-bold text-slate-800">1. Foto del Tique / Remito</div>

              <div id="scanner-dropzone" class="border-2 border-dashed border-slate-300 hover:border-blue-400 rounded-2xl p-6 text-center transition bg-slate-50/70">
                <div class="text-4xl mb-2">🧾</div>
                <p class="text-sm font-medium text-slate-700">Subí una foto del tique o sacala con el celular</p>
                <p class="text-xs text-slate-500 mt-1">JPG, PNG, WEBP o PDF (se comprime automáticamente)</p>
                <div class="mt-4 flex flex-wrap justify-center gap-2">
                  <label class="px-4 py-2 bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold rounded-xl cursor-pointer shadow-sm">
                    📷 Sacar Foto / Elegir Imagen
                    <input type="file" id="scanner-file-camera" accept="image/*" capture="environment" class="hidden" onchange="ScannerView.onFileSelected(event)">
                  </label>
                  <label class="px-4 py-2 bg-white hover:bg-slate-100 text-slate-700 border border-slate-300 text-xs font-semibold rounded-xl cursor-pointer">
                    📁 Desde Archivo / PDF
                    <input type="file" id="scanner-file-picker" accept="image/*,application/pdf" class="hidden" onchange="ScannerView.onFileSelected(event)">
                  </label>
                </div>
              </div>

              <div id="scanner-preview-box" class="hidden space-y-3">
                <div class="relative rounded-xl overflow-hidden border border-slate-200 bg-slate-900">
                  <img id="scanner-preview-img" class="w-full max-h-96 object-contain mx-auto cursor-zoom-in" onclick="ScannerView.zoomPreview()" alt="Vista previa del tique">
                  <div id="scanner-preview-pdf" class="hidden p-8 text-center text-white text-sm">📄 Archivo PDF cargado</div>
                </div>
                <button id="btn-run-ai" onclick="ScannerView.analyzeWithAI()" class="w-full py-3 bg-gradient-to-r from-blue-600 to-indigo-600 hover:from-blue-700 hover:to-indigo-700 text-white rounded-xl font-bold text-sm shadow-md flex items-center justify-center gap-2 transition">
                  <span>✨</span> Leer tique automáticamente con IA
                </button>
                <div id="scanner-ai-status" class="hidden text-xs rounded-xl p-3"></div>
              </div>
            </div>
          </div>

          <!-- Columna derecha: Formulario editable y confirmación -->
          <div class="lg:col-span-7 space-y-4">
            <div class="bg-white rounded-2xl border border-slate-200 shadow-sm p-5 space-y-4">
              <div class="flex items-center justify-between">
                <div class="text-sm font-bold text-slate-800">2. Revisar, Modificar y Confirmar</div>
                <span class="text-xs text-slate-500">Podés editar cualquier dato antes de guardar</span>
              </div>

              <!-- Vista previa exacta del saldo resultante (toma en cuenta saldo a favor y límite) -->
              <div id="scanner-balance-preview" class="hidden rounded-xl border p-3.5 text-xs"></div>

              <div class="grid grid-cols-1 sm:grid-cols-2 gap-4">
                <div class="sm:col-span-2">
                  <div class="flex items-center justify-between mb-1">
                    <label class="text-xs font-semibold text-slate-700">Cliente Mayorista *</label>
                    <button type="button" onclick="ClientsView.openClientModal(null, (c) => ScannerView.selectNewClient(c))" class="text-xs font-semibold text-blue-600 hover:underline">+ Nuevo cliente</button>
                  </div>
                  <select id="scanner-client" onchange="ScannerView.updateLimitWarning()" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl bg-white focus:ring-2 focus:ring-blue-500 outline-none">
                    <option value="">-- Seleccionar cliente --</option>
                    ${clientes.map((c) => {
                      const s = Number(c.saldo_actual || 0);
                      const sym = window.AppState.config?.simbolo_moneda || "$";
                      const saldoTxt = s < 0
                        ? `A favor: ${window.Utils.formatMoney(Math.abs(s), sym)}`
                        : s === 0
                          ? `Saldo: ${window.Utils.formatMoney(0, sym)}`
                          : `Debe: ${window.Utils.formatMoney(s, sym)}`;
                      return `<option value="${c.id}" ${String(preselectedClientId) === String(c.id) ? "selected" : ""}>${window.Utils.escapeHtml(c.nombre)} (${saldoTxt})</option>`;
                    }).join("")}
                  </select>
                </div>

                <div>
                  <label class="block text-xs font-semibold text-slate-700 mb-1">Fecha del Tique *</label>
                  <input type="date" id="scanner-fecha" value="${today}" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl focus:ring-2 focus:ring-blue-500 outline-none">
                </div>

                <div>
                  <label class="block text-xs font-semibold text-slate-700 mb-1">N° de Tique / Comprobante</label>
                  <input type="text" id="scanner-nro" placeholder="Ej: 0001-0004582" class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl focus:ring-2 focus:ring-blue-500 outline-none">
                </div>
              </div>

              <!-- Tabla editable de productos -->
              <div>
                <div class="flex items-center justify-between mb-2">
                  <label class="text-xs font-semibold text-slate-700">Detalle de Productos del Tique</label>
                  <button type="button" onclick="ScannerView.addEmptyItem()" class="px-2.5 py-1 text-xs font-semibold rounded-lg bg-blue-50 text-blue-700 hover:bg-blue-100">+ Agregar ítem</button>
                </div>
                <div class="overflow-x-auto border border-slate-200 rounded-xl">
                  <table class="w-full text-xs">
                    <thead class="bg-slate-50 text-slate-600 uppercase">
                      <tr>
                        <th class="p-2 text-left">Producto</th>
                        <th class="p-2 text-right w-20">Cant.</th>
                        <th class="p-2 text-left w-16">Unid.</th>
                        <th class="p-2 text-right w-28">P. Unit.</th>
                        <th class="p-2 text-right w-28">Subtotal</th>
                        <th class="p-2 w-8"></th>
                      </tr>
                    </thead>
                    <tbody id="scanner-items-tbody" class="divide-y divide-slate-100"></tbody>
                  </table>
                </div>
              </div>

              <div class="grid grid-cols-1 sm:grid-cols-2 gap-4 items-end">
                <div>
                  <label class="block text-xs font-semibold text-slate-700 mb-1">Observaciones / Notas</label>
                  <input type="text" id="scanner-desc" placeholder="Ej: Entrega en depósito, descuento aplicado..." class="w-full px-3 py-2.5 text-sm border border-slate-300 rounded-xl focus:ring-2 focus:ring-blue-500 outline-none">
                </div>

                <div>
                  <label class="block text-xs font-semibold text-slate-700 mb-1">Monto Total a Sumar a Cuenta *</label>
                  <div class="relative">
                    <span class="absolute left-3 top-2.5 text-slate-500 font-bold">${window.AppState.config?.simbolo_moneda || "$"}</span>
                    <input type="number" step="0.01" min="0" id="scanner-total" oninput="ScannerView.updateLimitWarning()" placeholder="0.00" class="w-full pl-8 pr-3 py-2.5 text-base font-bold text-slate-900 border-2 border-blue-300 rounded-xl focus:ring-2 focus:ring-blue-500 outline-none">
                  </div>
                </div>
              </div>

              <div class="pt-2 flex flex-col sm:flex-row gap-3">
                <button id="btn-confirm-ticket" onclick="ScannerView.confirmAndSave()" class="flex-1 py-3 bg-emerald-600 hover:bg-emerald-700 text-white rounded-xl font-bold text-sm shadow-md transition">
                  ✅ Confirmar y Sumar a la Cuenta Corriente
                </button>
              </div>
            </div>
          </div>
        </div>
      </div>
    `;

    this.items = [{ producto: "", cantidad: 1, unidad: "u", precio_unitario: 0, subtotal: 0 }];
    this.imageData = null;
    this.rawAI = null;
    this.renderItemsTable();
    this.updateLimitWarning();
  },

  reset() {
    this.render();
  },

  async onFileSelected(event) {
    const file = event.target.files?.[0];
    if (!file) return;
    try {
      const compressed = await window.Utils.compressImage(file);
      this.imageData = compressed;
      document.getElementById("scanner-preview-box").classList.remove("hidden");
      const img = document.getElementById("scanner-preview-img");
      const pdfBox = document.getElementById("scanner-preview-pdf");
      if (compressed.mimeType === "application/pdf") {
        img.classList.add("hidden");
        pdfBox.classList.remove("hidden");
      } else {
        pdfBox.classList.add("hidden");
        img.classList.remove("hidden");
        img.src = compressed.base64;
      }
      window.Utils.toast("Imagen lista. Tocá 'Leer tique con IA' para extraer los datos.", "info");
    } catch (err) {
      window.Utils.toast("No se pudo leer el archivo seleccionado: " + err.message, "error");
    }
  },

  zoomPreview() {
    if (!this.imageData?.base64) return;
    window.App.openImageLightbox(this.imageData.base64, "Vista previa del tique");
  },

  async analyzeWithAI() {
    if (!this.imageData) {
      window.Utils.toast("Primero subí o sacá una foto del tique.", "warning");
      return;
    }
    if (this.isAnalyzing) return;
    this.isAnalyzing = true;

    const btn = document.getElementById("btn-run-ai");
    const statusBox = document.getElementById("scanner-ai-status");
    btn.disabled = true;
    btn.innerHTML = `<span class="animate-spin inline-block">⏳</span> Analizando tique con Google Gemini...`;
    statusBox.className = "text-xs rounded-xl p-3 bg-blue-50 text-blue-800 border border-blue-200";
    statusBox.textContent = "Leyendo productos, fecha, cantidades y montos...";
    statusBox.classList.remove("hidden");

    try {
      const result = await window.Api.parseTicketWithAI(this.imageData.base64, this.imageData.mimeType);
      this.rawAI = result;

      if (result.fecha) document.getElementById("scanner-fecha").value = result.fecha;
      if (result.numero_comprobante) document.getElementById("scanner-nro").value = result.numero_comprobante;
      if (result.observaciones) document.getElementById("scanner-desc").value = result.observaciones;

      if (Array.isArray(result.items) && result.items.length > 0) {
        this.items = result.items.map((it) => ({
          producto: it.producto || "",
          cantidad: Number(it.cantidad) || 1,
          unidad: it.unidad || "u",
          precio_unitario: Number(it.precio_unitario) || 0,
          subtotal: Number(it.subtotal) || 0,
        }));
      } else {
        this.items = [];
      }
      this.renderItemsTable();

      if (Number(result.total) > 0) {
        document.getElementById("scanner-total").value = Number(result.total).toFixed(2);
      } else {
        this.recalcTotalFromItems();
      }

      // Intentar preseleccionar cliente activo con coincidencia exacta o más específica
      if (result.cliente_sugerido && !document.getElementById("scanner-client").value) {
        const sug = window.Utils.normalizeProduct(result.cliente_sugerido);
        const activos = (window.AppState.clientes || []).filter((c) => c.activo !== false);
        let match = activos.find((c) => window.Utils.normalizeProduct(c.nombre) === sug);
        if (!match) {
          const candidates = activos
            .filter((c) => {
              const n = window.Utils.normalizeProduct(c.nombre);
              const rs = window.Utils.normalizeProduct(c.razon_social || "");
              return (n && (n.includes(sug) || sug.includes(n))) || (rs && (rs.includes(sug) || sug.includes(rs)));
            })
            .sort((a, b) => b.nombre.length - a.nombre.length);
          match = candidates[0] || null;
        }
        if (match) {
          document.getElementById("scanner-client").value = String(match.id);
        }
      }

      this.updateLimitWarning();

      statusBox.className = "text-xs rounded-xl p-3 bg-emerald-50 text-emerald-800 border border-emerald-200";
      statusBox.innerHTML = `✅ <b>Lectura completada</b> (${result.model_used || "Gemini"}): se detectaron <b>${this.items.length}</b> ítems por <b>${window.Utils.formatMoney(result.total || 0, window.AppState.config?.simbolo_moneda || "$")}</b>.${result.cliente_sugerido ? ` Cliente detectado en tique: <i>${window.Utils.escapeHtml(result.cliente_sugerido)}</i>.` : ""} Revisá los datos y confirmá.`;
      window.Utils.toast("¡Tique leído por IA! Revisá y confirmá.", "success");
    } catch (err) {
      statusBox.className = "text-xs rounded-xl p-3 bg-rose-50 text-rose-800 border border-rose-200";
      statusBox.innerHTML = `❌ ${window.Utils.escapeHtml(err.message)} ${err.code === "MISSING_GEMINI_KEY" ? '<button onclick="App.navigate(\'settings\')" class="underline font-bold ml-1">Ir a Configuración</button>' : ""}`;
      window.Utils.toast(err.message, "error");
    } finally {
      this.isAnalyzing = false;
      btn.disabled = false;
      btn.innerHTML = `<span>✨</span> Volver a leer con IA`;
    }
  },

  renderItemsTable() {
    const tbody = document.getElementById("scanner-items-tbody");
    if (!tbody) return;
    if (this.items.length === 0) {
      tbody.innerHTML = `<tr><td colspan="6" class="p-4 text-center text-slate-400">Sin ítems detallados. Podés agregar filas o cargar solo el monto total abajo.</td></tr>`;
      return;
    }

    tbody.innerHTML = this.items
      .map(
        (it, i) => `
      <tr>
        <td class="p-1.5">
          <input type="text" value="${window.Utils.escapeHtml(it.producto)}" oninput="ScannerView.updateItem(${i}, 'producto', this.value)" placeholder="Nombre del producto" class="w-full px-2 py-1.5 border border-slate-200 rounded-lg focus:border-blue-500 outline-none">
        </td>
        <td class="p-1.5">
          <input type="number" step="0.001" min="0.001" value="${it.cantidad}" oninput="ScannerView.updateItem(${i}, 'cantidad', this.value)" class="w-full px-2 py-1.5 text-right border border-slate-200 rounded-lg focus:border-blue-500 outline-none">
        </td>
        <td class="p-1.5">
          <input type="text" value="${window.Utils.escapeHtml(it.unidad)}" oninput="ScannerView.updateItem(${i}, 'unidad', this.value)" class="w-full px-2 py-1.5 border border-slate-200 rounded-lg focus:border-blue-500 outline-none">
        </td>
        <td class="p-1.5">
          <input type="number" step="0.01" min="0" value="${it.precio_unitario}" oninput="ScannerView.updateItem(${i}, 'precio_unitario', this.value)" class="w-full px-2 py-1.5 text-right border border-slate-200 rounded-lg focus:border-blue-500 outline-none">
        </td>
        <td class="p-1.5">
          <input type="number" step="0.01" min="0" value="${it.subtotal}" oninput="ScannerView.updateItem(${i}, 'subtotal', this.value)" class="w-full px-2 py-1.5 text-right font-semibold border border-slate-200 rounded-lg focus:border-blue-500 outline-none">
        </td>
        <td class="p-1.5 text-center">
          <button type="button" onclick="ScannerView.removeItem(${i})" class="text-rose-500 hover:text-rose-700 font-bold px-1" title="Eliminar fila">✕</button>
        </td>
      </tr>
    `
      )
      .join("");
  },

  addEmptyItem() {
    this.items.push({ producto: "", cantidad: 1, unidad: "u", precio_unitario: 0, subtotal: 0 });
    this.renderItemsTable();
  },

  removeItem(index) {
    this.items.splice(index, 1);
    this.renderItemsTable();
    this.recalcTotalFromItems();
  },

  updateItem(index, field, rawVal) {
    const it = this.items[index];
    if (!it) return;
    if (field === "producto" || field === "unidad") {
      it[field] = rawVal;
      return;
    }
    const val = Number(rawVal) || 0;
    it[field] = val;
    if (field === "cantidad" || field === "precio_unitario") {
      it.subtotal = Number((it.cantidad * it.precio_unitario).toFixed(2));
      const row = document.getElementById("scanner-items-tbody")?.children[index];
      const subInput = row?.querySelectorAll("input")[4];
      if (subInput) subInput.value = it.subtotal;
    }
    this.recalcTotalFromItems();
  },

  recalcTotalFromItems() {
    const sum = this.items.reduce((acc, it) => acc + (Number(it.subtotal) || 0), 0);
    if (sum > 0) {
      document.getElementById("scanner-total").value = sum.toFixed(2);
    }
    this.updateLimitWarning();
  },

  updateLimitWarning() {
    const box = document.getElementById("scanner-balance-preview");
    if (!box) return;
    const clientId = document.getElementById("scanner-client")?.value;
    const total = Number(document.getElementById("scanner-total")?.value) || 0;
    const client = (window.AppState.clientes || []).find((c) => String(c.id) === String(clientId));
    const sym = window.AppState.config?.simbolo_moneda || "$";

    if (!client) {
      box.classList.add("hidden");
      return;
    }

    const saldoActual = Number(Number(client.saldo_actual || 0).toFixed(2));
    const nuevoSaldo = Number((saldoActual + total).toFixed(2));
    const limite = Number(client.limite_credito || 0);

    const fmtSaldo = (v) => {
      if (v < 0) return `<b class="text-emerald-700">${window.Utils.formatMoney(Math.abs(v), sym)} A FAVOR</b>`;
      if (v === 0) return `<b class="text-emerald-700">${window.Utils.formatMoney(0, sym)} (Saldado)</b>`;
      return `<b class="text-slate-900">${window.Utils.formatMoney(v, sym)}</b>`;
    };

    if (limite > 0 && nuevoSaldo > limite) {
      const exceso = Number((nuevoSaldo - limite).toFixed(2));
      box.className = "rounded-xl border border-rose-300 bg-rose-50 p-3.5 text-rose-900 text-xs";
      box.innerHTML = `
        <div class="flex items-start gap-2">
          <span class="text-base">⚠️</span>
          <div>
            <b>Alerta de Límite de Crédito (no bloquea la carga):</b><br>
            Saldo actual: ${fmtSaldo(saldoActual)} + Tique: <b>${window.Utils.formatMoney(total, sym)}</b> → Nuevo saldo: <b>${window.Utils.formatMoney(nuevoSaldo, sym)}</b> (supera límite de ${window.Utils.formatMoney(limite, sym)} por ${window.Utils.formatMoney(exceso, sym)}).
          </div>
        </div>
      `;
      box.classList.remove("hidden");
      return;
    }

    if (saldoActual < 0) {
      box.className = "rounded-xl border border-emerald-300 bg-emerald-50 p-3.5 text-emerald-900 text-xs";
      const detalle = total <= 0
        ? `Este cliente tiene ${fmtSaldo(saldoActual)}. Al cargar un remito, se descontará automáticamente de su saldo a favor.`
        : nuevoSaldo < 0
          ? `Se descuenta automáticamente de su saldo a favor (${window.Utils.formatMoney(Math.abs(saldoActual), sym)}). Seguirá con ${fmtSaldo(nuevoSaldo)}.`
          : nuevoSaldo === 0
            ? `Cubre exactamente el saldo a favor de ${window.Utils.formatMoney(Math.abs(saldoActual), sym)}. La cuenta queda en ${fmtSaldo(0)}.`
            : `Se absorbe todo el saldo a favor (${window.Utils.formatMoney(Math.abs(saldoActual), sym)}) y queda un saldo pendiente exacto de <b>${window.Utils.formatMoney(nuevoSaldo, sym)}</b>.`;
      box.innerHTML = `
        <div class="flex items-start gap-2">
          <span class="text-base">💰</span>
          <div><b>Saldo a favor aplicado automáticamente:</b><br>${detalle}</div>
        </div>
      `;
      box.classList.remove("hidden");
      return;
    }

    if (total > 0) {
      box.className = "rounded-xl border border-blue-200 bg-blue-50/70 p-3 text-blue-900 text-xs";
      box.innerHTML = `📊 Saldo actual: ${fmtSaldo(saldoActual)} + Tique: <b>${window.Utils.formatMoney(total, sym)}</b> → Nuevo saldo exacto: ${fmtSaldo(nuevoSaldo)}`;
      box.classList.remove("hidden");
    } else {
      box.classList.add("hidden");
    }
  },

  async selectNewClient(newClient) {
    await window.App.refreshData();
    this.render(newClient.id);
  },

  async confirmAndSave() {
    if (this.isSaving) return;
    const clientId = Number(document.getElementById("scanner-client")?.value);
    const fecha = document.getElementById("scanner-fecha")?.value;
    const numero = document.getElementById("scanner-nro")?.value?.trim();
    const desc = document.getElementById("scanner-desc")?.value?.trim();
    const total = Number(document.getElementById("scanner-total")?.value);

    if (!clientId) {
      window.Utils.toast("Seleccioná un cliente mayorista.", "warning");
      return;
    }
    if (!fecha) {
      window.Utils.toast("Indicá la fecha del tique.", "warning");
      return;
    }
    if (!total || total <= 0) {
      window.Utils.toast("El monto total debe ser mayor a cero.", "warning");
      return;
    }

    this.isSaving = true;
    const btn = document.getElementById("btn-confirm-ticket");
    btn.disabled = true;
    btn.textContent = "⏳ Guardando tique y actualizando saldo...";

    try {
      let comprobantePath = null;
      if (this.imageData?.blob) {
        comprobantePath = await window.Api.uploadComprobante(this.imageData.blob, "tiques", this.imageData.filename);
      }

      const validItems = this.items.filter((it) => String(it.producto || "").trim().length > 0);
      await window.Api.createTique({
        cliente_id: clientId,
        fecha,
        monto: total,
        numero_comprobante: numero,
        descripcion: desc,
        comprobante_path: comprobantePath,
        ia_raw_json: this.rawAI,
        items: validItems,
      });

      await window.App.refreshData();
      const updatedClient = window.AppState.clientes.find((c) => c.id === clientId);
      const sym = window.AppState.config?.simbolo_moneda || "$";

      if (updatedClient?.excede_limite) {
        window.Utils.toast(
          `Tique guardado. ⚠️ ${updatedClient.nombre} excedió su límite (${window.Utils.formatMoney(updatedClient.saldo_actual, sym)} / ${window.Utils.formatMoney(updatedClient.limite_credito, sym)}).`,
          "warning"
        );
        window.App.notifyBrowser(
          "Límite de Crédito Excedido",
          `${updatedClient.nombre} debe ${window.Utils.formatMoney(updatedClient.saldo_actual, sym)} (límite ${window.Utils.formatMoney(updatedClient.limite_credito, sym)})`
        );
      } else {
        window.Utils.toast("¡Tique confirmado y sumado a la cuenta corriente!", "success");
      }

      this.render();
    } catch (err) {
      window.Utils.toast("Error al guardar el tique: " + err.message, "error");
    } finally {
      this.isSaving = false;
      if (btn) {
        btn.disabled = false;
        btn.textContent = "✅ Confirmar y Sumar a la Cuenta Corriente";
      }
    }
  },
};
