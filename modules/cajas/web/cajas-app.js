// ============================================================================
// MIGNANI — Módulo Administrativo "Cajas y Punto de Venta" (Panel Unificado)
// Monitor en tiempo real de cajas abiertas/cerradas, Arqueadora, Cajeros y Faltantes,
// Artículos con precios por sucursal, Promociones automáticas y Carteles Góndola 75mm.
// ============================================================================
(function () {
  const fmtAr = new Intl.NumberFormat('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const SECTORES = ['Carne', 'Fiambre', 'Verduras', 'Panadería', 'Almacén'];

  window.CajasApp = {
    db: null,
    pcSettings: {},
    printers: ['SIMULADOR_VIRTUAL'],
    revision: 0,
    currentMod: 'cajas',
    artSearch: '',
    artSector: 'TODOS',
    artTab: 'matriz',
    artLabelSucId: '',
    cajasFilter: 'TODAS',
    cajasSucFilter: 'TODAS',
    cajasCajeroFilter: '',
    secTab: 'auditoria',
    arcaOnline: true,
    arcaColaPendientes: 0,
    cloudOnline: true,
    currentA4Payload: null,

    fmtMoney(n) { return '$ ' + fmtAr.format(Number(n) || 0); },
    esc(s) {
      return String(s == null ? '' : s)
        .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    },

    getAdminActorName() {
      const u = window.SuiteContext && window.SuiteContext.user;
      return (u && (u.nombre_completo || u.username)) || 'Administración Central';
    },

    toast(msg, ok = true) {
      const box = document.getElementById('adm-toast');
      if (!box) return;
      const el = document.createElement('div');
      el.className = `px-4 py-2.5 rounded shadow-xl text-xs font-bold border-l-4 ${ok ? 'bg-zinc-900 border-emerald-500 text-white' : 'bg-red-800 border-white text-white'}`;
      el.textContent = msg;
      box.appendChild(el);
      setTimeout(() => el.remove(), 2700);
    },

    async api(path, body = null) {
      const opts = body !== null
        ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
        : { method: 'GET' };
      const res = await fetch(path, opts);
      const data = await res.json();
      if (data && data.ok === false) throw new Error(data.error || 'Error');
      return data;
    },

    async init() {
      if (window.SuiteContext && typeof window.SuiteContext.ensureUser === 'function') {
        try { await window.SuiteContext.ensureUser(); } catch (e) {}
      }
      await this.reload();
      this.nav('cajas');
      setInterval(() => this.poll(), 2500);
    },

    async syncCloudNow() {
      try {
        await this.api('/api/cloud/sync-now', {});
        await this.reload();
        this.render();
        this.toast('Datos de cajas y sucursales sincronizados con la base unificada');
      } catch (err) {
        this.toast(err.message, false);
      }
    },

    getPendingArqueosCount() {
      return ((this.db && this.db.cierresCaja) || []).filter(c => (c.estadoArqueo || 'PENDIENTE_REVISION') !== 'ARQUEADA').length;
    },

    getOpenCajasList() {
      const map = (this.db && this.db.cajasAbiertas) || {};
      const out = [];
      const seenTurnos = new Set();
      Object.keys(map).forEach(k => {
        const c = map[k];
        if (!c || typeof c !== 'object') return;
        const tId = c.turnoId || k;
        if (seenTurnos.has(tId)) return;
        seenTurnos.add(tId);
        out.push(c);
      });
      return out;
    },

    updateTopNav() {
      const pendArq = this.getPendingArqueosCount();
      const topBadge = document.getElementById('adm-top-cajas-badge');
      if (topBadge) {
        topBadge.textContent = pendArq;
        topBadge.classList.toggle('hidden', pendArq === 0);
      }
      const bp = document.getElementById('adm-badge-prints');
      if (bp) bp.textContent = ((this.db && this.db.impresiones) || []).length;

      const cloudPill = document.getElementById('cajas-cloud-pill');
      if (cloudPill) {
        cloudPill.textContent = this.cloudOnline ? 'BD Unificada Activa' : 'Modo Local';
        cloudPill.className = this.cloudOnline
          ? 'px-2 py-0.5 rounded bg-emerald-950 border border-emerald-700 text-emerald-300 text-[10px] font-bold uppercase'
          : 'px-2 py-0.5 rounded bg-amber-400 text-black text-[10px] font-bold uppercase';
      }

      ['cajas', 'articulos', 'seguridad'].forEach(id => {
        const btn = document.getElementById('tab-btn-' + id);
        if (!btn) return;
        const active = this.currentMod === id;
        btn.className = `px-3 py-1.5 rounded text-xs font-bold cursor-pointer flex items-center gap-1.5 ${active ? 'btn-mignani' : 'text-zinc-300 hover:bg-zinc-800 hover:text-white'}`;
      });
    },

    async poll() {
      try {
        const p = await this.api('/api/ping');
        if (p.revision && p.revision !== this.revision) {
          const activeEl = document.activeElement;
          const activeTag = activeEl ? activeEl.tagName : '';
          const modalOpen = !document.getElementById('adm-modal-overlay').classList.contains('hidden');
          const a4Open = !document.getElementById('adm-a4-overlay').classList.contains('hidden');
          const typingInput = (activeTag === 'INPUT' || activeTag === 'TEXTAREA' || activeTag === 'SELECT');
          await this.reload();
          if (!modalOpen && !a4Open && !typingInput) {
            this.render();
          }
        }
      } catch (e) {}
    },

    async reload() {
      const boot = await this.api('/api/bootstrap');
      this.db = boot.db;
      this.pcSettings = boot.pcSettings || {};
      this.printers = boot.printers || ['SIMULADOR_VIRTUAL'];
      this.revision = boot.db.revision || 1;
      this.arcaOnline = boot.arcaOnline !== false;
      this.arcaColaPendientes = Number(boot.arcaColaPendientes) || 0;
      this.cloudOnline = boot.cloudOnline !== false;
      if (!this.artLabelSucId) {
        const rb = this.getRetailBranches();
        if (rb.length > 0) this.artLabelSucId = rb[0].id;
      }
      this.updateTopNav();
    },

    openModal(title, html, maxW = 'max-w-xl') {
      document.getElementById('adm-modal-title').textContent = title;
      document.getElementById('adm-modal-body').innerHTML = html;
      document.getElementById('adm-modal-card').className = `w-full ${maxW} bg-white rounded-md shadow-2xl border border-zinc-300 overflow-hidden max-h-[94vh] flex flex-col`;
      document.getElementById('adm-modal-overlay').classList.remove('hidden');
    },

    closeModal() {
      document.getElementById('adm-modal-overlay').classList.add('hidden');
      document.getElementById('adm-modal-body').innerHTML = '';
    },

    nav(mod) {
      this.currentMod = mod;
      this.updateTopNav();
      this.render();
    },

    getRetailBranches() {
      return ((this.db && this.db.sucursales) || []).filter(s => s.activa !== false && !s.esProduccion);
    },

    isWarningAudit(accion) {
      return /INTENTO_|RECHAZADA|BLOQUEADO|ANULA|NOTA_DE_CREDITO|CANCELADO|PAUSA|EN_CONTRA/.test(String(accion || ''));
    },

    render() {
      const box = document.getElementById('adm-content');
      if (!box || !this.db) return;
      if (this.currentMod === 'cajas') this.renderCajasArqueo(box);
      else if (this.currentMod === 'articulos') this.renderArticulos(box);
      else if (this.currentMod === 'seguridad') this.renderSeguridad(box);

      if (window.SuiteContext && typeof window.SuiteContext.applyReadOnlyGuard === 'function') {
        window.SuiteContext.applyReadOnlyGuard('cajas');
      }
    },

    computeLiveCajaStats(caja) {
      const turnoId = caja.turnoId;
      const allTurnSales = (this.db.ventas || []).filter(v => v.turnoId === turnoId);
      const ventas = allTurnSales.filter(v => v.estado === 'ACTIVA');
      const anuladas = allTurnSales.filter(v => v.estado !== 'ACTIVA');
      const vMostrador = ventas.filter(v => !v.esDelivery);
      const vDelivery = ventas.filter(v => v.esDelivery);
      const allMovsSource = this.db.movimientosCajaSucursal || this.db.movimientosCaja || [];
      const movs = allMovsSource.filter(m => m.turnoId === turnoId);
      const retiros = movs.filter(m => m.tipo === 'RETIRO_TESORERIA');
      const egresos = movs.filter(m => m.tipo !== 'RETIRO_TESORERIA' && m.grupo !== 'COBRO_CTACTE');

      let efvoVentas = 0, tarjVentas = 0, transfVentas = 0, ctaCteVentas = 0;
      vMostrador.forEach(v => {
        (v.pagos || []).forEach(p => {
          const m = String(p.metodo || '').toUpperInvariant ? String(p.metodo || '').toUpperCase() : String(p.metodo || '').toUpperCase();
          const imp = Number(p.monto) || 0;
          if (m === 'EFECTIVO') efvoVentas += imp;
          else if (m === 'TARJETA' || m === 'DEBITO' || m === 'CREDITO') tarjVentas += imp;
          else if (m === 'TRANSFERENCIA' || m === 'QR') transfVentas += imp;
          else if (m === 'CUENTA_CORRIENTE') ctaCteVentas += imp;
        });
      });

      const totRetiros = retiros.reduce((a, r) => a + (Number(r.monto) || 0), 0);
      const egrEfvo = egresos.filter(e => e.afectaEfectivo !== false).reduce((a, e) => a + (Number(e.monto) || 0), 0);
      const totEgresos = egresos.reduce((a, e) => a + (Number(e.monto) || 0), 0);
      const cobrosCtaEfvo = movs.filter(m => m.grupo === 'COBRO_CTACTE' && m.afectaEfectivo).reduce((a, c) => a + (Number(c.monto) || 0), 0);

      const fondoIni = Number(caja.fondoInicial) || 0;
      const efvoEsperado = fondoIni + efvoVentas + cobrosCtaEfvo - totRetiros - egrEfvo;

      return {
        ventasCount: vMostrador.length,
        totalMostrador: vMostrador.reduce((a, v) => a + (Number(v.total) || 0), 0),
        totalDelivery: vDelivery.reduce((a, v) => a + (Number(v.total) || 0), 0),
        deliveryCount: vDelivery.length,
        efvoVentas, tarjVentas, transfVentas, ctaCteVentas, cobrosCtaEfvo,
        totRetiros, retirosCount: retiros.length,
        totEgresos, egrEfvo, egresosCount: egresos.length,
        efvoEsperado,
        ventasList: vMostrador,
        anuladasList: anuladas,
        deliveryList: vDelivery,
        retirosList: retiros,
        egresosList: egresos
      };
    },

    renderArqueoBadge(c) {
      const est = c.estadoArqueo || 'PENDIENTE_REVISION';
      if (est !== 'ARQUEADA') {
        return `<span class="px-2 py-0.5 rounded bg-amber-100 text-amber-900 border border-amber-300 text-[10px] font-bold uppercase">Pendiente Revisión</span>`;
      }
      const res = c.resultadoArqueo || 'CONTROLADA';
      if (res === 'CONTROLADA') {
        return `<span class="px-2 py-0.5 rounded bg-emerald-100 text-emerald-900 border border-emerald-300 text-[10px] font-bold uppercase">Arqueada · Controlada</span>`;
      }
      if (res === 'A_FAVOR') {
        return `<span class="px-2 py-0.5 rounded bg-sky-100 text-sky-900 border border-sky-300 text-[10px] font-bold uppercase">Arqueada · A Favor</span>`;
      }
      return `<span class="px-2 py-0.5 rounded bg-red-100 text-red-900 border border-red-300 text-[10px] font-bold uppercase">Arqueada · En Contra</span>`;
    },

    // =========================================================================
    // 1. MONITOR DE CAJAS ABIERTAS / CERRADAS, ARQUEADORA Y FALTANTES DE CAJEROS
    // =========================================================================
    renderCajasArqueo(box) {
      const branches = this.getRetailBranches();
      const openList = this.getOpenCajasList();
      const allCierres = this.db.cierresCaja || [];
      const today = new Date().toISOString().slice(0, 10);

      const pendCount = allCierres.filter(c => (c.estadoArqueo || 'PENDIENTE_REVISION') !== 'ARQUEADA').length;
      const arqCount = allCierres.filter(c => c.estadoArqueo === 'ARQUEADA').length;

      const filteredCierres = allCierres.filter(c => {
        if (this.cajasSucFilter !== 'TODAS' && c.sucursalId !== this.cajasSucFilter) return false;
        if (this.cajasCajeroFilter && c.cajero !== this.cajasCajeroFilter) return false;
        const isArq = c.estadoArqueo === 'ARQUEADA';
        if (this.cajasFilter === 'PENDIENTES' && isArq) return false;
        if (this.cajasFilter === 'ARQUEADAS' && !isArq) return false;
        return true;
      });

      const cajeroMap = {};
      (this.db.usuarios || []).filter(u => u.activo !== false).forEach(u => {
        cajeroMap[u.nombre] = {
          nombre: u.nombre, rol: u.rol, cierres: 0, arqueadas: 0, pendientes: 0,
          controladas: 0, vecesFaltante: 0, totalFaltante: 0, totalSobrante: 0, balanceNeto: 0
        };
      });
      allCierres.forEach(c => {
        const nom = c.cajero || 'Sin Nombre';
        if (!cajeroMap[nom]) {
          cajeroMap[nom] = {
            nombre: nom, rol: 'CAJERO', cierres: 0, arqueadas: 0, pendientes: 0,
            controladas: 0, vecesFaltante: 0, totalFaltante: 0, totalSobrante: 0, balanceNeto: 0
          };
        }
        const row = cajeroMap[nom];
        row.cierres++;
        if (c.estadoArqueo === 'ARQUEADA') row.arqueadas++;
        else row.pendientes++;

        const dif = Number(c.diferencia) || 0;
        if (Math.abs(dif) <= 0.01) row.controladas++;
        else if (dif < -0.01) {
          row.vecesFaltante++;
          row.totalFaltante += Math.abs(dif);
        } else {
          row.totalSobrante += dif;
        }
        row.balanceNeto += dif;
      });
      const cajerosRanking = Object.values(cajeroMap)
        .filter(r => r.cierres > 0 || r.rol === 'CAJERO')
        .sort((a, b) => b.totalFaltante - a.totalFaltante || b.cierres - a.cierres);

      const ventasHoy = (this.db.ventas || []).filter(v => v.estado === 'ACTIVA' && !v.esDelivery && v.fecha === today);
      const totVendidoHoy = ventasHoy.reduce((a, v) => a + (Number(v.total) || 0), 0);

      box.innerHTML = `
        <div class="max-w-7xl mx-auto space-y-5">
          <!-- KPIs RÁPIDOS DE CAJAS -->
          <div class="grid grid-cols-2 lg:grid-cols-4 gap-3">
            <div class="bg-zinc-900 text-white p-4 rounded border-l-4 border-red-700">
              <div class="text-[11px] font-bold uppercase text-zinc-400">Cajas Abiertas Ahora</div>
              <div class="mono text-2xl font-bold mt-1 text-emerald-400">${openList.length}</div>
              <div class="text-[11px] text-zinc-400 mt-0.5">En ${branches.length} sucursales activas</div>
            </div>
            <div class="bg-white p-4 rounded border-2 ${pendCount > 0 ? 'border-amber-400 bg-amber-50/40' : 'border-zinc-300'}">
              <div class="text-[11px] font-bold uppercase text-zinc-600">Cajas Cerradas por Arquear</div>
              <div class="mono text-2xl font-bold mt-1 ${pendCount > 0 ? 'text-amber-800' : 'text-emerald-700'}">${pendCount}</div>
              <div class="text-[11px] text-zinc-500 mt-0.5">${arqCount} caja(s) ya arqueadas</div>
            </div>
            <div class="bg-white p-4 rounded border border-zinc-300">
              <div class="text-[11px] font-bold uppercase text-zinc-500">Facturación POS Hoy</div>
              <div class="mono text-2xl font-bold text-zinc-900 mt-1">${this.fmtMoney(totVendidoHoy)}</div>
              <div class="text-[11px] text-zinc-500 mt-0.5">${ventasHoy.length} tickets emitidos hoy</div>
            </div>
            <div class="bg-white p-4 rounded border border-zinc-300">
              <div class="text-[11px] font-bold uppercase text-zinc-500">Estado Conexión ARCA</div>
              <div class="text-sm font-bold mt-1.5 ${this.arcaOnline ? 'text-emerald-700' : 'text-amber-700'}">${this.arcaOnline ? 'ARCA EN LÍNEA' : 'CONTINGENCIA OFFLINE'}</div>
              <div class="text-[11px] text-zinc-500 mt-0.5">En cola: <b class="mono">${this.arcaColaPendientes}</b> comprobante(s)</div>
            </div>
          </div>

          <!-- 1. MONITOR DE SUCURSALES EN TIEMPO REAL -->
          <div class="grid grid-cols-1 md:grid-cols-3 gap-3">
            ${branches.map(b => {
              const abSuc = openList.filter(c => c.sucursalId === b.id);
              const pendSuc = allCierres.filter(c => c.sucursalId === b.id && (c.estadoArqueo || 'PENDIENTE_REVISION') !== 'ARQUEADA');
              const arqHoy = allCierres.filter(c => c.sucursalId === b.id && c.estadoArqueo === 'ARQUEADA' && c.fechaCierre === today);

              let statusBadge = `<span class="px-2 py-0.5 rounded bg-zinc-200 text-zinc-700 text-[10px] font-bold uppercase">Sin Apertura Hoy</span>`;
              if (abSuc.length > 0) {
                statusBadge = `<span class="px-2 py-0.5 rounded bg-emerald-100 text-emerald-800 border border-emerald-300 text-[10px] font-bold uppercase">${abSuc.length} Abierta(s) — Debe llegar</span>`;
              } else if (pendSuc.length > 0) {
                statusBadge = `<span class="px-2 py-0.5 rounded bg-amber-100 text-amber-900 border border-amber-300 text-[10px] font-bold uppercase">${pendSuc.length} Cerrada(s) — Por Arquear</span>`;
              } else if (arqHoy.length > 0) {
                statusBadge = `<span class="px-2 py-0.5 rounded bg-sky-100 text-sky-900 border border-sky-300 text-[10px] font-bold uppercase">Arqueada Hoy (${arqHoy.length})</span>`;
              }

              return `
                <div class="bg-white rounded border ${pendSuc.length > 0 ? 'border-amber-400' : (abSuc.length > 0 ? 'border-emerald-400' : 'border-zinc-300')} p-4 flex flex-col justify-between gap-3">
                  <div class="flex items-start justify-between gap-2">
                    <div>
                      <div class="text-sm font-bold text-zinc-900">${this.esc(b.nombre)}</div>
                      <div class="mono text-[10px] text-zinc-400">${this.esc(b.codigo || b.id)}</div>
                    </div>
                    ${statusBadge}
                  </div>
                  <div class="text-xs space-y-1.5 border-t border-zinc-100 pt-2.5">
                    ${abSuc.map(ca => {
                      const st = this.computeLiveCajaStats(ca);
                      return `
                        <div class="flex items-center justify-between bg-emerald-50/60 border border-emerald-200 rounded px-2.5 py-1.5">
                          <div>
                            <div class="font-bold text-emerald-950">${this.esc(ca.cajaNumero || 'Caja 01')} · ${this.esc(ca.cajeroNombre)}</div>
                            <div class="text-[10px] text-emerald-800">Abierta ${this.esc(ca.horaApertura)} · ${st.ventasCount} tkt · ${st.egresosCount} gastos · ${st.retirosCount} retiros</div>
                          </div>
                          <div class="text-right">
                            <div class="mono font-bold text-emerald-950">${this.fmtMoney(st.totalMostrador)}</div>
                            <button onclick="CajasApp.openLiveCajaModal('${this.esc(ca.turnoId)}')" class="text-[10px] font-bold text-red-800 hover:underline cursor-pointer">Ver en vivo</button>
                          </div>
                        </div>`;
                    }).join('')}
                    ${pendSuc.map(c => `
                      <div class="flex items-center justify-between bg-amber-50 border border-amber-200 rounded px-2.5 py-1.5">
                        <div>
                          <div class="font-bold text-amber-950">Cierre #${c.numero} · ${this.esc(c.cajaNumero || 'Caja 01')}</div>
                          <div class="text-[10px] text-amber-800">${this.esc(c.cajero)} · Cerró ${this.esc(c.horaCierre)}</div>
                        </div>
                        <button onclick="CajasApp.openArqueoModal('${this.esc(c.id)}')" class="px-2.5 py-1 rounded btn-mignani text-[11px] font-bold uppercase cursor-pointer">Arquear</button>
                      </div>
                    `).join('')}
                    ${abSuc.length === 0 && pendSuc.length === 0 ? `<div class="text-[11px] text-zinc-400 py-1">Sin cajas abiertas ni pendientes de revisión.</div>` : ''}
                  </div>
                </div>`;
            }).join('')}
          </div>

          <!-- 2. BANDEJA DE ARQUEO DE CAJAS CERRADAS -->
          <div class="bg-white rounded border border-zinc-300 overflow-hidden">
            <div class="px-4 py-3 bg-zinc-900 text-white flex flex-wrap items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <span class="text-xs font-bold uppercase tracking-wide">Bandeja de Arqueo de Cajas Cerradas</span>
                ${pendCount > 0 ? `<span class="mono px-2 py-0.5 rounded bg-amber-400 text-black text-[11px] font-bold">${pendCount} por revisar</span>` : `<span class="px-2 py-0.5 rounded bg-emerald-600 text-white text-[10px] font-bold uppercase">Todo al día</span>`}
              </div>
              <div class="flex flex-wrap items-center gap-2 text-xs">
                <div class="inline-flex rounded bg-zinc-800 p-0.5 border border-zinc-700">
                  <button onclick="CajasApp.cajasFilter='TODAS'; CajasApp.render();" class="px-3 py-1 rounded font-bold cursor-pointer ${this.cajasFilter === 'TODAS' ? 'btn-mignani' : 'text-zinc-300'}">Todas (${allCierres.length})</button>
                  <button onclick="CajasApp.cajasFilter='PENDIENTES'; CajasApp.render();" class="px-3 py-1 rounded font-bold cursor-pointer ${this.cajasFilter === 'PENDIENTES' ? 'btn-mignani' : 'text-zinc-300'}">Por Arquear (${pendCount})</button>
                  <button onclick="CajasApp.cajasFilter='ARQUEADAS'; CajasApp.render();" class="px-3 py-1 rounded font-bold cursor-pointer ${this.cajasFilter === 'ARQUEADAS' ? 'btn-mignani' : 'text-zinc-300'}">Arqueadas (${arqCount})</button>
                </div>
                <select onchange="CajasApp.cajasSucFilter=this.value; CajasApp.render();" class="px-2.5 py-1 rounded bg-zinc-800 border border-zinc-700 text-white font-bold">
                  <option value="TODAS">Todas las Sucursales</option>
                  ${branches.map(b => `<option value="${this.esc(b.id)}" ${this.cajasSucFilter === b.id ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
                </select>
              </div>
            </div>

            <div class="overflow-x-auto">
              <table class="w-full text-xs">
                <thead class="bg-zinc-100 text-zinc-700 uppercase border-b border-zinc-200">
                  <tr>
                    <th class="text-left px-4 py-2.5">Cierre / Puesto</th>
                    <th class="text-left px-3 py-2.5">Cajero y Horario</th>
                    <th class="text-left px-3 py-2.5">Estado Arqueo</th>
                    <th class="text-right px-3 py-2.5">Ventas Sist.</th>
                    <th class="text-right px-3 py-2.5">Efectivo</th>
                    <th class="text-right px-3 py-2.5">Tarjetas</th>
                    <th class="text-right px-3 py-2.5">Retiros + Gastos</th>
                    <th class="text-right px-3 py-2.5">Diferencia Caja</th>
                    <th class="text-right px-4 py-2.5">Acciones</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${filteredCierres.map(c => {
                    const isArq = c.estadoArqueo === 'ARQUEADA';
                    const dif = Number(c.diferencia) || 0;
                    const efDecl = c.efectivoDeclaradoCajero != null ? Number(c.efectivoDeclaradoCajero) : Number(c.efectivoContado);
                    const taDecl = c.tarjetaDeclaradaCajero != null ? Number(c.tarjetaDeclaradaCajero) : Number(c.tarjetaContada || 0);
                    const efChanged = isArq && Math.abs(efDecl - Number(c.efectivoContado)) > 0.01;
                    const taChanged = isArq && Math.abs(taDecl - Number(c.tarjetaContada || 0)) > 0.01;

                    return `
                      <tr class="${!isArq ? 'bg-amber-50/35' : ''} hover:bg-zinc-50">
                        <td class="px-4 py-3">
                          <div class="font-bold text-zinc-900">#${c.numero} · ${this.esc(c.sucursalNombre)}</div>
                          <div class="mono text-[11px] text-zinc-500">${this.esc(c.cajaNumero || 'Caja 01')}</div>
                        </td>
                        <td class="px-3 py-3">
                          <div class="font-bold text-zinc-800">${this.esc(c.cajero)}</div>
                          <div class="mono text-[11px] text-zinc-500">${this.esc(c.fechaCierre)} · ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)}</div>
                        </td>
                        <td class="px-3 py-3">
                          ${this.renderArqueoBadge(c)}
                          ${isArq && c.arqueadoPor ? `<div class="text-[10px] text-zinc-500 mt-0.5">Por ${this.esc(c.arqueadoPor)}</div>` : ''}
                        </td>
                        <td class="mono px-3 py-3 text-right font-bold">${this.fmtMoney(c.totalVentasMostrador)}</td>
                        <td class="mono px-3 py-3 text-right">
                          <div class="font-bold">${this.fmtMoney(c.efectivoContado)}</div>
                          ${efChanged ? `<div class="text-[10px] text-amber-700">Cajero: ${this.fmtMoney(efDecl)}</div>` : `<div class="text-[10px] ${Number(c.diferenciaEfectivo) < -0.01 ? 'text-red-700' : 'text-zinc-400'}">Dif: ${this.fmtMoney(c.diferenciaEfectivo)}</div>`}
                        </td>
                        <td class="mono px-3 py-3 text-right">
                          <div class="font-bold">${this.fmtMoney(c.tarjetaContada || 0)}</div>
                          ${taChanged ? `<div class="text-[10px] text-amber-700">Cajero: ${this.fmtMoney(taDecl)}</div>` : `<div class="text-[10px] ${Number(c.diferenciaTarjeta) < -0.01 ? 'text-red-700' : 'text-zinc-400'}">Dif: ${this.fmtMoney(c.diferenciaTarjeta)}</div>`}
                        </td>
                        <td class="mono px-3 py-3 text-right">${this.fmtMoney((Number(c.totalRetiros) || 0) + (Number(c.egresosEfectivo) || 0))}</td>
                        <td class="mono px-3 py-3 text-right font-bold text-sm ${dif < -0.01 ? 'text-red-700' : (dif > 0.01 ? 'text-sky-700' : 'text-emerald-700')}">
                          ${dif > 0.01 ? '+ ' : ''}${this.fmtMoney(dif)}
                        </td>
                        <td class="px-4 py-3 text-right whitespace-nowrap">
                          <button onclick="CajasApp.openArqueoModal('${this.esc(c.id)}')"
                            class="px-3 py-1.5 rounded ${!isArq ? 'btn-mignani' : 'btn-carbon'} font-bold uppercase text-[11px] cursor-pointer">
                            ${!isArq ? 'Revisar y Arquear' : 'Ver / Editar Arqueo'}
                          </button>
                          <button onclick="CajasApp.openA4ForCierre('${this.esc(c.id)}')" title="Hoja A4 / Carta"
                            class="ml-1 px-2.5 py-1.5 rounded bg-zinc-100 hover:bg-zinc-200 border border-zinc-300 font-bold text-[11px] cursor-pointer">
                            A4
                          </button>
                        </td>
                      </tr>`;
                  }).join('') || `<tr><td colspan="9" class="p-8 text-center text-zinc-400">No hay cierres de caja registrados para el filtro seleccionado.</td></tr>`}
                </tbody>
              </table>
            </div>
          </div>

          <!-- 3. CONTROL DE CAJEROS Y FALTANTES ACUMULADOS -->
          <div class="bg-white rounded border border-zinc-300 overflow-hidden">
            <div class="px-4 py-2.5 bg-zinc-900 text-white flex flex-wrap items-center justify-between gap-2">
              <div class="flex items-center gap-2">
                <span class="text-xs font-bold uppercase tracking-wide">Control de Cajeros y Faltantes Acumulados</span>
                <span class="text-[11px] text-zinc-400">Historial consolidado de diferencias por operador</span>
              </div>
              ${this.cajasCajeroFilter ? `
                <button onclick="CajasApp.cajasCajeroFilter=''; CajasApp.render();" class="px-2.5 py-1 rounded bg-amber-400 text-black text-[11px] font-bold cursor-pointer">
                  Filtrando: ${this.esc(this.cajasCajeroFilter)} ✕ (Ver todos)
                </button>` : ''}
            </div>
            <div class="overflow-x-auto">
              <table class="w-full text-xs">
                <thead class="bg-zinc-100 text-zinc-700 uppercase border-b border-zinc-200">
                  <tr>
                    <th class="text-left px-4 py-2.5">Cajero / Operador</th>
                    <th class="text-center px-3 py-2.5">Cierres</th>
                    <th class="text-center px-3 py-2.5">Exactas ($0)</th>
                    <th class="text-center px-3 py-2.5">Turnos c/ Faltante</th>
                    <th class="text-right px-3 py-2.5">Total Faltantes (En Contra)</th>
                    <th class="text-right px-3 py-2.5">Sobrantes (A Favor)</th>
                    <th class="text-right px-3 py-2.5">Balance Neto</th>
                    <th class="text-right px-4 py-2.5">Detalle</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${cajerosRanking.map(r => {
                    const activeFilter = this.cajasCajeroFilter === r.nombre;
                    return `
                      <tr class="${r.totalFaltante > 0.01 ? 'bg-red-50/40' : ''} ${activeFilter ? 'ring-2 ring-inset ring-red-700' : ''} hover:bg-zinc-50">
                        <td class="px-4 py-2.5">
                          <div class="font-bold text-zinc-900">${this.esc(r.nombre)}</div>
                          <div class="text-[10px] text-zinc-500">${r.arqueadas} arqueada(s) ${r.pendientes > 0 ? `· <b class="text-amber-700">${r.pendientes} pendiente(s)</b>` : ''}</div>
                        </td>
                        <td class="mono px-3 py-2.5 text-center font-bold">${r.cierres}</td>
                        <td class="mono px-3 py-2.5 text-center text-emerald-700 font-bold">${r.controladas}</td>
                        <td class="mono px-3 py-2.5 text-center">
                          ${r.vecesFaltante > 0 ? `<span class="px-2 py-0.5 rounded bg-red-100 text-red-800 border border-red-300 font-bold">${r.vecesFaltante}</span>` : '<span class="text-zinc-400">0</span>'}
                        </td>
                        <td class="mono px-3 py-2.5 text-right font-bold ${r.totalFaltante > 0.01 ? 'text-red-700 text-sm' : 'text-zinc-400'}">
                          ${r.totalFaltante > 0.01 ? '- ' + this.fmtMoney(r.totalFaltante) : '$ 0,00'}
                        </td>
                        <td class="mono px-3 py-2.5 text-right font-semibold ${r.totalSobrante > 0.01 ? 'text-sky-700' : 'text-zinc-400'}">
                          ${r.totalSobrante > 0.01 ? '+ ' + this.fmtMoney(r.totalSobrante) : '$ 0,00'}
                        </td>
                        <td class="mono px-3 py-2.5 text-right font-bold ${r.balanceNeto < -0.01 ? 'text-red-700' : (r.balanceNeto > 0.01 ? 'text-sky-700' : 'text-emerald-700')}">
                          ${r.balanceNeto > 0.01 ? '+ ' : ''}${this.fmtMoney(r.balanceNeto)}
                        </td>
                        <td class="px-4 py-2.5 text-right">
                          <button onclick="CajasApp.cajasCajeroFilter = (CajasApp.cajasCajeroFilter === '${this.esc(r.nombre)}' ? '' : '${this.esc(r.nombre)}'); CajasApp.render();"
                            class="px-2.5 py-1 rounded ${activeFilter ? 'btn-mignani' : 'bg-zinc-100 hover:bg-zinc-200 border border-zinc-300'} font-bold text-[11px] cursor-pointer">
                            ${activeFilter ? 'Quitar Filtro' : 'Ver Cierres'}
                          </button>
                        </td>
                      </tr>`;
                  }).join('') || `<tr><td colspan="8" class="p-6 text-center text-zinc-400">Sin cierres registrados aún</td></tr>`}
                </tbody>
              </table>
            </div>
          </div>
        </div>`;
    },

    openLiveCajaModal(turnoId) {
      const ca = this.getOpenCajasList().find(x => x.turnoId === turnoId);
      if (!ca) return;
      const st = this.computeLiveCajaStats(ca);

      this.openModal(`Caja en Vivo — ${ca.sucursalNombre} (${ca.cajaNumero || 'Caja 01'})`, `
        <div class="space-y-4 text-xs">
          <div class="grid grid-cols-2 md:grid-cols-4 gap-2.5">
            <div class="bg-zinc-50 p-3 rounded border border-zinc-200">
              <div class="text-[10px] font-bold uppercase text-zinc-500">Cajero Actual</div>
              <div class="font-bold text-sm mt-0.5">${this.esc(ca.cajeroNombre)}</div>
              <div class="text-[11px] text-zinc-500">Desde ${this.esc(ca.horaApertura)}</div>
            </div>
            <div class="bg-zinc-900 text-white p-3 rounded border-l-4 border-red-700">
              <div class="text-[10px] font-bold uppercase text-zinc-400">Ventas Mostrador (${st.ventasCount})</div>
              <div class="mono font-bold text-base mt-0.5">${this.fmtMoney(st.totalMostrador)}</div>
            </div>
            <div class="bg-emerald-50 p-3 rounded border border-emerald-200">
              <div class="text-[10px] font-bold uppercase text-emerald-800">Efectivo Teórico en Cajón</div>
              <div class="mono font-bold text-base text-emerald-950 mt-0.5">${this.fmtMoney(st.efvoEsperado)}</div>
              <div class="text-[10px] text-emerald-700">Fondo Ini: ${this.fmtMoney(ca.fondoInicial)}</div>
            </div>
            <div class="bg-zinc-50 p-3 rounded border border-zinc-200">
              <div class="text-[10px] font-bold uppercase text-zinc-500">Tarjetas / Posnet</div>
              <div class="mono font-bold text-base mt-0.5">${this.fmtMoney(st.tarjVentas)}</div>
              <div class="text-[10px] text-zinc-500">Transf: ${this.fmtMoney(st.transfVentas)}</div>
            </div>
          </div>

          <div class="grid grid-cols-1 md:grid-cols-2 gap-3">
            <div class="border border-zinc-200 rounded overflow-hidden">
              <div class="px-3 py-2 bg-zinc-900 text-white font-bold uppercase text-[11px]">Gastos y Empleados (${st.egresosList.length}) — ${this.fmtMoney(st.totEgresos)}</div>
              <div class="divide-y divide-zinc-200 max-h-44 overflow-y-auto">
                ${st.egresosList.map(e => `
                  <div class="px-3 py-2 flex justify-between gap-2">
                    <div><span class="mono text-zinc-400">${this.esc(e.hora)}</span> <b>${this.esc(e.concepto)}</b></div>
                    <span class="mono font-bold text-red-800 shrink-0">${this.fmtMoney(e.monto)}</span>
                  </div>`).join('') || `<div class="p-4 text-center text-zinc-400">Sin gastos en este turno</div>`}
              </div>
            </div>
            <div class="border border-zinc-200 rounded overflow-hidden">
              <div class="px-3 py-2 bg-zinc-900 text-white font-bold uppercase text-[11px]">Retiros a Tesorería (${st.retirosList.length}) — ${this.fmtMoney(st.totRetiros)}</div>
              <div class="divide-y divide-zinc-200 max-h-44 overflow-y-auto">
                ${st.retirosList.map(r => `
                  <div class="px-3 py-2 flex justify-between gap-2">
                    <div><span class="mono text-zinc-400">${this.esc(r.hora)}</span> <b>Sobre #${r.numero}</b> · ${this.esc(r.concepto)}</div>
                    <span class="mono font-bold shrink-0">${this.fmtMoney(r.monto)}</span>
                  </div>`).join('') || `<div class="p-4 text-center text-zinc-400">Sin retiros en este turno</div>`}
              </div>
            </div>
          </div>

          <div class="border border-zinc-200 rounded overflow-hidden">
            <div class="px-3 py-2 bg-zinc-100 font-bold uppercase text-[11px] text-zinc-700">Últimos Tickets del Turno (${st.ventasList.length})</div>
            <div class="divide-y divide-zinc-200 max-h-48 overflow-y-auto">
              ${st.ventasList.slice(0, 25).map(v => `
                <div class="px-3 py-1.5 flex justify-between">
                  <div><span class="mono text-zinc-500">${this.esc(v.hora)}</span> <b class="mono ml-1">${this.esc(v.numero)}</b> · ${this.esc(v.clienteNombre)} <span class="text-zinc-500">(${this.esc(v.metodoPagoResumen)})</span></div>
                  <span class="mono font-bold">${this.fmtMoney(v.total)}</span>
                </div>`).join('') || `<div class="p-4 text-center text-zinc-400">Sin tickets emitidos</div>`}
            </div>
          </div>

          ${(st.anuladasList && st.anuladasList.length > 0) ? `
            <div class="border border-red-300 rounded overflow-hidden bg-red-50/30">
              <div class="px-3 py-2 bg-red-900 text-white font-bold uppercase text-[11px] flex justify-between">
                <span>Tickets Anulados / Notas de Crédito en este Turno (${st.anuladasList.length})</span>
                <span class="mono">${this.fmtMoney(st.anuladasList.reduce((a, x) => a + (Number(x.total) || 0), 0))}</span>
              </div>
              <div class="divide-y divide-red-200 max-h-36 overflow-y-auto">
                ${st.anuladasList.map(a => `
                  <div class="px-3 py-1.5 flex justify-between gap-2">
                    <div>
                      <span class="mono text-zinc-500">${this.esc(a.anuladaHora || a.hora || '')}</span>
                      <b class="mono text-red-900 ml-1">${this.esc(a.numero)}</b>
                      <span class="font-semibold text-zinc-800 ml-1">— Motivo: ${this.esc(a.anuladaMotivo || 'Sin motivo especificado')}</span>
                      ${a.anuladaPor ? `<span class="text-[10px] text-zinc-500 ml-1">(Autorizó: ${this.esc(a.anuladaPor)})</span>` : ''}
                    </div>
                    <span class="mono font-bold text-red-800 shrink-0">${this.fmtMoney(a.total)}</span>
                  </div>`).join('')}
              </div>
            </div>` : ''}
        </div>`, 'max-w-4xl');
    },

    getShiftDetailsForCierre(c) {
      const turnoId = c.turnoId || '';
      const rd = c.resumenDetalle || {};
      const allMovsSource = this.db.movimientosCajaSucursal || this.db.movimientosCaja || [];
      const movsShift = turnoId ? allMovsSource.filter(m => m.turnoId === turnoId) : [];
      const retiros = movsShift.filter(m => m.tipo === 'RETIRO_TESORERIA');
      const egresos = movsShift.filter(m => m.tipo !== 'RETIRO_TESORERIA' && m.grupo !== 'COBRO_CTACTE');
      const ventasShift = turnoId ? (this.db.ventas || []).filter(v => v.turnoId === turnoId) : [];
      const mostrador = ventasShift.filter(v => !v.esDelivery && v.estado === 'ACTIVA');
      const anuladas = ventasShift.filter(v => v.estado !== 'ACTIVA');
      const deliveries = ventasShift.filter(v => v.esDelivery && v.estado === 'ACTIVA');

      const anuladosUnified = anuladas.length > 0
        ? anuladas.map(a => ({
            hora: a.anuladaHora || a.hora || '',
            numero: a.numero || '',
            total: Number(a.total) || 0,
            motivo: a.anuladaMotivo || 'Anulación autorizada',
            autorizadoPor: a.anuladaPor || '',
            rawLine: ''
          }))
        : ((rd.anulados || []).map(item => {
            if (typeof item === 'string') {
              return { hora: '', numero: '', total: null, motivo: '', autorizadoPor: '', rawLine: item };
            }
            return {
              hora: item.hora || '',
              numero: item.numero || '',
              total: item.total != null ? Number(item.total) : null,
              motivo: item.motivo || 'Anulación autorizada',
              autorizadoPor: item.autorizadoPor || '',
              rawLine: ''
            };
          }));

      return {
        retiros: retiros.length ? retiros : (rd.retiros || []),
        egresos: egresos.length ? egresos : (rd.egresos || []),
        deliveries: deliveries.length ? deliveries : (rd.delivery || rd.deliveries || []),
        mostrador,
        anuladas,
        anuladosUnified
      };
    },

    openArqueoModal(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      const det = this.getShiftDetailsForCierre(c);

      const efDecl = c.efectivoDeclaradoCajero != null ? Number(c.efectivoDeclaradoCajero) : Number(c.efectivoContado);
      const taDecl = c.tarjetaDeclaradaCajero != null ? Number(c.tarjetaDeclaradaCajero) : Number(c.tarjetaContada || 0);
      const difOrig = c.diferenciaOriginalCajero != null ? Number(c.diferenciaOriginalCajero) : Number(c.diferencia || 0);
      const transfVal = c.transferenciaContada != null ? Number(c.transferenciaContada) : Number(c.transferenciaEsperada || 0);

      this.openModal(`Revisión y Arqueo — Cierre #${c.numero} · ${c.sucursalNombre} (${c.cajaNumero || 'Caja 01'})`, `
        <div class="space-y-4 text-xs">
          <div class="bg-zinc-100 border border-zinc-300 rounded p-3 flex flex-wrap items-center justify-between gap-2">
            <div>
              <div class="font-bold text-sm text-zinc-900">${this.esc(c.sucursalNombre)} · ${this.esc(c.cajaNumero || 'Caja 01')} — Cajero: <span class="text-red-800">${this.esc(c.cajero)}</span></div>
              <div class="mono text-[11px] text-zinc-600">Fecha: ${this.esc(c.fechaCierre)} · Horario: ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)} · Turno: ${this.esc(c.turnoId || '-')}</div>
              ${c.observaciones ? `<div class="text-[11px] text-amber-900 font-semibold mt-0.5">Nota del cajero: "${this.esc(c.observaciones)}"</div>` : ''}
            </div>
            <div class="flex items-center gap-2">
              ${this.renderArqueoBadge(c)}
              <button type="button" onclick="CajasApp.openA4ForCierre('${this.esc(c.id)}')" class="px-3 py-1.5 rounded bg-white hover:bg-zinc-50 border border-zinc-300 font-bold cursor-pointer">Hoja A4 / Carta</button>
              <button type="button" onclick="CajasApp.printThermalCierre('${this.esc(c.id)}')" class="px-3 py-1.5 rounded btn-carbon font-bold cursor-pointer">Térmica 80mm</button>
            </div>
          </div>

          <div class="grid grid-cols-1 lg:grid-cols-12 gap-4">
            <div class="lg:col-span-7 space-y-3">
              <div class="grid grid-cols-4 gap-2">
                <div class="bg-zinc-50 p-2.5 rounded border border-zinc-200">
                  <div class="text-[10px] font-bold uppercase text-zinc-500">Fondo Inicial</div>
                  <div class="mono font-bold text-sm mt-0.5">${this.fmtMoney(c.fondoInicial)}</div>
                </div>
                <div class="bg-zinc-50 p-2.5 rounded border border-zinc-200">
                  <div class="text-[10px] font-bold uppercase text-zinc-500">Ventas Mostrador</div>
                  <div class="mono font-bold text-sm mt-0.5">${this.fmtMoney(c.totalVentasMostrador)}</div>
                </div>
                <div class="bg-zinc-50 p-2.5 rounded border border-zinc-200">
                  <div class="text-[10px] font-bold uppercase text-zinc-500">Efvo. Esperado</div>
                  <div class="mono font-bold text-sm text-zinc-900 mt-0.5">${this.fmtMoney(c.efectivoEsperado)}</div>
                </div>
                <div class="bg-zinc-50 p-2.5 rounded border border-zinc-200">
                  <div class="text-[10px] font-bold uppercase text-zinc-500">Tarj. Esperada</div>
                  <div class="mono font-bold text-sm text-zinc-900 mt-0.5">${this.fmtMoney(c.tarjetaEsperada)}</div>
                </div>
              </div>

              <div class="border border-zinc-300 rounded overflow-hidden">
                <div class="px-3 py-2 bg-zinc-900 text-white flex justify-between font-bold uppercase text-[11px]">
                  <span>Gastos, Adelantos y Mercadería (${det.egresos.length})</span>
                  <span class="mono">Efvo: ${this.fmtMoney(c.egresosEfectivo)} / Total: ${this.fmtMoney(c.totalEgresos)}</span>
                </div>
                <div class="divide-y divide-zinc-200 max-h-36 overflow-y-auto bg-white">
                  ${det.egresos.map(e => typeof e === 'string'
                    ? `<div class="px-3 py-1.5 text-[11px]">${this.esc(e)}</div>`
                    : `<div class="px-3 py-1.5 flex items-center justify-between gap-2">
                        <div>
                          <span class="mono text-zinc-400">${this.esc(e.hora || '')}</span>
                          <span class="px-1.5 py-0.2 rounded bg-zinc-200 text-[10px] font-bold uppercase ml-1">${this.esc(e.tipo || e.categoria || 'GASTO')}</span>
                          <span class="font-semibold ml-1">${this.esc(e.concepto || e.detalle || '')}</span>
                          ${e.afectaEfectivo === false ? `<span class="text-[10px] text-amber-700 font-bold ml-1">(Mercadería - no resta billetes)</span>` : ''}
                        </div>
                        <span class="mono font-bold text-red-800 shrink-0">${this.fmtMoney(e.monto)}</span>
                      </div>`).join('') || `<div class="p-3 text-center text-zinc-400">Sin gastos ni adelantos en esta caja</div>`}
                </div>
              </div>

              <div class="border border-zinc-300 rounded overflow-hidden">
                <div class="px-3 py-2 bg-zinc-900 text-white flex justify-between font-bold uppercase text-[11px]">
                  <span>Retiros de Efectivo a Tesorería (${det.retiros.length})</span>
                  <span class="mono">${this.fmtMoney(c.totalRetiros)}</span>
                </div>
                <div class="divide-y divide-zinc-200 max-h-32 overflow-y-auto bg-white">
                  ${det.retiros.map(r => typeof r === 'string'
                    ? `<div class="px-3 py-1.5 text-[11px]">${this.esc(r)}</div>`
                    : `<div class="px-3 py-1.5 flex items-center justify-between gap-2">
                        <div><span class="mono text-zinc-400">${this.esc(r.hora || '')}</span> <b class="ml-1">${r.numero ? 'Sobre #' + r.numero : 'Retiro'}</b> · ${this.esc(r.concepto || r.observaciones || '')}</div>
                        <span class="mono font-bold shrink-0">${this.fmtMoney(r.monto)}</span>
                      </div>`).join('') || `<div class="p-3 text-center text-zinc-400">Sin retiros a Tesorería</div>`}
                </div>
              </div>

              <div class="border border-red-300 rounded overflow-hidden bg-white">
                <div class="px-3 py-1.5 bg-red-900 text-white flex justify-between font-bold uppercase text-[10.5px]">
                  <span>Tickets Anulados y Motivo (${det.anuladosUnified.length})</span>
                  ${Number(c.totalAnuladosMonto) > 0 ? `<span class="mono">${this.fmtMoney(c.totalAnuladosMonto)}</span>` : ''}
                </div>
                <div class="divide-y divide-red-100 max-h-32 overflow-y-auto">
                  ${det.anuladosUnified.map(a => a.rawLine
                    ? `<div class="px-3 py-1.5 text-[11px] font-semibold text-red-950">${this.esc(a.rawLine)}</div>`
                    : `<div class="px-3 py-1.5 flex items-center justify-between gap-2 text-[11px]">
                        <div>
                          <span class="mono text-zinc-500">${this.esc(a.hora)}</span>
                          <b class="mono text-red-900 ml-1">${this.esc(a.numero)}</b>
                          <span class="font-semibold text-zinc-800 ml-1">— Motivo: ${this.esc(a.motivo)}</span>
                          ${a.autorizadoPor ? `<span class="text-[10px] text-zinc-500 ml-1">(Sup: ${this.esc(a.autorizadoPor)})</span>` : ''}
                        </div>
                        ${a.total != null ? `<span class="mono font-bold text-red-800 shrink-0">${this.fmtMoney(a.total)}</span>` : ''}
                      </div>`
                  ).join('') || `<div class="p-2.5 text-center text-zinc-400">Sin tickets anulados en este turno</div>`}
                </div>
              </div>
            </div>

            <!-- PANEL DE ARQUEADORA -->
            <form id="adm-arqueo-form" class="lg:col-span-5 bg-zinc-50 border-2 border-zinc-300 rounded p-4 flex flex-col justify-between space-y-3">
              <div class="space-y-3">
                <div class="border-b border-zinc-300 pb-2">
                  <div class="text-xs font-bold uppercase tracking-wide text-red-800">Planilla de Arqueadora</div>
                  <div class="text-[11px] text-zinc-600">Puede corregir efectivo o tarjetas si hubo un error al anotar la rendición.</div>
                </div>

                <div class="bg-white border border-zinc-200 rounded p-2.5 text-[11px] space-y-1">
                  <div class="font-bold uppercase text-zinc-500 text-[10px]">Declarado originalmente por el cajero</div>
                  <div class="flex justify-between"><span>Efectivo anotado cajero:</span><b class="mono">${this.fmtMoney(efDecl)}</b></div>
                  <div class="flex justify-between"><span>Tarjetas anotadas cajero:</span><b class="mono">${this.fmtMoney(taDecl)}</b></div>
                  <div class="flex justify-between"><span>Dif. original cajero:</span><b class="mono ${difOrig < -0.01 ? 'text-red-700' : 'text-zinc-800'}">${this.fmtMoney(difOrig)}</b></div>
                </div>

                <div>
                  <label class="block text-[11px] font-bold uppercase text-zinc-700 mb-1">Efectivo Real Contado en Arqueo ($)</label>
                  <div class="flex gap-1.5">
                    <input id="arq-inp-efvo" name="efectivoArqueado" type="number" step="0.01" required value="${Number(c.efectivoContado).toFixed(2)}"
                      oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')"
                      class="mono flex-1 px-3 py-2 rounded border-2 border-zinc-300 focus:border-red-800 bg-white font-bold text-base outline-none" />
                    <button type="button" title="Igualar al esperado del sistema"
                      onclick="document.getElementById('arq-inp-efvo').value='${Number(c.efectivoEsperado).toFixed(2)}'; CajasApp.recalcArqueoPreview('${this.esc(c.id)}');"
                      class="px-2.5 rounded bg-zinc-200 hover:bg-zinc-300 font-bold text-[10px] uppercase cursor-pointer">Exacto</button>
                  </div>
                  <div id="arq-dif-efvo" class="mono text-[11px] mt-0.5 text-zinc-600"></div>
                </div>

                <div>
                  <label class="block text-[11px] font-bold uppercase text-zinc-700 mb-1">Tarjetas / Lote Posnet Real ($)</label>
                  <div class="flex gap-1.5">
                    <input id="arq-inp-tarj" name="tarjetaArqueada" type="number" step="0.01" required value="${Number(c.tarjetaContada || 0).toFixed(2)}"
                      oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')"
                      class="mono flex-1 px-3 py-2 rounded border-2 border-zinc-300 focus:border-red-800 bg-white font-bold text-base outline-none" />
                    <button type="button" title="Igualar a tarjetas del sistema"
                      onclick="document.getElementById('arq-inp-tarj').value='${Number(c.tarjetaEsperada || 0).toFixed(2)}'; CajasApp.recalcArqueoPreview('${this.esc(c.id)}');"
                      class="px-2.5 rounded bg-zinc-200 hover:bg-zinc-300 font-bold text-[10px] uppercase cursor-pointer">Exacto</button>
                  </div>
                  <div id="arq-dif-tarj" class="mono text-[11px] mt-0.5 text-zinc-600"></div>
                </div>

                <div class="grid grid-cols-2 gap-2">
                  <div>
                    <label class="block text-[10px] font-bold uppercase text-zinc-600 mb-1">Transferencias ($)</label>
                    <input id="arq-inp-transf" name="transferenciaArqueada" type="number" step="0.01" value="${Number(transfVal).toFixed(2)}"
                      oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')"
                      class="mono w-full px-2.5 py-1.5 rounded border border-zinc-300 bg-white font-bold" />
                  </div>
                  <div>
                    <label class="block text-[10px] font-bold uppercase text-zinc-600 mb-1">Arqueadora / Revisó</label>
                    <input name="arqueadoPor" required value="${this.esc(c.arqueadoPor || this.getAdminActorName())}"
                      class="w-full px-2.5 py-1.5 rounded border border-zinc-300 bg-white font-bold" />
                  </div>
                </div>

                <div>
                  <label class="block text-[10px] font-bold uppercase text-zinc-600 mb-1">Observaciones del Arqueo</label>
                  <input name="notasArqueo" value="${this.esc(c.notasArqueo || '')}" placeholder="Ej: Cupón Posnet estaba anotado en efectivo, corregido OK..."
                    class="w-full px-2.5 py-1.5 rounded border border-zinc-300 bg-white" />
                </div>

                <div id="arq-live-result" class="p-3 rounded border-2 text-center"></div>
              </div>

              <button type="submit" data-edit-only="true" class="w-full py-2.5 rounded btn-mignani font-bold uppercase tracking-wide text-xs cursor-pointer shadow">
                Guardar y Marcar Caja como Arqueada
              </button>
            </form>
          </div>
        </div>`, 'max-w-6xl');

      this.recalcArqueoPreview(c.id);

      document.getElementById('adm-arqueo-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const res = await this.api('/api/admin/arquear-caja', {
          cierreId: c.id,
          efectivoArqueado: Number(fd.get('efectivoArqueado')) || 0,
          tarjetaArqueada: Number(fd.get('tarjetaArqueada')) || 0,
          transferenciaArqueada: Number(fd.get('transferenciaArqueada')) || 0,
          arqueadoPor: fd.get('arqueadoPor'),
          notasArqueo: fd.get('notasArqueo')
        });
        if (window.SuiteAudit) {
          window.SuiteAudit.log('Cajas', 'ARQUEO_CAJA', `Cierre #${c.numero} (${c.sucursalNombre})`, `Resultado: ${res.cierre.resultadoArqueo} · Dif: ${this.fmtMoney(res.cierre.diferencia)}`);
        }
        this.closeModal();
        await this.reload();
        this.render();
        const outLbl = res.cierre.resultadoArqueo === 'CONTROLADA'
          ? 'CONTROLADA ($ 0,00)'
          : (res.cierre.resultadoArqueo === 'A_FAVOR' ? 'A FAVOR' : 'EN CONTRA');
        this.toast(`Caja #${c.numero} marcada como ARQUEADA · ${outLbl}`);
      };
    },

    recalcArqueoPreview(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      const efvo = Number(document.getElementById('arq-inp-efvo')?.value) || 0;
      const tarj = Number(document.getElementById('arq-inp-tarj')?.value) || 0;
      const transf = Number(document.getElementById('arq-inp-transf')?.value) || 0;

      const efvoSist = Number(c.efectivoEsperado) || 0;
      const tarjSist = Number(c.tarjetaEsperada) || 0;
      const fondoIni = Number(c.fondoInicial) || 0;
      const cobrosEfvo = Number(c.cobrosCtaCteEfectivo) || 0;
      const ctaCteSist = Number(c.ventasCtaCte) || 0;
      const totRetiros = Number(c.totalRetiros) || 0;
      const egrEfvo = Number(c.egresosEfectivo) || 0;
      const totMostrador = Number(c.totalVentasMostrador) || 0;

      const difEf = efvo - efvoSist;
      const difTa = tarj - tarjSist;
      const totJust = (efvo - fondoIni - cobrosEfvo) + tarj + transf + ctaCteSist + totRetiros + egrEfvo;
      const difFinal = totJust - totMostrador;

      const elEf = document.getElementById('arq-dif-efvo');
      const elTa = document.getElementById('arq-dif-tarj');
      const elRes = document.getElementById('arq-live-result');

      if (elEf) {
        elEf.textContent = `Esperado sistema: ${this.fmtMoney(efvoSist)} · Dif. Efectivo: ${difEf > 0.01 ? '+ ' : ''}${this.fmtMoney(difEf)}`;
        elEf.className = `mono text-[11px] mt-0.5 font-bold ${difEf < -0.01 ? 'text-red-700' : (difEf > 0.01 ? 'text-sky-700' : 'text-emerald-700')}`;
      }
      if (elTa) {
        elTa.textContent = `Esperado sistema: ${this.fmtMoney(tarjSist)} · Dif. Tarjetas: ${difTa > 0.01 ? '+ ' : ''}${this.fmtMoney(difTa)}`;
        elTa.className = `mono text-[11px] mt-0.5 font-bold ${difTa < -0.01 ? 'text-red-700' : (difTa > 0.01 ? 'text-sky-700' : 'text-emerald-700')}`;
      }
      if (elRes) {
        if (Math.abs(difFinal) <= 0.01) {
          elRes.className = 'p-3 rounded border-2 border-emerald-500 bg-emerald-50 text-emerald-950 text-center';
          elRes.innerHTML = `<div class="text-[11px] font-bold uppercase">Resultado de Arqueo</div><div class="mono text-lg font-bold mt-0.5">CAJA CONTROLADA ($ 0,00)</div>`;
        } else if (difFinal > 0.01) {
          elRes.className = 'p-3 rounded border-2 border-sky-500 bg-sky-50 text-sky-950 text-center';
          elRes.innerHTML = `<div class="text-[11px] font-bold uppercase">Resultado de Arqueo · Sobrante A Favor</div><div class="mono text-lg font-bold mt-0.5">+ ${this.fmtMoney(difFinal)}</div>`;
        } else {
          elRes.className = 'p-3 rounded border-2 border-red-600 bg-red-50 text-red-950 text-center';
          elRes.innerHTML = `<div class="text-[11px] font-bold uppercase">Resultado de Arqueo · Faltante En Contra</div><div class="mono text-lg font-bold mt-0.5">${this.fmtMoney(difFinal)}</div>`;
        }
      }
    },

    buildCierrePrintPayload(c, format = 'A4') {
      const det = this.getShiftDetailsForCierre(c);
      const isArq = c.estadoArqueo === 'ARQUEADA';
      const resTxt = !isArq ? 'PENDIENTE DE ARQUEO' : (c.resultadoArqueo === 'CONTROLADA' ? 'CAJA CONTROLADA' : (c.resultadoArqueo === 'A_FAVOR' ? 'ARQUEADA - A FAVOR' : 'ARQUEADA - EN CONTRA'));

      const metaLines = [
        `SUCURSAL: ${c.sucursalNombre} (${c.cajaNumero || 'Caja 01'})`,
        `CAJERO: ${c.cajero || ''}   FECHA: ${c.fechaCierre} (${c.horaApertura || '--'} a ${c.horaCierre})`,
        `ESTADO: ${resTxt}`
      ];

      const sections = [
        {
          title: '1. RENDICIÓN Y ARQUEO',
          lines: [
            `Fondo Inicial:       ${this.fmtMoney(c.fondoInicial)}`,
            `Efectivo Esperado:   ${this.fmtMoney(c.efectivoEsperado)}`,
            `Efectivo Arqueado:   ${this.fmtMoney(c.efectivoContado)} (Dif: ${this.fmtMoney(c.diferenciaEfectivo)})`,
            `Tarjetas Esperadas:  ${this.fmtMoney(c.tarjetaEsperada)}`,
            `Tarjetas Arqueadas:  ${this.fmtMoney(c.tarjetaContada || 0)} (Dif: ${this.fmtMoney(c.diferenciaTarjeta)})`
          ]
        },
        {
          title: '2. CONCILIACIÓN CONTRA VENTAS',
          lines: [
            `Ventas Mostrador:    ${this.fmtMoney(c.totalVentasMostrador)}`,
            `Transferencias:      ${this.fmtMoney(c.transferenciaContada != null ? c.transferenciaContada : c.transferenciaEsperada)}`,
            `Cuentas Corrientes:  ${this.fmtMoney(c.ventasCtaCte)}`,
            `Retiros Tesorería:   ${this.fmtMoney(c.totalRetiros)}`,
            `Egresos Efectivo:    ${this.fmtMoney(c.egresosEfectivo)}`,
            `Total Justificado:   ${this.fmtMoney(c.totalJustificado)}`
          ]
        }
      ];

      if (det.anuladosUnified && det.anuladosUnified.length > 0) {
        sections.push({
          title: `3. TICKETS ANULADOS Y MOTIVO (${det.anuladosUnified.length})`,
          lines: det.anuladosUnified.map(a => a.rawLine ? a.rawLine : `[${a.hora || '--:--'}] #${a.numero} ${a.total != null ? this.fmtMoney(a.total) : ''} - Motivo: ${a.motivo}`)
        });
      }

      return {
        format,
        empresa: `MIGNANI — ${c.sucursalNombre}`,
        banner: `PLANILLA DE CIERRE Y ARQUEO #${c.numero}`,
        metaLines,
        sections,
        totals: [{ label: 'DIFERENCIA FINAL CAJA:', value: this.fmtMoney(c.diferencia), highlight: true }],
        signatures: [`Firma Cajero (${c.cajero || ''})`, `Arqueo (${c.arqueadoPor || 'Administración'})`],
        footer: isArq ? `Arqueado por: ${c.arqueadoPor || 'Administración'} (${c.fechaHoraArqueo || ''})` : 'Emitido desde Panel Administrativo Unificado'
      };
    },

    async printThermalCierre(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      await this.api('/api/print', this.buildCierrePrintPayload(c, 'THERMAL'));
      await this.reload();
      this.toast('Cierre / Arqueo enviado a impresora térmica 80mm');
    },

    openA4ForCierre(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      const det = this.getShiftDetailsForCierre(c);
      const dif = Number(c.diferencia) || 0;
      const efDecl = c.efectivoDeclaradoCajero != null ? Number(c.efectivoDeclaradoCajero) : Number(c.efectivoContado);
      const taDecl = c.tarjetaDeclaradaCajero != null ? Number(c.tarjetaDeclaradaCajero) : Number(c.tarjetaContada || 0);

      this.currentA4Payload = this.buildCierrePrintPayload(c, 'A4');

      document.getElementById('adm-a4-sheet').innerHTML = `
        <div class="space-y-5 text-xs">
          <div class="flex items-center justify-between border-b-2 border-zinc-900 pb-4">
            <div class="flex items-center gap-3">
              <img src="logo-crop.png" alt="Mignani" class="h-12 object-contain" />
              <div>
                <div class="text-base font-bold uppercase tracking-wide">Planilla de Cierre y Arqueo de Caja #${c.numero}</div>
                <div class="text-xs text-zinc-600">${this.esc(c.sucursalNombre)} · <b>${this.esc(c.cajaNumero || 'Caja 01')}</b> · Cajero: <b>${this.esc(c.cajero)}</b></div>
              </div>
            </div>
            <div class="text-right">
              <div class="mono font-bold text-sm">${this.esc(c.fechaCierre)} · ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)}</div>
              <div class="mt-1">${this.renderArqueoBadge(c)}</div>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-5">
            <div class="border border-zinc-300 rounded p-3.5 space-y-1.5">
              <div class="font-bold uppercase text-zinc-700 border-b border-zinc-200 pb-1 mb-1">1. Ventas y Movimientos del Sistema</div>
              <div class="flex justify-between"><span>Fondo Inicial de Apertura:</span><b class="mono">${this.fmtMoney(c.fondoInicial)}</b></div>
              <div class="flex justify-between"><span>Total Ventas Mostrador:</span><b class="mono">${this.fmtMoney(c.totalVentasMostrador)}</b></div>
              <div class="flex justify-between"><span>Ventas en Cuenta Corriente:</span><b class="mono">${this.fmtMoney(c.ventasCtaCte)}</b></div>
              <div class="flex justify-between"><span>Transferencias / QR:</span><b class="mono">${this.fmtMoney(c.transferenciaContada != null ? c.transferenciaContada : c.transferenciaEsperada)}</b></div>
              <div class="flex justify-between"><span>Retiros a Tesorería (${det.retiros.length}):</span><b class="mono">${this.fmtMoney(c.totalRetiros)}</b></div>
              <div class="flex justify-between"><span>Gastos / Adelantos en Efectivo (${det.egresos.length}):</span><b class="mono">${this.fmtMoney(c.egresosEfectivo)}</b></div>
              <div class="flex justify-between pt-1 border-t border-zinc-200 text-amber-900"><span>Ventas Delivery (Informativo aparte):</span><b class="mono">${this.fmtMoney(c.totalVentasDelivery)}</b></div>
            </div>

            <div class="border border-zinc-300 rounded p-3.5 space-y-1.5">
              <div class="font-bold uppercase text-zinc-700 border-b border-zinc-200 pb-1 mb-1">2. Conciliación y Arqueo Final</div>
              <div class="flex justify-between text-zinc-500"><span>Declarado Cajero (Efvo / Tarj):</span><span class="mono">${this.fmtMoney(efDecl)} / ${this.fmtMoney(taDecl)}</span></div>
              <div class="flex justify-between"><span>Efectivo Esperado vs. Arqueado:</span><b class="mono">${this.fmtMoney(c.efectivoEsperado)} → ${this.fmtMoney(c.efectivoContado)}</b></div>
              <div class="flex justify-between"><span>Diferencia Efectivo:</span><b class="mono ${Number(c.diferenciaEfectivo) < -0.01 ? 'text-red-700' : ''}">${this.fmtMoney(c.diferenciaEfectivo)}</b></div>
              <div class="flex justify-between"><span>Tarjetas Esperadas vs. Arqueadas:</span><b class="mono">${this.fmtMoney(c.tarjetaEsperada)} → ${this.fmtMoney(c.tarjetaContada || 0)}</b></div>
              <div class="flex justify-between"><span>Diferencia Tarjetas:</span><b class="mono ${Number(c.diferenciaTarjeta) < -0.01 ? 'text-red-700' : ''}">${this.fmtMoney(c.diferenciaTarjeta)}</b></div>
              <div class="flex justify-between pt-1.5 border-t-2 border-zinc-900 text-sm">
                <span class="font-bold uppercase">Diferencia Final Caja:</span>
                <b class="mono ${dif < -0.01 ? 'text-red-700' : 'text-emerald-800'}">${dif > 0.01 ? '+ ' : ''}${this.fmtMoney(dif)}</b>
              </div>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-5">
            <div class="border border-zinc-300 rounded overflow-hidden">
              <div class="px-3 py-1.5 bg-zinc-100 font-bold uppercase text-[11px] border-b border-zinc-300">Detalle de Retiros a Tesorería (${det.retiros.length})</div>
              <table class="w-full text-[11px]">
                <tbody class="divide-y divide-zinc-200">
                  ${det.retiros.map(r => typeof r === 'string'
                    ? `<tr><td class="px-2.5 py-1.5">${this.esc(r)}</td></tr>`
                    : `<tr><td class="mono px-2.5 py-1.5">${this.esc(r.hora || '')}</td><td class="px-2 py-1.5">${this.esc(r.concepto || r.observaciones || 'Sobre Retiro')}</td><td class="mono px-2.5 py-1.5 text-right font-bold">${this.fmtMoney(r.monto)}</td></tr>`).join('') || `<tr><td class="p-3 text-center text-zinc-400">Sin retiros</td></tr>`}
                </tbody>
              </table>
            </div>

            <div class="border border-zinc-300 rounded overflow-hidden">
              <div class="px-3 py-1.5 bg-zinc-100 font-bold uppercase text-[11px] border-b border-zinc-300">Detalle de Gastos y Empleados (${det.egresos.length})</div>
              <table class="w-full text-[11px]">
                <tbody class="divide-y divide-zinc-200">
                  ${det.egresos.map(e => typeof e === 'string'
                    ? `<tr><td class="px-2.5 py-1.5">${this.esc(e)}</td></tr>`
                    : `<tr><td class="mono px-2.5 py-1.5">${this.esc(e.hora || '')}</td><td class="px-2 py-1.5">${this.esc(e.concepto || e.detalle || '')}</td><td class="mono px-2.5 py-1.5 text-right font-bold">${this.fmtMoney(e.monto)}</td></tr>`).join('') || `<tr><td class="p-3 text-center text-zinc-400">Sin egresos</td></tr>`}
                </tbody>
              </table>
            </div>
          </div>

          <div class="border border-red-300 rounded overflow-hidden">
            <div class="px-3 py-1.5 bg-red-50 font-bold uppercase text-[11px] text-red-950 border-b border-red-200 flex justify-between">
              <span>Detalle de Tickets Anulados y Motivo (${det.anuladosUnified.length})</span>
              ${Number(c.totalAnuladosMonto) > 0 ? `<span class="mono">${this.fmtMoney(c.totalAnuladosMonto)}</span>` : ''}
            </div>
            <table class="w-full text-[11px]">
              <tbody class="divide-y divide-zinc-200">
                ${det.anuladosUnified.map(a => a.rawLine
                  ? `<tr><td class="px-2.5 py-1.5 font-semibold text-zinc-800">${this.esc(a.rawLine)}</td></tr>`
                  : `<tr>
                      <td class="mono px-2.5 py-1.5 w-16">${this.esc(a.hora)}</td>
                      <td class="mono px-2 py-1.5 font-bold text-red-900 w-36">${this.esc(a.numero)}</td>
                      <td class="px-2 py-1.5"><b>Motivo:</b> ${this.esc(a.motivo)} ${a.autorizadoPor ? `<span class="text-zinc-500">(Autorizó: ${this.esc(a.autorizadoPor)})</span>` : ''}</td>
                      <td class="mono px-2.5 py-1.5 text-right font-bold text-red-800 w-28">${a.total != null ? this.fmtMoney(a.total) : ''}</td>
                    </tr>`
                ).join('') || `<tr><td class="p-2.5 text-center text-zinc-400">Sin tickets anulados en este cierre</td></tr>`}
              </tbody>
            </table>
          </div>

          ${c.notasArqueo || c.observaciones ? `
            <div class="border border-zinc-300 rounded p-3 bg-zinc-50 text-[11px] space-y-1">
              ${c.observaciones ? `<div><b>Observación Cajero:</b> ${this.esc(c.observaciones)}</div>` : ''}
              ${c.notasArqueo ? `<div><b>Observación Arqueadora (${this.esc(c.arqueadoPor || '')}):</b> ${this.esc(c.notasArqueo)}</div>` : ''}
            </div>` : ''}

          <div class="grid grid-cols-2 gap-12 pt-10 pb-2 text-center text-[11px] text-zinc-600">
            <div class="border-t border-zinc-400 pt-1.5">Firma Cajero (${this.esc(c.cajero)})</div>
            <div class="border-t border-zinc-400 pt-1.5">Firma Arqueadora / Administración (${this.esc(c.arqueadoPor || 'Control de Cajas')})</div>
          </div>
        </div>`;

      document.getElementById('adm-a4-overlay').classList.remove('hidden');
    },

    closeA4Sheet() {
      document.getElementById('adm-a4-overlay').classList.add('hidden');
    },

    async sendCurrentA4ToBackendPrinter() {
      if (!this.currentA4Payload) return;
      await this.api('/api/print', this.currentA4Payload);
      this.toast('Planilla enviada a impresora A4 / Carta configurada');
    },

    // =========================================================================
    // 2. ARTÍCULOS, PRECIOS POR SUCURSAL Y CARTELES DE OFERTA GÓNDOLA (75MM)
    // =========================================================================
    renderArticulos(box) {
      const branches = this.getRetailBranches();
      const q = this.artSearch.trim().toUpperCase();
      const all = this.db.articulos || [];
      const promos = this.db.promociones || [];
      const pendEtq = all.filter(a => a.activo !== false && a.pendienteEtiqueta);
      const filtered = all.filter(a => {
        if (this.artSector !== 'TODOS' && a.sector !== this.artSector) return false;
        if (!q) return true;
        return a.nombre.toUpperCase().includes(q) || a.codigoInterno.includes(q) || String(a.codigoBarras || '').includes(q);
      }).slice(0, 80);

      box.innerHTML = `
        <div class="max-w-7xl mx-auto space-y-3.5">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex flex-wrap items-center gap-2">
              <div class="inline-flex rounded bg-white border border-zinc-300 p-0.5 text-xs font-bold">
                <button onclick="CajasApp.artTab='matriz'; CajasApp.render();" class="px-3.5 py-1.5 rounded cursor-pointer ${this.artTab === 'matriz' ? 'btn-mignani' : 'text-zinc-700'}">Precios por Sucursal (${all.length})</button>
                <button onclick="CajasApp.artTab='promos'; CajasApp.render();" class="px-3.5 py-1.5 rounded cursor-pointer ${this.artTab === 'promos' ? 'btn-mignani' : 'text-zinc-700'}">Ofertas y Cartel 75mm (${promos.length})</button>
                <button onclick="CajasApp.artTab='historial'; CajasApp.render();" class="px-3.5 py-1.5 rounded cursor-pointer ${this.artTab === 'historial' ? 'btn-mignani' : 'text-zinc-700'}">Historial</button>
              </div>
              ${this.artTab === 'matriz' ? `
                <input type="text" value="${this.esc(this.artSearch)}" oninput="CajasApp.artSearch=this.value; CajasApp.render();"
                  placeholder="Buscar artículo o código..." class="w-60 px-3.5 py-1.5 rounded bg-white border border-zinc-300 text-xs font-bold outline-none" />
                <select onchange="CajasApp.artSector=this.value; CajasApp.render();" class="px-3 py-1.5 rounded bg-white border border-zinc-300 text-xs font-bold">
                  <option value="TODOS">Todos</option>
                  ${SECTORES.map(s => `<option value="${s}" ${this.artSector === s ? 'selected' : ''}>${s}</option>`).join('')}
                </select>` : ''}
            </div>
            <div class="flex flex-wrap gap-2 items-center">
              <select onchange="CajasApp.artLabelSucId=this.value;" title="Sucursal para precio de etiqueta/cartel" class="px-2.5 py-1.5 rounded bg-white border border-zinc-300 text-xs font-bold">
                ${branches.map(b => `<option value="${this.esc(b.id)}" ${this.artLabelSucId === b.id ? 'selected' : ''}>Góndola: ${this.esc(b.nombre)}</option>`).join('')}
              </select>
              ${pendEtq.length > 0 ? `
                <button onclick="CajasApp.printGondolaBatchChanged()" class="px-3.5 py-1.5 rounded bg-amber-400 hover:bg-amber-300 text-black text-xs font-bold uppercase cursor-pointer">
                  Imprimir ${pendEtq.length} Etiqueta(s) Góndola
                </button>` : ''}
              <button data-edit-only="true" onclick="CajasApp.openPromoAdminModal(null)" class="px-3.5 py-1.5 rounded btn-carbon text-xs font-bold uppercase cursor-pointer">+ Nueva Promo / Cantidad</button>
              <button data-edit-only="true" onclick="CajasApp.openBulkPriceModal()" class="px-3.5 py-1.5 rounded bg-white border border-zinc-300 text-xs font-bold uppercase cursor-pointer">% Ajuste Masivo</button>
              <button data-edit-only="true" onclick="CajasApp.openArticuloModal(null)" class="px-4 py-1.5 rounded btn-mignani text-xs font-bold uppercase cursor-pointer">+ Nuevo Artículo</button>
            </div>
          </div>

          ${this.artTab === 'matriz' ? `
            <div class="bg-white rounded border border-zinc-300 overflow-x-auto">
              <table class="w-full text-xs">
                <thead class="bg-zinc-900 text-white uppercase">
                  <tr>
                    <th class="text-left px-4 py-2.5">Código</th>
                    <th class="text-left px-3 py-2.5 min-w-[220px]">Artículo</th>
                    <th class="text-left px-3 py-2.5">Sector</th>
                    ${branches.map(b => `<th class="text-right px-3 py-2.5 whitespace-nowrap">${this.esc(b.nombre)}</th>`).join('')}
                    <th class="text-right px-4 py-2.5">Góndola / Editar</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${filtered.map(a => {
                    const ps = a.preciosSucursal || {};
                    const artPromos = promos.filter(p => p.activa !== false && String(p.codigoInterno).toUpperCase() === String(a.codigoInterno).toUpperCase());
                    return `
                      <tr class="${a.pendienteEtiqueta ? 'bg-amber-50/40' : 'hover:bg-zinc-50'}">
                        <td class="mono px-4 py-2 text-zinc-500">${this.esc(a.codigoInterno)}</td>
                        <td class="px-3 py-2 font-bold">
                          ${this.esc(a.nombre)} <span class="text-[10px] text-zinc-400">/${a.esPesable ? 'kg' : 'un'}</span>
                          ${a.pendienteEtiqueta ? `<span class="ml-1 px-1.5 py-0.2 rounded bg-amber-300 text-amber-950 text-[9.5px] uppercase">Etiqueta pend.</span>` : ''}
                          ${artPromos.length ? `<span class="ml-1 px-1.5 py-0.2 rounded bg-emerald-100 text-emerald-800 border border-emerald-300 text-[9.5px] font-bold uppercase">OFERTA: ${this.esc(artPromos[0].nombre)}</span>` : ''}
                        </td>
                        <td class="px-3 py-2 text-zinc-500">${this.esc(a.sector)}</td>
                        ${branches.map(b => {
                          const val = ps[b.id] != null ? ps[b.id] : a.precioBase;
                          return `
                            <td class="px-3 py-1.5 text-right">
                              <input type="number" step="0.01" value="${val}"
                                onchange="CajasApp.saveInlineBranchPrice('${this.esc(a.codigoInterno)}', '${this.esc(b.id)}', this.value)"
                                class="inline-price-inp mono w-24 px-2 py-1 text-right font-bold rounded border border-zinc-300 focus:border-red-800 outline-none bg-zinc-50 focus:bg-white" />
                            </td>`;
                        }).join('')}
                        <td class="px-4 py-2 text-right whitespace-nowrap space-x-1">
                          <button onclick="CajasApp.printSingleGondolaLabel('${this.esc(a.codigoInterno)}')" class="px-2.5 py-1 rounded btn-carbon font-bold cursor-pointer" title="Imprimir fleje o cartel de 75mm en comandera">${artPromos.length ? 'Cartel 75mm' : 'Góndola'}</button>
                          <button data-edit-only="true" onclick="CajasApp.openArticuloModal('${this.esc(a.codigoInterno)}')" class="px-2.5 py-1 rounded bg-zinc-100 border border-zinc-300 font-bold cursor-pointer">Editar</button>
                        </td>
                      </tr>`;
                  }).join('')}
                </tbody>
              </table>
            </div>
          ` : this.artTab === 'promos' ? `
            <div class="bg-white rounded border border-zinc-300 overflow-hidden">
              <div class="px-4 py-2.5 bg-zinc-900 text-white flex justify-between items-center text-xs font-bold uppercase">
                <span>Promociones Automáticas y Carteles de Oferta para Góndola (80 × 75 mm)</span>
                <span class="text-[11px] font-normal text-zinc-400">El cartel de oferta sale de 75 mm de alto en la comandera térmica</span>
              </div>
              <table class="w-full text-xs">
                <thead class="bg-zinc-100 text-zinc-600 uppercase border-b border-zinc-200">
                  <tr>
                    <th class="text-left px-4 py-2.5">Promoción</th>
                    <th class="text-left px-3 py-2.5">Artículo</th>
                    <th class="text-left px-3 py-2.5">Regla Automática</th>
                    <th class="text-left px-3 py-2.5">Sucursal / Autorizó</th>
                    <th class="text-right px-4 py-2.5">Acciones</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${promos.map(pr => {
                    const sucObj = branches.find(b => b.id === pr.sucursalId);
                    let regla = '';
                    if (pr.tipoPromo === 'NXM') regla = `Lleva ${pr.lleva} y paga ${pr.paga}`;
                    else if (pr.tipoPromo === 'SEGUNDA_UNIDAD_PCT') regla = `2da unidad -${pr.pctDescuento}%`;
                    else regla = `Desde ${pr.cantidadMinima} ${pr.unidad} → ${this.fmtMoney(pr.nuevoPrecioUnitario)} /${(pr.unidad || 'un').toLowerCase()}`;
                    return `
                      <tr>
                        <td class="px-4 py-2.5 font-bold">${this.esc(pr.nombre)} ${pr.activa === false ? '<span class="text-red-700">(Pausada)</span>' : ''}</td>
                        <td class="px-3 py-2.5 font-bold">${this.esc(pr.articuloNombre)} <span class="mono text-zinc-400">(${this.esc(pr.codigoInterno)})</span></td>
                        <td class="px-3 py-2.5 font-bold text-red-800">${this.esc(regla)}</td>
                        <td class="px-3 py-2.5 text-zinc-500">${pr.sucursalId === 'TODAS' ? 'Todas las sucursales' : this.esc(sucObj ? sucObj.nombre : pr.sucursalId)} · ${this.esc(pr.autorizadoPor || 'Admin')}</td>
                        <td class="px-4 py-2.5 text-right whitespace-nowrap space-x-1">
                          <button onclick="CajasApp.printSingleGondolaLabel('${this.esc(pr.codigoInterno)}')" class="px-2.5 py-1 rounded btn-carbon font-bold cursor-pointer">Cartel 75mm</button>
                          <button data-edit-only="true" onclick="CajasApp.openPromoAdminModal('${this.esc(pr.id)}')" class="px-2.5 py-1 rounded bg-zinc-100 border border-zinc-300 font-bold cursor-pointer">Editar</button>
                          <button data-edit-only="true" onclick="CajasApp.deletePromoAdmin('${this.esc(pr.id)}')" class="px-2.5 py-1 rounded bg-red-50 border border-red-200 text-red-800 font-bold cursor-pointer">Eliminar</button>
                        </td>
                      </tr>`;
                  }).join('') || `<tr><td colspan="5" class="py-8 text-center text-zinc-400">Sin promociones configuradas</td></tr>`}
                </tbody>
              </table>
            </div>
          ` : `
            <div class="bg-white rounded border border-zinc-300 overflow-hidden">
              <table class="w-full text-xs">
                <thead class="bg-zinc-900 text-white uppercase">
                  <tr><th class="text-left px-4 py-2.5">Fecha</th><th class="text-left px-3 py-2.5">Artículo</th><th class="text-left px-3 py-2.5">Sucursal</th><th class="text-right px-3 py-2.5">Anterior</th><th class="text-right px-3 py-2.5">Nuevo</th><th class="text-left px-4 py-2.5">Usuario</th></tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${(this.db.historialPrecios || []).map(h => {
                    const sb = branches.find(b => b.id === h.sucursalId);
                    return `
                    <tr>
                      <td class="mono px-4 py-2.5 text-zinc-500">${this.esc(h.fechaHora)}</td>
                      <td class="px-3 py-2.5 font-bold">${this.esc(h.nombre)}</td>
                      <td class="px-3 py-2.5 font-bold">${this.esc(sb ? sb.nombre : h.sucursalId)}</td>
                      <td class="mono px-3 py-2.5 text-right text-zinc-500">${this.fmtMoney(h.precioAnterior)}</td>
                      <td class="mono px-3 py-2.5 text-right font-bold text-red-800">${this.fmtMoney(h.precioNuevo)}</td>
                      <td class="px-4 py-2.5">${this.esc(h.usuario)}</td>
                    </tr>`;
                  }).join('') || `<tr><td colspan="6" class="py-8 text-center text-zinc-400">Sin cambios registrados</td></tr>`}
                </tbody>
              </table>
            </div>
          `}
        </div>`;
    },

    buildAdminGondolaLabel(art, sucId = '') {
      const targetSuc = sucId || this.artLabelSucId || ((this.getRetailBranches()[0] || {}).id) || 'SUC-01';
      const ps = art.preciosSucursal || {};
      const precioNormal = Number(ps[targetSuc] != null ? ps[targetSuc] : art.precioBase) || 0;
      const u = art.esPesable ? 'KG' : 'UN';
      const pr = (this.db.promociones || []).find(p =>
        p.activa !== false &&
        String(p.codigoInterno).toUpperCase() === String(art.codigoInterno).toUpperCase() &&
        (!p.sucursalId || p.sucursalId === 'TODAS' || p.sucursalId === targetSuc)
      );

      let esPromo = false;
      let promoTitulo = '';
      let promoCondicion = '';
      let promoDestacado = '';
      let promoSubdetalle = '';

      if (pr) {
        esPromo = true;
        promoTitulo = (pr.nombre || 'OFERTA ESPECIAL').toUpperCase();
        if (pr.tipoPromo === 'PRECIO_POR_CANTIDAD') {
          const minQ = Number(pr.cantidadMinima) || 2;
          const pUnit = Number(pr.nuevoPrecioUnitario) || precioNormal;
          promoCondicion = `LLEVANDO ${minQ} ${u} O MÁS`;
          promoDestacado = `${this.fmtMoney(pUnit)} /${u}`;
          promoSubdetalle = `Ahorra ${this.fmtMoney(Math.max(0, precioNormal - pUnit))} por cada ${u}`;
        } else if (pr.tipoPromo === 'NXM') {
          const ll = Number(pr.lleva) || 3;
          const pg = Number(pr.paga) || 2;
          const pEf = ll > 0 ? Math.round((precioNormal * pg) / ll) : precioNormal;
          promoCondicion = `LLEVANDO ${ll} UNIDADES PAGA ${pg}`;
          promoDestacado = `${this.fmtMoney(pEf)} c/u`;
          promoSubdetalle = `Llevando ${ll} un. (${ll} un. por ${this.fmtMoney(precioNormal * pg)})`;
        } else if (pr.tipoPromo === 'SEGUNDA_UNIDAD_PCT') {
          const pct = Number(pr.pctDescuento) || 50;
          const segP = Math.round(precioNormal * (1 - pct / 100));
          const pEf = Math.round((precioNormal + segP) / 2);
          promoCondicion = `LLEVANDO 2 UNIDADES IGUALES`;
          promoDestacado = `${this.fmtMoney(pEf)} c/u`;
          promoSubdetalle = `2da unidad al -${pct}% (${this.fmtMoney(segP)})`;
        }
      }

      return {
        codigoInterno: art.codigoInterno,
        codigoBarras: art.codigoBarras || art.codigoInterno,
        nombre: art.nombre,
        sector: art.sector || '',
        precio: precioNormal,
        precioNormal,
        unidad: u,
        esPromo,
        promoTexto: pr ? pr.nombre : '',
        promoTitulo,
        promoCondicion,
        promoDestacado,
        promoSubdetalle,
        fecha: new Date().toLocaleDateString('es-AR')
      };
    },

    async printSingleGondolaLabel(ci, sucId = '') {
      const art = (this.db.articulos || []).find(a => String(a.codigoInterno).toUpperCase() === String(ci).toUpperCase());
      if (!art) return;
      const lbl = this.buildAdminGondolaLabel(art, sucId);
      const res = await this.api('/api/print', {
        format: 'GONDOLA_LABELS',
        empresa: 'MIGNANI — CARNES PREMIADAS',
        banner: lbl.esPromo ? 'CARTEL OFERTA GÓNDOLA 75MM' : 'ETIQUETA DE GÓNDOLA',
        labels: [lbl]
      });
      await this.api('/api/articulos/marcar-etiquetas-impresas', { codigos: [art.codigoInterno] });
      await this.reload();
      this.render();
      if (res && res.simulated) this.openVirtualPrinterDrawer();
      this.toast(lbl.esPromo ? `Cartel de oferta (75mm) enviado a comandera (${art.nombre})` : `Etiqueta de góndola enviada a comandera (${art.nombre})`);
    },

    async printGondolaBatchChanged() {
      const pend = (this.db.articulos || []).filter(a => a.activo !== false && a.pendienteEtiqueta);
      if (!pend.length) return;
      const labels = pend.map(art => this.buildAdminGondolaLabel(art, art.ultimoCambioSucursal || this.artLabelSucId));
      const res = await this.api('/api/print', { format: 'GONDOLA_LABELS', empresa: 'MIGNANI — CARNES PREMIADAS', banner: `LOTE GÓNDOLA (${labels.length})`, labels });
      await this.api('/api/articulos/marcar-etiquetas-impresas', { codigos: pend.map(a => a.codigoInterno) });
      await this.reload();
      this.render();
      if (res && res.simulated) this.openVirtualPrinterDrawer();
      this.toast(`${labels.length} etiquetas/carteles impresos en comandera`);
    },

    openPromoAdminModal(promoId = null) {
      const branches = this.getRetailBranches();
      const existing = promoId ? (this.db.promociones || []).find(p => p.id === promoId) : null;
      const arts = (this.db.articulos || []).filter(a => a.activo !== false);
      let selectedArt = existing ? (arts.find(a => a.codigoInterno === existing.codigoInterno) || arts[0]) : arts[0];

      this.openModal(existing ? 'Editar Promoción / Cartel 75mm' : 'Nueva Promoción / Precio por Cantidad (Cartel 75mm)', `
        <form id="adm-promo-form" class="space-y-3 text-xs">
          <div>
            <label class="block font-bold uppercase text-zinc-600 mb-1">Buscar Artículo *</label>
            <input type="hidden" name="codigoInterno" id="adm-prm-ci" value="${selectedArt ? this.esc(selectedArt.codigoInterno) : ''}" />
            <input type="text" id="adm-prm-q" value="${existing ? this.esc(existing.articuloNombre) : ''}" placeholder="Nombre o código..." class="w-full px-3 py-2 rounded border border-zinc-800 font-bold" />
            <div id="adm-prm-list" class="mt-1 max-h-28 overflow-y-auto border border-zinc-300 rounded divide-y divide-zinc-200 bg-white"></div>
          </div>
          <div class="grid grid-cols-2 gap-2.5">
            <select name="tipoPromo" id="adm-prm-tipo" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold">
              <option value="PRECIO_POR_CANTIDAD" ${(!existing || existing.tipoPromo === 'PRECIO_POR_CANTIDAD') ? 'selected' : ''}>Precio x Cantidad / Mayorista</option>
              <option value="NXM" ${(existing && existing.tipoPromo === 'NXM') ? 'selected' : ''}>Lleva N y Paga M (Ej: 3x2)</option>
              <option value="SEGUNDA_UNIDAD_PCT" ${(existing && existing.tipoPromo === 'SEGUNDA_UNIDAD_PCT') ? 'selected' : ''}>2da Unidad con % Descuento</option>
            </select>
            <select name="sucursalId" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold">
              <option value="TODAS" ${(!existing || existing.sucursalId === 'TODAS') ? 'selected' : ''}>Todas las Sucursales</option>
              ${branches.map(b => `<option value="${this.esc(b.id)}" ${(existing && existing.sucursalId === b.id) ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
            </select>
          </div>
          <div id="adm-prm-dyn" class="bg-zinc-50 border border-zinc-300 rounded p-3"></div>
          <div class="grid grid-cols-2 gap-2.5 items-center">
            <input name="nombre" value="${this.esc(existing ? existing.nombre : '')}" placeholder="Título del cartel (ej: OFERTA 3x2)" class="px-3 py-2 rounded border border-zinc-300 font-bold" />
            <label class="flex items-center gap-2 font-bold"><input type="checkbox" name="activa" ${(!existing || existing.activa !== false) ? 'checked' : ''} /> Activa</label>
          </div>
          <button type="submit" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Guardar Promoción</button>
        </form>`, 'max-w-lg');

      const qInp = document.getElementById('adm-prm-q');
      const ciInp = document.getElementById('adm-prm-ci');
      const listEl = document.getElementById('adm-prm-list');
      const tipoSel = document.getElementById('adm-prm-tipo');
      const dynEl = document.getElementById('adm-prm-dyn');

      const paintDyn = () => {
        const t = tipoSel.value;
        const uLbl = (selectedArt && selectedArt.esPesable) ? 'KG' : 'UN';
        const baseP = selectedArt ? Number(selectedArt.precioBase) || 1000 : 1000;
        if (t === 'NXM') {
          dynEl.innerHTML = `<div class="grid grid-cols-2 gap-2.5"><div><label class="block font-bold mb-1">Lleva *</label><input name="lleva" type="number" min="2" value="${existing && existing.lleva ? existing.lleva : 3}" class="mono w-full px-3 py-1.5 rounded border border-zinc-300 bg-white font-bold"/></div><div><label class="block font-bold mb-1">Paga *</label><input name="paga" type="number" min="1" value="${existing && existing.paga ? existing.paga : 2}" class="mono w-full px-3 py-1.5 rounded border border-zinc-300 bg-white font-bold"/></div></div>`;
        } else if (t === 'SEGUNDA_UNIDAD_PCT') {
          dynEl.innerHTML = `<div><label class="block font-bold mb-1">% Descuento en 2da Unidad *</label><input name="pctDescuento" type="number" min="5" max="100" value="${existing && existing.pctDescuento ? existing.pctDescuento : 50}" class="mono w-full px-3 py-1.5 rounded border border-zinc-300 bg-white font-bold"/></div>`;
        } else {
          dynEl.innerHTML = `<div class="grid grid-cols-2 gap-2.5"><div><label class="block font-bold mb-1">Cantidad Mínima (${uLbl}) *</label><input name="cantidadMinima" type="number" step="${uLbl === 'KG' ? '0.1' : '1'}" min="0.5" value="${existing && existing.cantidadMinima ? existing.cantidadMinima : 3}" class="mono w-full px-3 py-1.5 rounded border border-zinc-300 bg-white font-bold"/></div><div><label class="block font-bold mb-1">Nuevo Precio /${uLbl} ($) *</label><input name="nuevoPrecioUnitario" type="number" step="0.01" min="1" value="${existing && existing.nuevoPrecioUnitario ? existing.nuevoPrecioUnitario : Math.round((baseP * 0.9) / 50) * 50}" class="mono w-full px-3 py-1.5 rounded border border-zinc-300 bg-white font-bold text-red-800"/></div></div>`;
        }
      };

      const paintArts = () => {
        const q = qInp.value.trim().toUpperCase();
        const m = (!q ? arts.slice(0, 20) : arts.filter(a => a.nombre.toUpperCase().includes(q) || a.codigoInterno.includes(q)).slice(0, 25));
        listEl.innerHTML = m.map(a => `<div data-ci="${this.esc(a.codigoInterno)}" class="adm-prm-row px-3 py-1.5 flex justify-between cursor-pointer ${selectedArt && selectedArt.codigoInterno === a.codigoInterno ? 'bg-red-800 text-white font-bold' : 'hover:bg-zinc-100'}"><span class="truncate">${this.esc(a.nombre)}</span><span class="mono ml-2">${this.fmtMoney(a.precioBase)}</span></div>`).join('');
        listEl.querySelectorAll('.adm-prm-row').forEach(r => {
          r.onclick = () => {
            selectedArt = arts.find(x => x.codigoInterno === r.getAttribute('data-ci')) || selectedArt;
            ciInp.value = selectedArt.codigoInterno;
            if (selectedArt.esPesable && tipoSel.value !== 'PRECIO_POR_CANTIDAD') tipoSel.value = 'PRECIO_POR_CANTIDAD';
            paintArts(); paintDyn();
          };
        });
      };

      qInp.oninput = paintArts;
      tipoSel.onchange = paintDyn;
      paintArts(); paintDyn();

      document.getElementById('adm-promo-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        await this.api('/api/promociones/guardar', {
          id: existing ? existing.id : '',
          codigoInterno: fd.get('codigoInterno'),
          nombre: fd.get('nombre'),
          tipoPromo: fd.get('tipoPromo'),
          sucursalId: fd.get('sucursalId'),
          lleva: Number(fd.get('lleva')) || 0,
          paga: Number(fd.get('paga')) || 0,
          cantidadMinima: Number(fd.get('cantidadMinima')) || 0,
          nuevoPrecioUnitario: Number(fd.get('nuevoPrecioUnitario')) || 0,
          pctDescuento: Number(fd.get('pctDescuento')) || 0,
          activa: fd.get('activa') === 'on',
          autorizadoPor: this.getAdminActorName()
        });
        this.closeModal();
        this.artTab = 'promos';
        await this.reload();
        this.render();
        this.toast('Promoción guardada y sincronizada con las cajas');
      };
    },

    async deletePromoAdmin(id) {
      await this.api('/api/promociones/eliminar', { id, autorizadoPor: this.getAdminActorName() });
      await this.reload();
      this.render();
      this.toast('Promoción eliminada');
    },

    async saveInlineBranchPrice(ci, sucId, val) {
      const num = Number(val);
      if (!(num > 0)) return;
      await this.api('/api/articulos/precio-sucursal', { codigoInterno: ci, sucursalId: sucId, nuevoPrecio: num, usuario: this.getAdminActorName(), origen: 'Panel Unificado' });
      await this.reload();
      this.toast('Precio actualizado y sincronizado');
    },

    openArticuloModal(ci = null) {
      const branches = this.getRetailBranches();
      const art = ci ? (this.db.articulos || []).find(a => a.codigoInterno === ci) : null;
      const ps = (art && art.preciosSucursal) || {};

      this.openModal(art ? art.nombre : 'Alta de Artículo', `
        <form id="adm-art-form" class="space-y-3.5 text-xs">
          <div class="grid grid-cols-3 gap-2">
            <input name="codigoInterno" value="${this.esc(art ? art.codigoInterno : '')}" ${art ? 'readonly' : ''} placeholder="Código (auto)" class="mono px-3 py-2 rounded border border-zinc-300 bg-zinc-50 font-bold" />
            <input name="codigoBarras" value="${this.esc(art ? art.codigoBarras : '')}" placeholder="Barras o PLU" class="mono px-3 py-2 rounded border border-zinc-300 font-bold" />
            <select name="rubro" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold">
              ${[['CARNE', 'Carne'], ['FIAMBRE', 'Fiambre'], ['VERDURA', 'Verduras'], ['PANADERIA', 'Panadería'], ['ALMACEN', 'Almacén']].map(([k, lbl]) => `<option value="${k}" ${(art && art.rubro === k) ? 'selected' : ''}>${lbl}</option>`).join('')}
            </select>
          </div>
          <input name="nombre" required value="${this.esc(art ? art.nombre : '')}" placeholder="Descripción del artículo *" class="w-full px-3 py-2 rounded border border-zinc-300 font-bold uppercase" />
          <div class="flex items-center justify-between">
            <label class="flex items-center gap-2 font-bold"><input type="checkbox" name="esPesable" ${(art && art.esPesable) ? 'checked' : ''} /> Pesable por KG</label>
            <div class="flex items-center gap-2">
              <span class="font-bold">Base $</span>
              <input id="art-base-p" name="precioBase" type="number" step="0.01" min="1" required value="${art ? art.precioBase : 5000}" class="mono w-28 px-2.5 py-1.5 rounded border border-zinc-300 font-bold" />
              <button type="button" onclick="document.querySelectorAll('.suc-p-inp').forEach(i=>i.value=document.getElementById('art-base-p').value)" class="px-2.5 py-1.5 rounded bg-zinc-200 font-bold cursor-pointer">Copiar a todas</button>
            </div>
          </div>
          <div class="grid grid-cols-3 gap-2 bg-zinc-50 p-3 rounded border border-zinc-300 max-h-52 overflow-y-auto">
            ${branches.map(b => `<div><label class="block text-[11px] font-bold text-zinc-600 mb-1 truncate">${this.esc(b.nombre)}</label><input data-suc="${this.esc(b.id)}" type="number" step="0.01" min="1" required value="${ps[b.id] != null ? ps[b.id] : (art ? art.precioBase : 5000)}" class="suc-p-inp mono w-full px-2.5 py-1.5 rounded border border-zinc-300 bg-white font-bold" /></div>`).join('')}
          </div>
          <button type="submit" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Guardar Artículo</button>
        </form>`);

      document.getElementById('adm-art-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const preciosSucursal = {};
        document.querySelectorAll('.suc-p-inp').forEach(inp => { preciosSucursal[inp.getAttribute('data-suc')] = Number(inp.value) || 0; });
        await this.api('/api/articulos/guardar', { codigoInterno: fd.get('codigoInterno'), codigoBarras: fd.get('codigoBarras'), nombre: String(fd.get('nombre') || '').toUpperCase(), rubro: fd.get('rubro'), iva: 21, esPesable: fd.get('esPesable') === 'on', precioBase: Number(fd.get('precioBase')) || 0, preciosSucursal, usuario: this.getAdminActorName() });
        this.closeModal();
        await this.reload();
        this.render();
      };
    },

    openBulkPriceModal() {
      const branches = this.getRetailBranches();
      this.openModal('Ajuste Masivo de Precios', `
        <form id="bulk-p-form" class="space-y-3 text-xs">
          <div class="grid grid-cols-2 gap-2.5">
            <select name="sucursalId" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option value="TODAS">Todas las Sucursales</option>${branches.map(b => `<option value="${this.esc(b.id)}">${this.esc(b.nombre)}</option>`).join('')}</select>
            <select name="rubro" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option value="TODOS">Todos los Sectores</option><option value="CARNE">Carne</option><option value="FIAMBRE">Fiambre</option><option value="VERDURA">Verduras</option><option value="PANADERIA">Panadería</option><option value="ALMACEN">Almacén</option></select>
          </div>
          <div class="grid grid-cols-2 gap-2.5">
            <input name="porcentaje" type="number" step="0.5" value="5" placeholder="Variación %" class="mono px-3 py-2 rounded border border-zinc-300 font-bold text-base" />
            <select name="copiarDesdeSucursal" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option value="">Sobre lista actual</option>${branches.map(b => `<option value="${this.esc(b.id)}">Copiar de ${this.esc(b.nombre)}</option>`).join('')}</select>
          </div>
          <button type="submit" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Aplicar</button>
        </form>`, 'max-w-md');

      document.getElementById('bulk-p-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const res = await this.api('/api/articulos/ajuste-masivo', { sucursalId: fd.get('sucursalId'), rubro: fd.get('rubro'), porcentaje: Number(fd.get('porcentaje')) || 0, copiarDesdeSucursal: fd.get('copiarDesdeSucursal'), usuario: this.getAdminActorName() });
        this.closeModal();
        await this.reload();
        this.render();
        this.toast(`${res.afectados} artículos actualizados`);
      };
    },

    // =========================================================================
    // 3. OPERADORES DE CAJA, LLAVEROS DE SUPERVISOR, ARCA Y AUDITORÍA POS
    // =========================================================================
    renderSeguridad(box) {
      const users = this.db.usuarios || [];
      const arca = this.db.arcaConfig || {};
      const logs = this.db.auditoria || [];

      box.innerHTML = `
        <div class="max-w-7xl mx-auto space-y-4">
          <div class="flex items-center justify-between">
            <div class="inline-flex rounded bg-white border border-zinc-300 p-0.5 text-xs font-bold">
              <button onclick="CajasApp.secTab='auditoria'; CajasApp.render();" class="px-4 py-1.5 rounded cursor-pointer ${this.secTab === 'auditoria' ? 'btn-mignani' : 'text-zinc-700'}">Auditoría de Cajas (${logs.length})</button>
              <button onclick="CajasApp.secTab='usuarios'; CajasApp.render();" class="px-4 py-1.5 rounded cursor-pointer ${this.secTab === 'usuarios' ? 'btn-mignani' : 'text-zinc-700'}">Cajeros y Llaveros (${users.length})</button>
              <button onclick="CajasApp.secTab='arca'; CajasApp.render();" class="px-4 py-1.5 rounded cursor-pointer ${this.secTab === 'arca' ? 'btn-mignani' : 'text-zinc-700'}">Facturación ARCA</button>
            </div>
            ${this.secTab === 'usuarios' ? `<button data-edit-only="true" onclick="CajasApp.openUserModal(null)" class="px-4 py-1.5 rounded btn-mignani text-xs font-bold uppercase cursor-pointer">+ Nuevo Cajero / Encargado</button>` : ''}
          </div>

          ${this.secTab === 'auditoria' ? `
            <div class="bg-white rounded border border-zinc-300 overflow-hidden">
              <table class="w-full text-xs">
                <thead class="bg-zinc-900 text-white uppercase">
                  <tr><th class="text-left px-4 py-2.5">Fecha y Hora</th><th class="text-left px-3 py-2.5">Operador / Encargado</th><th class="text-left px-3 py-2.5">Evento</th><th class="text-left px-4 py-2.5">Detalle Grabado</th></tr>
                </thead>
                <tbody class="divide-y divide-zinc-200">
                  ${logs.map(l => {
                    const warn = this.isWarningAudit(l.accion);
                    return `
                      <tr class="${warn ? 'bg-red-50/70' : ''}">
                        <td class="mono px-4 py-2.5 text-zinc-500 whitespace-nowrap">${this.esc(l.fechaHora)}</td>
                        <td class="px-3 py-2.5 font-bold">${this.esc(l.usuario)}</td>
                        <td class="px-3 py-2.5"><span class="px-2 py-0.5 rounded text-[10px] font-bold ${warn ? 'bg-red-800 text-white' : 'bg-zinc-200 text-zinc-800'}">${this.esc(l.accion)}</span></td>
                        <td class="px-4 py-2.5 text-zinc-700">${this.esc(l.detalle)}</td>
                      </tr>`;
                  }).join('') || `<tr><td colspan="4" class="p-8 text-center text-zinc-400">Sin eventos registrados en terminales POS</td></tr>`}
                </tbody>
              </table>
            </div>
          ` : this.secTab === 'usuarios' ? `
            <div class="grid grid-cols-1 md:grid-cols-2 gap-3.5">
              ${users.map(u => {
                const isSup = u.rol === 'ADMIN' || u.rol === 'SUPERVISOR';
                return `
                  <div class="bg-white rounded border border-zinc-300 p-4 flex flex-col justify-between gap-3">
                    <div class="flex items-start justify-between">
                      <div>
                        <span class="px-2 py-0.5 rounded text-[10px] font-bold uppercase ${isSup ? 'bg-red-800 text-white' : 'bg-zinc-200 text-zinc-800'}">${this.esc(u.rol)}</span>
                        <div class="text-sm font-bold mt-1">${this.esc(u.nombre)}</div>
                        <div class="text-xs text-zinc-500">Usuario: <b class="mono">${this.esc(u.username)}</b> · Cambiar precios en sucursal: <b>${u.cambiarPreciosSucursal ? 'Sí' : 'No'}</b></div>
                      </div>
                      <button data-edit-only="true" onclick="CajasApp.openUserModal('${this.esc(u.id)}')" class="px-2.5 py-1 rounded bg-zinc-100 border border-zinc-300 text-xs font-bold cursor-pointer">Editar</button>
                    </div>
                    ${isSup ? `
                      <div class="bg-zinc-50 rounded p-3 text-center space-y-2 border border-zinc-200">
                        ${u.llaveroCodigo ? `<svg class="barcode-svg mx-auto" data-code="${this.esc(u.llaveroCodigo)}"></svg>` : `<div class="text-xs text-red-700 font-bold py-2">Sin llavero activo</div>`}
                        <div class="flex justify-center gap-2">
                          ${u.llaveroCodigo ? `<button onclick="CajasApp.printKeychainThermal('${this.esc(u.id)}')" class="px-3 py-1 rounded btn-carbon text-xs font-bold cursor-pointer">Imprimir Llavero</button>` : ''}
                          <button data-edit-only="true" onclick="CajasApp.regenerarLlavero('${this.esc(u.id)}', false)" class="px-3 py-1 rounded bg-white border border-zinc-300 text-xs font-bold cursor-pointer">Generar Nuevo</button>
                        </div>
                      </div>` : ''}
                  </div>`;
              }).join('')}
            </div>
          ` : `
            <div class="space-y-4 max-w-xl">
              <div class="bg-white rounded border-2 ${this.arcaOnline ? 'border-emerald-400' : 'border-amber-400'} p-4 flex items-center justify-between text-xs">
                <div>
                  <div class="font-bold uppercase">${this.arcaOnline ? 'Conexión ARCA en Línea' : 'Contingencia ARCA Sin Conexión'}</div>
                  <div class="text-zinc-500 mt-0.5">Facturas pendientes en cola offline: <b class="mono text-zinc-900">${this.arcaColaPendientes}</b></div>
                </div>
                <button type="button" data-edit-only="true" onclick="CajasApp.toggleArcaOffline(${!arca.simularSinConexion})"
                  class="px-3 py-1.5 rounded font-bold uppercase cursor-pointer ${arca.simularSinConexion ? 'bg-emerald-700 text-white' : 'btn-carbon'}">
                  ${arca.simularSinConexion ? 'Reconectar y Emitir Cola' : 'Simular Corte ARCA'}
                </button>
              </div>
              <form id="arca-cfg-form" class="bg-white rounded border border-zinc-300 p-5 space-y-3 text-xs">
                <div class="grid grid-cols-2 gap-2.5">
                  <select name="modo" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option value="HOMOLOGACION" ${arca.modo !== 'PRODUCCION' ? 'selected' : ''}>Homologación (Prueba)</option><option value="PRODUCCION" ${arca.modo === 'PRODUCCION' ? 'selected' : ''}>Producción</option></select>
                  <input name="cuit" value="${this.esc(arca.cuit || '')}" placeholder="CUIT" class="mono px-3 py-2 rounded border border-zinc-300 font-bold" />
                </div>
                <input name="razonSocial" value="${this.esc(arca.razonSocial || '')}" placeholder="Razón Social" class="w-full px-3 py-2 rounded border border-zinc-300 font-bold" />
                <select name="condicionIva" class="w-full px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option ${arca.condicionIva === 'IVA Responsable Inscripto' ? 'selected' : ''}>IVA Responsable Inscripto</option><option ${arca.condicionIva === 'Responsable Monotributo' ? 'selected' : ''}>Responsable Monotributo</option></select>
                <input name="domicilioFiscal" value="${this.esc(arca.domicilioFiscal || '')}" placeholder="Domicilio Comercial" class="w-full px-3 py-2 rounded border border-zinc-300" />
                <button type="submit" data-edit-only="true" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Guardar ARCA</button>
              </form>
            </div>
          `}
        </div>`;

      if (this.secTab === 'usuarios') {
        document.querySelectorAll('.barcode-svg').forEach(svg => {
          const code = svg.getAttribute('data-code') || '';
          if (window.JsBarcode) {
            try { JsBarcode(svg, code, { format: 'CODE128', width: 1.6, height: 38, displayValue: true, fontSize: 11, margin: 4 }); return; } catch (e) {}
          }
          svg.outerHTML = this.renderOfflineBarcodeSvg(code, 36, true);
        });
      }

      const arcaForm = document.getElementById('arca-cfg-form');
      if (arcaForm) {
        arcaForm.onsubmit = async (e) => {
          e.preventDefault();
          const fd = new FormData(arcaForm);
          await this.api('/api/arca/guardar', { modo: fd.get('modo'), cuit: fd.get('cuit'), razonSocial: fd.get('razonSocial'), condicionIva: fd.get('condicionIva'), domicilioFiscal: fd.get('domicilioFiscal') });
          await this.reload();
          this.toast('Configuración ARCA guardada');
        };
      }
    },

    openUserModal(id = null) {
      const u = id ? (this.db.usuarios || []).find(x => x.id === id) : null;
      this.openModal(u ? 'Editar Operador de Caja' : 'Nuevo Cajero / Encargado POS', `
        <form id="usr-form" class="space-y-3 text-xs">
          <input name="nombre" required value="${this.esc(u ? u.nombre : '')}" placeholder="Nombre completo *" class="w-full px-3 py-2 rounded border border-zinc-300 font-bold" />
          <div class="grid grid-cols-2 gap-2">
            <input name="username" required value="${this.esc(u ? u.username : '')}" placeholder="Usuario *" class="mono px-3 py-2 rounded border border-zinc-300 font-bold" />
            <select name="rol" class="px-3 py-2 rounded border border-zinc-300 bg-white font-bold"><option value="CAJERO" ${(u && u.rol === 'CAJERO') ? 'selected' : ''}>Cajero</option><option value="SUPERVISOR" ${(u && u.rol === 'SUPERVISOR') ? 'selected' : ''}>Encargado / Supervisor</option><option value="ADMIN" ${(u && u.rol === 'ADMIN') ? 'selected' : ''}>Administrador</option></select>
          </div>
          <input name="pin" type="password" placeholder="PIN ${u ? '(vacío = mantener)' : '*'}" class="mono w-full px-3 py-2 rounded border border-zinc-300 font-bold" />
          <label class="flex items-center gap-2 font-bold pt-1"><input type="checkbox" name="cambiarPreciosSucursal" ${(u && u.cambiarPreciosSucursal) ? 'checked' : ''} /> Puede cambiar precios en sucursal</label>
          <button type="submit" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Guardar</button>
        </form>`, 'max-w-sm');

      document.getElementById('usr-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        await this.api('/api/usuarios/guardar', { id: u ? u.id : '', nombre: fd.get('nombre'), username: fd.get('username'), rol: fd.get('rol'), pin: fd.get('pin'), cambiarPreciosSucursal: fd.get('cambiarPreciosSucursal') === 'on' });
        this.closeModal();
        await this.reload();
        this.render();
      };
    },

    async regenerarLlavero(id, revocar) {
      await this.api('/api/usuarios/regenerar-llavero', { id, revocar });
      await this.reload();
      this.render();
    },

    async printKeychainThermal(id) {
      const u = (this.db.usuarios || []).find(x => x.id === id);
      if (!u || !u.llaveroCodigo) return;
      const res = await this.api('/api/print', { empresa: 'MIGNANI — LLAVERO ENCARGADO', banner: u.rol, titulo: u.nombre, barcode: u.llaveroCodigo });
      await this.reload();
      if (res && res.simulated) this.openVirtualPrinterDrawer();
      this.toast('Llavero enviado a comandera');
    },

    async toggleArcaOffline(simularSinConexion) {
      const res = await this.api('/api/arca/estado-conexion', { simularSinConexion, usuario: this.getAdminActorName() });
      await this.reload();
      this.render();
      if (!simularSinConexion && res.procesadas > 0) {
        this.toast(`Reconectado: ${res.procesadas} factura(s) en cola emitida(s) e impresa(s)`);
      } else {
        this.toast(simularSinConexion ? 'Modo contingencia ARCA activo' : 'ARCA en línea');
      }
    },

    openPrinterConfigModal() {
      const pc = this.pcSettings || {};
      const printers = this.printers || ['SIMULADOR_VIRTUAL'];
      const realPrinters = printers.filter(p => p !== 'SIMULADOR_VIRTUAL');

      this.openModal('Configurar Impresoras de Administración (Térmica y A4)', `
        <form id="adm-printer-form" class="space-y-3.5 text-xs">
          <div>
            <label class="block font-bold uppercase text-zinc-600 mb-1">1. Impresora Térmica Comandera (Carteles 75mm y Llaveros)</label>
            <select name="printerName" class="w-full px-3 py-2 rounded border border-zinc-300 bg-white font-bold">
              ${printers.map(p => `<option value="${this.esc(p)}" ${pc.printerName === p ? 'selected' : ''}>${p === 'SIMULADOR_VIRTUAL' ? 'Comandera Virtual en Pantalla' : this.esc(p)}</option>`).join('')}
            </select>
          </div>
          <div>
            <label class="block font-bold uppercase text-zinc-600 mb-1">2. Impresora Hoja Grande A4 / Carta (Arqueos de Caja)</label>
            <select name="printerA4Name" class="w-full px-3 py-2 rounded border border-zinc-300 bg-white font-bold">
              <option value="VISTA_PREVIA_A4" ${(!pc.printerA4Name || pc.printerA4Name === 'VISTA_PREVIA_A4') ? 'selected' : ''}>Vista Previa Hoja A4 / PDF</option>
              ${realPrinters.map(p => `<option value="${this.esc(p)}" ${pc.printerA4Name === p ? 'selected' : ''}>${this.esc(p)}</option>`).join('')}
            </select>
          </div>
          <label class="flex items-center gap-2 font-bold"><input type="checkbox" name="escPosCut" ${pc.escPosCut !== false ? 'checked' : ''} /> Corte automático de papel en Comandera (ESC/POS)</label>
          <button type="submit" class="w-full py-2.5 rounded btn-mignani font-bold uppercase cursor-pointer">Guardar Impresoras</button>
        </form>`, 'max-w-md');

      document.getElementById('adm-printer-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const res = await this.api('/api/pc-settings', {
          printerName: fd.get('printerName'),
          printerA4Name: fd.get('printerA4Name'),
          escPosCut: fd.get('escPosCut') === 'on'
        });
        this.pcSettings = Object.assign(this.pcSettings, res.pcSettings);
        this.closeModal();
        this.toast('Impresoras guardadas');
      };
    },

    openVirtualPrinterDrawer() {
      const dr = document.getElementById('adm-printer-drawer');
      const list = (this.db && this.db.impresiones) || [];
      document.getElementById('adm-drawer-printer-status').textContent = `Térmica: ${(this.pcSettings && this.pcSettings.printerName) || 'VIRTUAL'} · 80MM`;
      document.getElementById('adm-printer-drawer-list').innerHTML = list.length === 0
        ? `<div class="text-center text-xs text-zinc-400 py-14">Sin impresiones recientes</div>`
        : list.map(entry => {
            const t = entry.ticket || {};
            if (t.format === 'GONDOLA_LABELS' && Array.isArray(t.labels)) {
              return t.labels.map(lbl => {
                const esPromo = !!lbl.esPromo || !!lbl.promoCondicion || !!lbl.promoTexto;
                if (esPromo) {
                  return `
                    <div class="bg-white text-zinc-950 border-[3.5px] border-zinc-950 p-1 shadow-lg" style="min-height: 284px; display: flex; flex-direction: column;">
                      <div class="border-[1.5px] border-zinc-950 flex-1 flex flex-col justify-between">
                        <div class="bg-zinc-950 text-white text-center py-2 px-2">
                          <div class="text-[9.5px] font-bold uppercase tracking-widest text-zinc-300">MIGNANI — OFERTA DESTACADA (80×75 MM)</div>
                          <div class="text-sm font-black uppercase tracking-wide mt-0.5">${this.esc(lbl.promoTitulo || 'OFERTA MIGNANI')}</div>
                        </div>
                        <div class="px-3 py-2.5 text-center space-y-2 flex-1 flex flex-col justify-center">
                          <div class="font-black text-base uppercase leading-tight text-zinc-950">${this.esc(lbl.nombre)}</div>
                          ${(lbl.promoCondicion || lbl.promoTexto) ? `
                            <div class="bg-zinc-100 border-2 border-zinc-950 py-1.5 px-2 text-xs font-black uppercase text-zinc-950 tracking-wide">
                              ${this.esc(lbl.promoCondicion || lbl.promoTexto)}
                            </div>` : ''}
                          <div class="mono text-4xl font-black text-zinc-950 tracking-tight py-1">
                            ${this.esc(lbl.promoDestacado || (this.fmtMoney(lbl.precio) + ' /' + (lbl.unidad || 'UN')))}
                          </div>
                          ${lbl.promoSubdetalle ? `<div class="text-[11px] font-bold text-zinc-900">${this.esc(lbl.promoSubdetalle)}</div>` : ''}
                          ${lbl.precioNormal > 0 ? `<div class="text-[10.5px] text-zinc-600">Precio normal: <b class="mono">${this.fmtMoney(lbl.precioNormal)} /${this.esc(lbl.unidad || 'UN')}</b></div>` : ''}
                        </div>
                        <div class="px-3 pb-2 text-center">
                          <div>${this.renderOfflineBarcodeSvg(lbl.codigoBarras || lbl.codigoInterno, 22, false)}</div>
                          <div class="mono text-[9.5px] font-bold text-zinc-700 flex justify-between pt-1 mt-1 border-t border-zinc-400">
                            <span>COD: ${this.esc(lbl.codigoInterno)}</span>
                            <span>75 MM ALTO</span>
                            <span>${this.esc(lbl.fecha || '')}</span>
                          </div>
                        </div>
                      </div>
                    </div>`;
                }
                return `
                  <div class="bg-white text-zinc-950 border-[2.5px] border-zinc-950 overflow-hidden shadow-md">
                    <div class="bg-zinc-950 text-white text-center font-bold py-1.5 px-2 text-xs uppercase tracking-wider">MIGNANI — CARNES PREMIADAS</div>
                    <div class="p-3.5 text-center space-y-2">
                      <div class="font-bold text-sm uppercase leading-tight text-zinc-950">${this.esc(lbl.nombre)}</div>
                      <div class="mono text-3xl font-bold text-zinc-950 tracking-tight pt-0.5">${this.esc(this.fmtMoney(lbl.precio) + ' /' + (lbl.unidad || 'UN'))}</div>
                      <div>${this.renderOfflineBarcodeSvg(lbl.codigoBarras || lbl.codigoInterno, 24, false)}</div>
                      <div class="mono text-[9.5px] font-bold text-zinc-600 flex justify-between pt-1 border-t border-zinc-300">
                        <span>COD: ${this.esc(lbl.codigoInterno)}</span>
                        <span>${this.esc(lbl.fecha || '')}</span>
                      </div>
                    </div>
                  </div>`;
              }).join('');
            }
            return `
              <div class="thermal-paper text-zinc-900 p-3.5 text-[11px] leading-snug space-y-1.5">
                <div class="text-center font-bold text-xs uppercase">${this.esc(t.empresa || 'MIGNANI')}</div>
                <div class="bg-zinc-950 text-white text-center font-bold py-1 px-1 text-[10.5px] uppercase">${this.esc(t.banner || 'COMPROBANTE')}</div>
                ${t.titulo ? `<div class="text-center font-bold text-xs pt-1">${this.esc(t.titulo)}</div>` : ''}
                ${(t.metaLines && t.metaLines.length) ? `<div class="border-t border-b border-zinc-400 py-1 space-y-0.5 text-[10px]">${t.metaLines.map(l => `<div>${this.esc(l)}</div>`).join('')}</div>` : ''}
                ${(t.sections || []).map(sec => `<div class="border-b border-dashed border-zinc-400 pb-1 space-y-0.5"><div class="font-bold text-[10px] uppercase">${this.esc(sec.title)}</div>${(sec.lines || []).map(ln => `<div class="text-[9.8px]">${this.esc(ln)}</div>`).join('')}</div>`).join('')}
                ${(t.totals || []).map(tot => `<div class="flex justify-between ${tot.highlight ? 'text-xs font-bold pt-1 border-t border-zinc-900' : 'text-[10px] font-semibold'}"><span>${this.esc(tot.label)}</span><span>${this.esc(tot.value)}</span></div>`).join('')}
                ${t.barcode ? `<div class="pt-1 text-center">${this.renderOfflineBarcodeSvg(t.barcode, 28, true)}</div>` : ''}
                ${t.footer ? `<div class="text-center text-[9.5px] text-zinc-600 pt-0.5">${this.esc(t.footer)}</div>` : ''}
              </div>`;
          }).join('');
      dr.classList.remove('hidden');
    },

    renderOfflineBarcodeSvg(text, height = 36, showLabel = true) {
      const PATS = [
        '11011001100','11001101100','11001100110','10010011000','10010001100','10001001100','10011001000','10011000100',
        '10001100100','11001001000','11001000100','11000100100','10110011100','10011011100','10011001110','10111001100',
        '10011101100','10011100110','11001110010','11001011100','11001001110','11011100100','11001110100','11101101110',
        '11101001100','11100101100','11100100110','11101100100','11100110100','11100110010','11011011000','11011000110',
        '11000110110','10100011000','10001011000','10001000110','10110001000','10001101000','10001100010','11010001000',
        '11000101000','11000100010','10110111000','10110001110','10001101110','10111011000','10111000110','10001110110',
        '11101110110','11010001110','11000101110','11011101000','11011100010','11011101110','11101011000','11101000110',
        '11100010110','11101101000','11101100010','11100011010','11101111010','11001000010','11110001010','10100110000',
        '10100001100','10010110000','10010000110','10000101100','10000100110','10110010000','10110000100','10011010000',
        '10011000010','10000110100','10000110010','11000010010','11001010000','11110111010','11000010100','10001111010',
        '10100111100','10010111100','10010011110','10111100100','10011110100','10011110010','11110100100','11110010100',
        '11110010010','11011011110','11011110110','11110110110','10101111000','10100011110','10001011110','10111101000',
        '10111100010','11110101000','11110100010','10111011110','10111101110','11101011110','11110101110','11010000100',
        '11010010000','11010011100','1100011101011'
      ];
      const s = String(text || '').trim();
      if (!s) return '';
      let bits = PATS[104], cs = 104;
      for (let i = 0; i < s.length; i++) {
        let ch = s.charCodeAt(i);
        if (ch < 32 || ch > 126) ch = 45;
        const code = ch - 32;
        bits += PATS[code];
        cs += code * (i + 1);
      }
      bits += PATS[cs % 103] + PATS[106];
      let rects = '';
      for (let i = 0; i < bits.length; i++) if (bits[i] === '1') rects += `<rect x="${i * 1.5}" y="0" width="1.5" height="${height}" fill="#000"/>`;
      return `<div><svg viewBox="0 0 ${bits.length * 1.5} ${height}" class="mx-auto max-w-full" style="height:${height}px">${rects}</svg>${showLabel ? `<div class="mono text-[11px] font-bold mt-1">${this.esc(s)}</div>` : ''}</div>`;
    }
  };

  document.addEventListener('DOMContentLoaded', () => window.CajasApp.init());
})();
