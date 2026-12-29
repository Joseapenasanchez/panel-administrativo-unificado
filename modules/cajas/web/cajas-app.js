// ============================================================================
// Módulo Administrativo "Cajas y Control de Sucursales" — Panel Unificado
// Diseño alineado al sistema administrativo (slate-50 / rounded-xl / Inter).
// ============================================================================
(function () {
  const fmtAr = new Intl.NumberFormat('es-AR', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const SECTORES = ['Carne', 'Fiambre', 'Verduras', 'Panadería', 'Almacén'];

  function normalizeCenterKey(s) {
    return String(s || '').trim().toLowerCase()
      .replace(/á/g, 'a').replace(/é/g, 'e').replace(/í/g, 'i')
      .replace(/ó/g, 'o').replace(/ú/g, 'u').replace(/ñ/g, 'n');
  }

  function isCentroReceptorName(nombre) {
    const k = normalizeCenterKey(nombre);
    return k.includes('casa central') || k.includes('cocina') || k.includes('decomiso')
      || k.includes('frigorifico') || k.includes('produccion') || k.includes('planta');
  }

  function normText(s) {
    return String(s || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim();
  }

  window.CajasApp = {
    db: null,
    pcSettings: {},
    printers: ['SIMULADOR_VIRTUAL'],
    revision: 0,
    currentMod: 'cajas',
    artSearch: '',
    artSector: 'TODOS',
    artTab: 'matriz',
    artViewMode: 'sucursal',
    artSucId: '',
    artLabelSucId: '',
    cajasFilter: 'TODAS',
    cajasSucFilter: 'TODAS',
    cajasCajeroFilter: '',
    ventasSucFilter: 'TODAS',
    ventasFechaFilter: (() => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; })(),
    ventasCanalFilter: 'TODOS',
    ventasSearch: '',
    secTab: 'auditoria',
    arcaConfigurada: false,
    arcaOnline: false,
    arcaColaPendientes: 0,
    cloudOnline: true,
    currentA4Payload: null,

    todayISO(d = new Date()) {
      const dt = d instanceof Date ? d : new Date(d);
      return `${dt.getFullYear()}-${String(dt.getMonth() + 1).padStart(2, '0')}-${String(dt.getDate()).padStart(2, '0')}`;
    },
    fmtMoney(n) { return '$ ' + fmtAr.format(Number(n) || 0); },
    fmtQty(q, u) {
      const n = Number(q) || 0;
      return u === 'KG'
        ? new Intl.NumberFormat('es-AR', { minimumFractionDigits: 3, maximumFractionDigits: 3 }).format(n)
        : String(Math.round(n * 100) / 100);
    },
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
      el.className = `px-4 py-2.5 rounded-xl shadow-lg text-xs font-semibold border ${ok ? 'bg-slate-900 border-slate-700 text-white' : 'bg-rose-600 border-rose-700 text-white'}`;
      el.textContent = msg;
      box.appendChild(el);
      setTimeout(() => el.remove(), 2800);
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
      const params = new URLSearchParams(window.location.search || '');
      this.vista = (params.get('vista') || 'arqueos').toLowerCase();
      if (window.SuiteContext && typeof window.SuiteContext.applyReadOnlyGuard === 'function') {
        try { await window.SuiteContext.applyReadOnlyGuard(this.vista === 'sistema-ventas' ? 'sistema-ventas' : 'cajas'); } catch (e) {}
      }
      this.applyVistaChrome();
      await this.reload();
      this.nav(this.vista === 'sistema-ventas' ? 'articulos' : 'cajas');
      setInterval(() => this.poll(), 2500);
    },

    applyVistaChrome() {
      const isSV = this.vista === 'sistema-ventas';
      const titleEl = document.getElementById('adm-page-title');
      const subEl = document.getElementById('adm-page-subtitle');
      if (titleEl) titleEl.textContent = isSV ? 'Sistema Ventas' : 'Cajas y Arqueos';
      if (subEl) subEl.textContent = isSV
        ? 'Artículos, listas de precios, ofertas, movimientos de cajeros, usuarios POS y configuración fiscal ARCA'
        : 'Monitor en tiempo real de cajas abiertas, cierres, arqueos y ventas por sucursal';

      const showMap = isSV
        ? { cajas: false, ventas: false, articulos: true, movimientos: true, seguridad: true }
        : { cajas: true, ventas: true, articulos: false, movimientos: false, seguridad: false };
      Object.keys(showMap).forEach(k => {
        const b = document.getElementById('tab-btn-' + k);
        if (b) b.style.display = showMap[k] ? '' : 'none';
      });
    },

    async syncCloudNow() {
      try {
        await this.api('/api/cloud/sync-now', {});
        await this.reload();
        this.render();
        this.toast('Datos de cajas y sucursales sincronizados');
      } catch (err) {
        this.toast(err.message, false);
      }
    },

    getRetailBranches() {
      return ((this.db && this.db.sucursales) || []).filter(s =>
        s && s.activa !== false
        && !s.esProduccion
        && !s.esCentroReceptor
        && s.esSucursalVenta !== false
        && !isCentroReceptorName(s.nombre)
      );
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
      const cloudPill = document.getElementById('cajas-cloud-pill');
      if (cloudPill) {
        cloudPill.textContent = this.cloudOnline ? 'Base unificada activa' : 'Modo local';
        cloudPill.className = this.cloudOnline
          ? 'px-2.5 py-0.5 rounded-full bg-emerald-50 border border-emerald-200 text-emerald-700 text-[11px] font-semibold'
          : 'px-2.5 py-0.5 rounded-full bg-amber-50 border border-amber-200 text-amber-700 text-[11px] font-semibold';
      }

      ['cajas', 'ventas', 'articulos', 'movimientos', 'seguridad'].forEach(id => {
        const btn = document.getElementById('tab-btn-' + id);
        if (!btn) return;
        const active = this.currentMod === id;
        btn.className = active
          ? 'px-3.5 py-1.5 text-xs font-semibold rounded-md bg-slate-900 text-white inline-flex items-center gap-1.5 cursor-pointer'
          : 'px-3.5 py-1.5 text-xs font-semibold rounded-md text-slate-600 hover:text-slate-900 inline-flex items-center gap-1.5 cursor-pointer';
      });
    },

    async poll() {
      try {
        const p = await this.api('/api/ping');
        const newConf = p.arcaConfigurada === true;
        const newOnline = p.arcaOnline === true;
        const newPend = Number(p.arcaColaPendientes) || 0;
        const revChanged = (p.revision && p.revision !== this.revision)
          || newConf !== this.arcaConfigurada || newOnline !== this.arcaOnline || newPend !== this.arcaColaPendientes;

        if (revChanged) {
          const activeEl = document.activeElement;
          const activeTag = activeEl ? activeEl.tagName : '';
          const modalOpen = !document.getElementById('adm-modal-overlay').classList.contains('hidden');
          const a4Open = !document.getElementById('adm-a4-overlay').classList.contains('hidden');
          const typingInput = (activeTag === 'INPUT' || activeTag === 'TEXTAREA' || activeTag === 'SELECT');
          await this.reload();
          if (!modalOpen && !a4Open && !typingInput) {
            if (this.currentMod === 'ventas' && document.getElementById('ventas-suc-tbody')) {
              this.paintVentasSucursalBody();
            } else if (this.currentMod === 'articulos' && this.artTab === 'matriz' && document.getElementById('adm-art-tbody')) {
              this.paintArticulosTableBody();
            } else {
              this.render();
            }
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
      this.arcaConfigurada = boot.arcaConfigurada === true;
      this.arcaOnline = boot.arcaOnline === true;
      this.arcaColaPendientes = Number(boot.arcaColaPendientes) || 0;
      this.cloudOnline = boot.cloudOnline !== false;
      if (!this.artLabelSucId || !this.artSucId) {
        const rb = this.getRetailBranches();
        if (rb.length > 0) {
          if (!this.artLabelSucId) this.artLabelSucId = rb[0].id;
          if (!this.artSucId) this.artSucId = rb[0].id;
        }
      }
      this.updateTopNav();
    },

    openModal(title, html, maxW = 'max-w-xl') {
      document.getElementById('adm-modal-title').textContent = title;
      document.getElementById('adm-modal-body').innerHTML = html;
      document.getElementById('adm-modal-card').className = `w-full ${maxW} bg-white rounded-2xl shadow-2xl border border-slate-200 overflow-hidden max-h-[92vh] flex flex-col`;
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

    isWarningAudit(accion) {
      return /INTENTO_|RECHAZADA|BLOQUEADO|ANULA|NOTA_DE_CREDITO|CANCELADO|PAUSA|EN_CONTRA|DIFERENCIA/.test(String(accion || ''));
    },

    render() {
      const box = document.getElementById('adm-content');
      if (!box || !this.db) return;
      if (this.currentMod === 'cajas') this.renderCajasArqueo(box);
      else if (this.currentMod === 'ventas') this.renderVentasSucursal(box);
      else if (this.currentMod === 'articulos') this.renderArticulos(box);
      else if (this.currentMod === 'movimientos') this.renderMovimientosCajeros(box);
      else if (this.currentMod === 'seguridad') this.renderSeguridad(box);

      const permMod = (this.vista === 'sistema-ventas') ? 'sistema-ventas' : 'cajas';
      if (window.SuiteContext && typeof window.SuiteContext.applyReadOnlyGuard === 'function') {
        window.SuiteContext.applyReadOnlyGuard(permMod);
      }
    },

    formatRetiroEstadoBadge(r) {
      if (!r || typeof r === 'string') return '';
      if (r.modificadoPorTesoreria) {
        const orig = Number(r.montoOriginal != null ? r.montoOriginal : r.monto);
        return `<span class="inline-block ml-1 px-1.5 py-0.5 rounded-full bg-amber-100 text-amber-900 border border-amber-300 text-[10px] font-semibold">Modificado por Tesorería (era ${this.fmtMoney(orig)})</span>`;
      }
      if (String(r.estadoTesoreria || '').toUpperCase() === 'RECIBIDO') {
        return `<span class="inline-block ml-1 px-1.5 py-0.5 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-[10px] font-semibold">Recibido Tesorería</span>`;
      }
      return `<span class="inline-block ml-1 px-1.5 py-0.5 rounded-full bg-slate-100 text-slate-700 border border-slate-300 text-[10px] font-semibold">Pendiente por recibir</span>`;
    },

    formatRetiroPlainText(r) {
      if (!r) return '';
      if (typeof r === 'string') return r;
      const base = `[${r.hora || ''}] #${r.numero || ''} ${r.concepto || 'Retiro'}: ${this.fmtMoney(r.monto)}`;
      if (r.modificadoPorTesoreria) {
        const orig = Number(r.montoOriginal != null ? r.montoOriginal : r.monto);
        return `${base} [Modificado por Tesorería · Era ${this.fmtMoney(orig)}]`;
      }
      if (String(r.estadoTesoreria || '').toUpperCase() === 'RECIBIDO') return `${base} [Recibido Tesorería]`;
      return `${base} [Pendiente por recibir]`;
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
      const ctaCteList = [];
      vMostrador.forEach(v => {
        let ccAmt = 0;
        (v.pagos || []).forEach(p => {
          const m = String(p.metodo || '').toUpperCase();
          const imp = Number(p.monto) || 0;
          if (m === 'EFECTIVO') efvoVentas += imp;
          else if (m === 'TARJETA' || m === 'DEBITO' || m === 'CREDITO') tarjVentas += imp;
          else if (m === 'TRANSFERENCIA' || m === 'QR') transfVentas += imp;
          else if (m === 'CUENTA_CORRIENTE') { ctaCteVentas += imp; ccAmt += imp; }
        });
        if (ccAmt > 0.009) {
          ctaCteList.push({ hora: v.hora || '', numero: v.numero || '', clienteNombre: v.clienteNombre || 'Cliente', monto: ccAmt });
        }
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
        efvoVentas, tarjVentas, transfVentas, ctaCteVentas, cobrosCtaEfvo, ctaCteList,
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

    formatCajeroMovTag(m) {
      if (!m || typeof m !== 'object') return '';
      const tit = String(m.cajaTitular || '').trim();
      const act = String(m.realizadoPor || m.cajero || '').trim();
      if (m.operadoPorOtroCajero || (tit && act && tit.toLowerCase() !== act.toLowerCase())) {
        return `Caja de ${tit} · Realizado por ${act}`;
      }
      return '';
    },

    formatCajeroCierreTag(c) {
      if (!c) return '';
      const tit = String(c.cajeroTitular || c.cajero || '').trim();
      const cer = String(c.cerradoPor || '').trim();
      if (c.operadoPorOtroCajero || (tit && cer && tit.toLowerCase() !== cer.toLowerCase())) {
        return `Caja de ${tit} · Cerrado por ${cer}`;
      }
      return tit || cer || '';
    },

    renderArqueoBadge(c) {
      const est = c.estadoArqueo || 'PENDIENTE_REVISION';
      if (est !== 'ARQUEADA') {
        return `<span class="px-2 py-0.5 rounded-full bg-amber-50 text-amber-700 border border-amber-200 text-[10px] font-semibold uppercase">Pendiente revisión</span>`;
      }
      const res = c.resultadoArqueo || 'CONTROLADA';
      if (res === 'CONTROLADA') {
        return `<span class="px-2 py-0.5 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-[10px] font-semibold uppercase">Controlada</span>`;
      }
      if (res === 'A_FAVOR') {
        return `<span class="px-2 py-0.5 rounded-full bg-blue-50 text-blue-700 border border-blue-200 text-[10px] font-semibold uppercase">A favor</span>`;
      }
      return `<span class="px-2 py-0.5 rounded-full bg-rose-50 text-rose-700 border border-rose-200 text-[10px] font-semibold uppercase">En contra</span>`;
    },

    // =========================================================================
    // 1. CAJAS Y ARQUEOS (Estética Panel Administrativo)
    // =========================================================================
    renderCajasArqueo(box) {
      const branches = this.getRetailBranches();
      const openList = this.getOpenCajasList();
      const allCierres = this.db.cierresCaja || [];
      const today = this.todayISO();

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
        else if (dif < -0.01) { row.vecesFaltante++; row.totalFaltante += Math.abs(dif); }
        else row.totalSobrante += dif;
        row.balanceNeto += dif;
      });
      const cajerosRanking = Object.values(cajeroMap)
        .filter(r => r.cierres > 0 || r.rol === 'CAJERO')
        .sort((a, b) => b.totalFaltante - a.totalFaltante || b.cierres - a.cierres);

      const ventasHoy = (this.db.ventas || []).filter(v => v.estado === 'ACTIVA' && !v.esDelivery && v.fecha === today);
      const totVendidoHoy = ventasHoy.reduce((a, v) => a + (Number(v.total) || 0), 0);

      const fiscalTitle = !this.arcaConfigurada
        ? 'Sin configurar'
        : (this.arcaOnline ? 'ARCA en línea' : 'Sin conexión');
      const fiscalSub = !this.arcaConfigurada
        ? 'Solo presupuestos habilitados'
        : `En cola: ${this.arcaColaPendientes} comprobante(s)`;
      const fiscalCls = !this.arcaConfigurada
        ? 'text-slate-600'
        : (this.arcaOnline ? 'text-emerald-700' : 'text-amber-700');

      box.innerHTML = `
        <section class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3 sm:gap-4">
          <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-slate-500">Cajas Abiertas Ahora</div>
            <div class="text-xl font-bold text-emerald-700 mt-1 tabular-nums">${openList.length}</div>
            <div class="text-[11px] text-slate-500 mt-1">En ${branches.length} sucursal(es) de venta</div>
          </div>
          <div class="bg-white border ${pendCount > 0 ? 'border-amber-300' : 'border-slate-200'} rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-slate-500">Por Arquear</div>
            <div class="text-xl font-bold ${pendCount > 0 ? 'text-amber-600' : 'text-slate-900'} mt-1 tabular-nums">${pendCount}</div>
            <div class="text-[11px] text-slate-500 mt-1">${arqCount} cierre(s) ya arqueado(s)</div>
          </div>
          <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-slate-500">Ventas Mostrador Hoy</div>
            <div class="text-xl font-bold text-slate-900 mt-1 tabular-nums truncate">${this.fmtMoney(totVendidoHoy)}</div>
            <div class="text-[11px] text-slate-500 mt-1">${ventasHoy.length} tickets emitidos hoy</div>
          </div>
          <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-slate-500">Facturación Fiscal (ARCA)</div>
            <div class="text-base font-bold ${fiscalCls} mt-1.5">${fiscalTitle}</div>
            <div class="text-[11px] text-slate-500 mt-1">${fiscalSub}</div>
          </div>
        </section>

        <!-- Estado de Sucursales de Venta -->
        <section class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-3 gap-4">
          ${branches.map(b => {
            const abSuc = openList.filter(c => c.sucursalId === b.id);
            const pendSuc = allCierres.filter(c => c.sucursalId === b.id && (c.estadoArqueo || 'PENDIENTE_REVISION') !== 'ARQUEADA');
            const arqHoy = allCierres.filter(c => c.sucursalId === b.id && c.estadoArqueo === 'ARQUEADA' && c.fechaCierre === today);

            let badge = `<span class="px-2 py-0.5 rounded-full bg-slate-100 text-slate-600 text-[10px] font-semibold uppercase">Sin apertura</span>`;
            if (abSuc.length > 0) badge = `<span class="px-2 py-0.5 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-[10px] font-semibold uppercase">${abSuc.length} abierta(s)</span>`;
            else if (pendSuc.length > 0) badge = `<span class="px-2 py-0.5 rounded-full bg-amber-50 text-amber-700 border border-amber-200 text-[10px] font-semibold uppercase">${pendSuc.length} por arquear</span>`;
            else if (arqHoy.length > 0) badge = `<span class="px-2 py-0.5 rounded-full bg-blue-50 text-blue-700 border border-blue-200 text-[10px] font-semibold uppercase">Arqueada hoy</span>`;

            return `
              <div class="bg-white border ${pendSuc.length > 0 ? 'border-amber-300' : (abSuc.length > 0 ? 'border-emerald-200' : 'border-slate-200')} rounded-xl p-4 shadow-sm flex flex-col gap-3">
                <div class="flex items-start justify-between gap-2">
                  <div class="min-w-0">
                    <div class="text-sm font-bold text-slate-900 truncate">${this.esc(b.nombre)}</div>
                    <div class="text-[11px] text-slate-400">${this.esc(b.codigo || b.id)}</div>
                  </div>
                  ${badge}
                </div>
                <div class="space-y-2 border-t border-slate-100 pt-2.5 text-xs">
                  ${abSuc.map(ca => {
                    const st = this.computeLiveCajaStats(ca);
                    return `
                      <div class="flex items-center justify-between gap-2 bg-emerald-50/60 border border-emerald-200 rounded-lg px-3 py-2">
                        <div class="min-w-0">
                          <div class="font-semibold text-slate-900 truncate">${this.esc(ca.cajaNumero || 'Caja 01')} · ${this.esc(ca.cajeroNombre)}</div>
                          <div class="text-[11px] text-slate-600">Desde ${this.esc(ca.horaApertura)} · ${st.ventasCount} tkt · ${st.retirosCount} retiro(s)</div>
                        </div>
                        <div class="text-right shrink-0">
                          <div class="font-bold text-emerald-800 tabular-nums">${this.fmtMoney(st.totalMostrador)}</div>
                          <button onclick="CajasApp.openLiveCajaModal('${this.esc(ca.turnoId)}')" class="text-[11px] font-semibold text-blue-600 hover:underline cursor-pointer">Ver movimientos</button>
                        </div>
                      </div>`;
                  }).join('')}
                  ${pendSuc.map(c => `
                    <div class="flex items-center justify-between gap-2 bg-amber-50/70 border border-amber-200 rounded-lg px-3 py-2">
                      <div class="min-w-0">
                        <div class="font-semibold text-slate-900">Cierre #${c.numero} · ${this.esc(c.cajaNumero || 'Caja 01')}</div>
                        <div class="text-[11px] text-slate-600">${this.esc(c.cajero)} · ${this.esc(c.horaCierre)}</div>
                      </div>
                      <button onclick="CajasApp.openArqueoModal('${this.esc(c.id)}')" class="px-2.5 py-1 rounded-lg bg-blue-600 hover:bg-blue-700 text-white text-[11px] font-semibold cursor-pointer">Arquear</button>
                    </div>`).join('')}
                  ${abSuc.length === 0 && pendSuc.length === 0 ? `<div class="text-[11px] text-slate-400">Sin cajas abiertas ni pendientes de revisión.</div>` : ''}
                </div>
              </div>`;
          }).join('')}
        </section>

        <!-- Bandeja de Cierres y Arqueos -->
        <section class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
          <div class="px-5 py-3.5 bg-slate-50 border-b border-slate-200 flex flex-wrap items-center justify-between gap-2">
            <div class="flex items-center gap-2">
              <h2 class="text-xs font-bold uppercase tracking-wide text-slate-800">Cierres de Caja y Arqueos</h2>
              ${pendCount > 0 ? `<span class="px-2 py-0.5 rounded-full bg-amber-100 text-amber-800 text-[10px] font-bold">${pendCount} por revisar</span>` : `<span class="px-2 py-0.5 rounded-full bg-emerald-100 text-emerald-700 text-[10px] font-bold">Al día</span>`}
            </div>
            <div class="flex flex-wrap items-center gap-2 text-xs">
              <div class="inline-flex rounded-lg border border-slate-200 bg-white p-0.5 gap-0.5">
                <button onclick="CajasApp.cajasFilter='TODAS'; CajasApp.render();" class="px-2.5 py-1 rounded-md font-semibold cursor-pointer ${this.cajasFilter === 'TODAS' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Todas (${allCierres.length})</button>
                <button onclick="CajasApp.cajasFilter='PENDIENTES'; CajasApp.render();" class="px-2.5 py-1 rounded-md font-semibold cursor-pointer ${this.cajasFilter === 'PENDIENTES' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Por arquear (${pendCount})</button>
                <button onclick="CajasApp.cajasFilter='ARQUEADAS'; CajasApp.render();" class="px-2.5 py-1 rounded-md font-semibold cursor-pointer ${this.cajasFilter === 'ARQUEADAS' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Arqueadas (${arqCount})</button>
              </div>
              <select onchange="CajasApp.cajasSucFilter=this.value; CajasApp.render();" class="px-2.5 py-1.5 rounded-lg border border-slate-200 bg-white text-xs font-medium text-slate-700">
                <option value="TODAS">Todas las sucursales</option>
                ${branches.map(b => `<option value="${this.esc(b.id)}" ${this.cajasSucFilter === b.id ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
              </select>
            </div>
          </div>

          <div class="overflow-x-auto">
            <table class="w-full text-xs sm:text-sm min-w-[880px]">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                <tr>
                  <th class="text-left px-4 py-2.5 font-semibold">Cierre / Puesto</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Cajero y Horario</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Estado</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Ventas</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Efectivo</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Tarjetas</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Retiros + Gastos</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Diferencia</th>
                  <th class="text-right px-4 py-2.5 font-semibold">Acciones</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${filteredCierres.map(c => {
                  const isArq = c.estadoArqueo === 'ARQUEADA';
                  const dif = Number(c.diferencia) || 0;
                  const efDecl = c.efectivoDeclaradoCajero != null ? Number(c.efectivoDeclaradoCajero) : Number(c.efectivoContado);
                  const taDecl = c.tarjetaDeclaradaCajero != null ? Number(c.tarjetaDeclaradaCajero) : Number(c.tarjetaContada || 0);
                  const efChanged = isArq && Math.abs(efDecl - Number(c.efectivoContado)) > 0.01;
                  const taChanged = isArq && Math.abs(taDecl - Number(c.tarjetaContada || 0)) > 0.01;
                  return `
                    <tr class="${!isArq ? 'bg-amber-50/30' : ''} hover:bg-slate-50">
                      <td class="px-4 py-2.5">
                        <div class="font-semibold text-slate-900">#${c.numero} · ${this.esc(c.sucursalNombre)}</div>
                        <div class="text-[11px] text-slate-500">${this.esc(c.cajaNumero || 'Caja 01')}</div>
                      </td>
                      <td class="px-3 py-2.5">
                        <div class="font-medium text-slate-800">${this.esc(c.cajeroTitular || c.cajero)}</div>
                        ${(c.operadoPorOtroCajero || (c.cerradoPor && (c.cajeroTitular || c.cajero) && String(c.cerradoPor).toLowerCase() !== String(c.cajeroTitular || c.cajero).toLowerCase())) ? `<div class="text-[10.5px] font-semibold text-amber-800">Cerrado por ${this.esc(c.cerradoPor)}</div>` : ''}
                        <div class="text-[11px] text-slate-500 tabular-nums">${this.esc(c.fechaCierre)} · ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)}</div>
                      </td>
                      <td class="px-3 py-2.5">
                        ${this.renderArqueoBadge(c)}
                        ${isArq && c.arqueadoPor ? `<div class="text-[10px] text-slate-400 mt-0.5">Por ${this.esc(c.arqueadoPor)}</div>` : ''}
                      </td>
                      <td class="px-3 py-2.5 text-right font-semibold tabular-nums">${this.fmtMoney(c.totalVentasMostrador)}</td>
                      <td class="px-3 py-2.5 text-right tabular-nums">
                        <div class="font-semibold">${this.fmtMoney(c.efectivoContado)}</div>
                        ${efChanged ? `<div class="text-[10px] text-amber-700">Cajero: ${this.fmtMoney(efDecl)}</div>` : `<div class="text-[10px] ${Number(c.diferenciaEfectivo) < -0.01 ? 'text-rose-700' : 'text-slate-400'}">Dif: ${this.fmtMoney(c.diferenciaEfectivo)}</div>`}
                      </td>
                      <td class="px-3 py-2.5 text-right tabular-nums">
                        <div class="font-semibold">${this.fmtMoney(c.tarjetaContada || 0)}</div>
                        ${taChanged ? `<div class="text-[10px] text-amber-700">Cajero: ${this.fmtMoney(taDecl)}</div>` : `<div class="text-[10px] ${Number(c.diferenciaTarjeta) < -0.01 ? 'text-rose-700' : 'text-slate-400'}">Dif: ${this.fmtMoney(c.diferenciaTarjeta)}</div>`}
                      </td>
                      <td class="px-3 py-2.5 text-right tabular-nums">${this.fmtMoney((Number(c.totalRetiros) || 0) + (Number(c.egresosEfectivo) || 0))}</td>
                      <td class="px-3 py-2.5 text-right font-bold tabular-nums ${dif < -0.01 ? 'text-rose-700' : (dif > 0.01 ? 'text-blue-700' : 'text-emerald-700')}">
                        ${dif > 0.01 ? '+ ' : ''}${this.fmtMoney(dif)}
                      </td>
                      <td class="px-4 py-2.5 text-right whitespace-nowrap space-x-1">
                        <button onclick="CajasApp.openArqueoModal('${this.esc(c.id)}')" class="px-2.5 py-1 rounded-lg ${!isArq ? 'bg-blue-600 hover:bg-blue-700 text-white' : 'bg-slate-900 hover:bg-slate-800 text-white'} text-xs font-semibold cursor-pointer">${!isArq ? 'Arquear' : 'Ver'}</button>
                        <button onclick="CajasApp.openA4ForCierre('${this.esc(c.id)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-slate-700 text-xs font-semibold cursor-pointer">A4</button>
                      </td>
                    </tr>`;
                }).join('') || `<tr><td colspan="9" class="p-8 text-center text-slate-400">No hay cierres de caja registrados para el filtro seleccionado.</td></tr>`}
              </tbody>
            </table>
          </div>
        </section>

        <!-- Control de Cajeros -->
        <section class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
          <div class="px-5 py-3 bg-slate-50 border-b border-slate-200 flex flex-wrap items-center justify-between gap-2">
            <h2 class="text-xs font-bold uppercase tracking-wide text-slate-800">Resumen por Cajero y Diferencias</h2>
            ${this.cajasCajeroFilter ? `<button onclick="CajasApp.cajasCajeroFilter=''; CajasApp.render();" class="px-2.5 py-1 rounded-lg bg-amber-100 text-amber-900 text-[11px] font-semibold cursor-pointer">Filtrando: ${this.esc(this.cajasCajeroFilter)} ✕</button>` : ''}
          </div>
          <div class="overflow-x-auto">
            <table class="w-full text-xs sm:text-sm min-w-[760px]">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                <tr>
                  <th class="text-left px-4 py-2.5 font-semibold">Cajero</th>
                  <th class="text-center px-3 py-2.5 font-semibold">Cierres</th>
                  <th class="text-center px-3 py-2.5 font-semibold">Exactas</th>
                  <th class="text-center px-3 py-2.5 font-semibold">Con Faltante</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Total Faltante</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Sobrantes</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Balance Neto</th>
                  <th class="text-right px-4 py-2.5 font-semibold">Filtro</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${cajerosRanking.map(r => {
                  const activeFilter = this.cajasCajeroFilter === r.nombre;
                  return `
                    <tr class="${r.totalFaltante > 0.01 ? 'bg-rose-50/30' : ''} hover:bg-slate-50">
                      <td class="px-4 py-2.5">
                        <div class="font-semibold text-slate-900">${this.esc(r.nombre)}</div>
                        <div class="text-[11px] text-slate-500">${r.arqueadas} arqueada(s)${r.pendientes > 0 ? ` · ${r.pendientes} pendiente(s)` : ''}</div>
                      </td>
                      <td class="px-3 py-2.5 text-center font-semibold tabular-nums">${r.cierres}</td>
                      <td class="px-3 py-2.5 text-center text-emerald-700 font-semibold tabular-nums">${r.controladas}</td>
                      <td class="px-3 py-2.5 text-center tabular-nums">${r.vecesFaltante > 0 ? `<span class="px-2 py-0.5 rounded-full bg-rose-50 text-rose-700 border border-rose-200 font-semibold">${r.vecesFaltante}</span>` : '<span class="text-slate-400">0</span>'}</td>
                      <td class="px-3 py-2.5 text-right font-semibold tabular-nums ${r.totalFaltante > 0.01 ? 'text-rose-700' : 'text-slate-400'}">${r.totalFaltante > 0.01 ? '- ' + this.fmtMoney(r.totalFaltante) : '$ 0,00'}</td>
                      <td class="px-3 py-2.5 text-right font-semibold tabular-nums ${r.totalSobrante > 0.01 ? 'text-blue-700' : 'text-slate-400'}">${r.totalSobrante > 0.01 ? '+ ' + this.fmtMoney(r.totalSobrante) : '$ 0,00'}</td>
                      <td class="px-3 py-2.5 text-right font-bold tabular-nums ${r.balanceNeto < -0.01 ? 'text-rose-700' : (r.balanceNeto > 0.01 ? 'text-blue-700' : 'text-emerald-700')}">${r.balanceNeto > 0.01 ? '+ ' : ''}${this.fmtMoney(r.balanceNeto)}</td>
                      <td class="px-4 py-2.5 text-right">
                        <button onclick="CajasApp.cajasCajeroFilter = (CajasApp.cajasCajeroFilter === '${this.esc(r.nombre)}' ? '' : '${this.esc(r.nombre)}'); CajasApp.render();" class="px-2.5 py-1 rounded-lg border text-xs font-semibold cursor-pointer ${activeFilter ? 'bg-slate-900 text-white border-slate-900' : 'bg-white text-slate-700 border-slate-200 hover:bg-slate-100'}">${activeFilter ? 'Quitar' : 'Ver cierres'}</button>
                      </td>
                    </tr>`;
                }).join('') || `<tr><td colspan="8" class="p-6 text-center text-slate-400">Sin cierres registrados aún</td></tr>`}
              </tbody>
            </table>
          </div>
        </section>`;
    },

    openLiveCajaModal(turnoId) {
      const ca = this.getOpenCajasList().find(x => x.turnoId === turnoId);
      if (!ca) return;
      const st = this.computeLiveCajaStats(ca);

      this.openModal(`Caja en vivo — ${ca.sucursalNombre} (${ca.cajaNumero || 'Caja 01'})`, `
        <div class="space-y-4 text-xs">
          <div class="grid grid-cols-2 md:grid-cols-4 gap-3">
            <div class="bg-slate-50 p-3 rounded-xl border border-slate-200">
              <div class="text-[10px] font-semibold uppercase text-slate-500">Cajero actual</div>
              <div class="font-bold text-sm text-slate-900 mt-0.5">${this.esc(ca.cajeroNombre)}</div>
              <div class="text-[11px] text-slate-500">Desde ${this.esc(ca.horaApertura)}</div>
            </div>
            <div class="bg-blue-50 p-3 rounded-xl border border-blue-200">
              <div class="text-[10px] font-semibold uppercase text-blue-700">Ventas mostrador (${st.ventasCount})</div>
              <div class="font-bold text-base text-blue-950 mt-0.5 tabular-nums">${this.fmtMoney(st.totalMostrador)}</div>
            </div>
            <div class="bg-emerald-50 p-3 rounded-xl border border-emerald-200">
              <div class="text-[10px] font-semibold uppercase text-emerald-700">Efectivo teórico</div>
              <div class="font-bold text-base text-emerald-900 mt-0.5 tabular-nums">${this.fmtMoney(st.efvoEsperado)}</div>
              <div class="text-[10px] text-emerald-700">Fondo ini.: ${this.fmtMoney(ca.fondoInicial)}</div>
            </div>
            <div class="bg-slate-50 p-3 rounded-xl border border-slate-200">
              <div class="text-[10px] font-semibold uppercase text-slate-500">Tarjetas / Transf.</div>
              <div class="font-bold text-base text-slate-900 mt-0.5 tabular-nums">${this.fmtMoney(st.tarjVentas)}</div>
              <div class="text-[10px] text-slate-500">Transf: ${this.fmtMoney(st.transfVentas)}</div>
            </div>
          </div>

          <div class="grid grid-cols-1 md:grid-cols-2 gap-3">
            <div class="border border-slate-200 rounded-xl overflow-hidden">
              <div class="px-3.5 py-2 bg-slate-50 border-b border-slate-200 font-bold text-slate-800 flex justify-between">
                <span>Egresos y personal (${st.egresosList.length})</span><span class="tabular-nums text-rose-700">${this.fmtMoney(st.totEgresos)}</span>
              </div>
              <div class="divide-y divide-slate-100 max-h-40 overflow-y-auto">
                ${st.egresosList.map(e => {
                  const tagOtro = this.formatCajeroMovTag(e);
                  return `<div class="px-3.5 py-2 flex justify-between gap-2"><div><span class="text-slate-400 tabular-nums">${this.esc(e.hora)}</span> <b class="text-slate-800">${this.esc(e.concepto)}</b>${tagOtro ? `<div class="text-[10px] font-semibold text-amber-800">${this.esc(tagOtro)}</div>` : ''}</div><span class="font-semibold text-rose-700 tabular-nums shrink-0">${this.fmtMoney(e.monto)}</span></div>`;
                }).join('') || `<div class="p-4 text-center text-slate-400">Sin egresos</div>`}
              </div>
            </div>
            <div class="border border-slate-200 rounded-xl overflow-hidden">
              <div class="px-3.5 py-2 bg-slate-50 border-b border-slate-200 font-bold text-slate-800 flex justify-between">
                <span>Retiros a Tesorería (${st.retirosList.length})</span><span class="tabular-nums">${this.fmtMoney(st.totRetiros)}</span>
              </div>
              <div class="divide-y divide-slate-100 max-h-40 overflow-y-auto">
                ${st.retirosList.map(r => {
                  const tagOtro = this.formatCajeroMovTag(r);
                  return `<div class="px-3.5 py-2 flex justify-between gap-2"><div><span class="text-slate-400 tabular-nums">${this.esc(r.hora)}</span> <b>Sobre #${r.numero}</b> · ${this.esc(r.concepto)} ${this.formatRetiroEstadoBadge(r)}${tagOtro ? `<div class="text-[10px] font-semibold text-amber-800">${this.esc(tagOtro)}</div>` : ''}</div><span class="font-semibold tabular-nums shrink-0">${this.fmtMoney(r.monto)}</span></div>`;
                }).join('') || `<div class="p-4 text-center text-slate-400">Sin retiros</div>`}
              </div>
            </div>
          </div>

          <div class="border border-slate-200 rounded-xl overflow-hidden">
            <div class="px-3.5 py-2 bg-blue-50 border-b border-blue-200 font-bold text-blue-900 flex justify-between">
              <span>Ventas en Cuenta Corriente del turno (${st.ctaCteList.length})</span><span class="tabular-nums">${this.fmtMoney(st.ctaCteVentas)}</span>
            </div>
            <div class="divide-y divide-slate-100 max-h-36 overflow-y-auto">
              ${st.ctaCteList.map(cc => `<div class="px-3.5 py-1.5 flex justify-between"><div><span class="text-slate-400 tabular-nums">${this.esc(cc.hora)}</span> <b class="ml-1">${this.esc(cc.numero)}</b> · ${this.esc(cc.clienteNombre)}</div><span class="font-semibold text-blue-800 tabular-nums">${this.fmtMoney(cc.monto)}</span></div>`).join('') || `<div class="p-3 text-center text-slate-400">Sin ventas en cuenta corriente</div>`}
            </div>
          </div>

          <div class="border border-slate-200 rounded-xl overflow-hidden">
            <div class="px-3.5 py-2 bg-slate-50 border-b border-slate-200 font-bold text-slate-700">Últimos tickets del turno (${st.ventasList.length})</div>
            <div class="divide-y divide-slate-100 max-h-44 overflow-y-auto">
              ${st.ventasList.slice(0, 30).map(v => `<div class="px-3.5 py-1.5 flex justify-between"><div><span class="text-slate-400 tabular-nums">${this.esc(v.hora)}</span> <b class="ml-1">${this.esc(v.numero)}</b> · ${this.esc(v.clienteNombre)} <span class="text-slate-500">(${this.esc(v.metodoPagoResumen)})</span></div><span class="font-semibold tabular-nums">${this.fmtMoney(v.total)}</span></div>`).join('') || `<div class="p-4 text-center text-slate-400">Sin tickets emitidos</div>`}
            </div>
          </div>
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

      const ctaCteLive = [];
      mostrador.forEach(v => {
        const ccAmt = (v.pagos || []).filter(p => String(p.metodo || '').toUpperCase() === 'CUENTA_CORRIENTE').reduce((a, p) => a + (Number(p.monto) || 0), 0);
        if (ccAmt > 0.009) ctaCteLive.push(`[${v.hora || ''}] #${v.numero || ''} ${v.clienteNombre || 'Cliente'}: ${this.fmtMoney(ccAmt)}`);
      });

      const anuladosUnified = anuladas.length > 0
        ? anuladas.map(a => ({
            hora: a.anuladaHora || a.hora || '',
            numero: a.numero || '',
            total: Number(a.total) || 0,
            motivo: a.anuladaMotivo || 'Anulación autorizada',
            autorizadoPor: a.anuladaPor || '',
            rawLine: ''
          }))
        : ((rd.anulados || []).map(item => typeof item === 'string'
            ? { hora: '', numero: '', total: null, motivo: '', autorizadoPor: '', rawLine: item }
            : { hora: item.hora || '', numero: item.numero || '', total: item.total != null ? Number(item.total) : null, motivo: item.motivo || 'Anulación autorizada', autorizadoPor: item.autorizadoPor || '', rawLine: '' }));

      return {
        retiros: retiros.length ? retiros : (rd.retiros || []),
        egresos: egresos.length ? egresos : (rd.egresos || []),
        cuentasCorrientes: ctaCteLive.length ? ctaCteLive : (rd.cuentasCorrientes || []),
        deliveries: deliveries.length ? deliveries : (rd.delivery || rd.deliveries || []),
        mostrador, anuladas, anuladosUnified
      };
    },

    openArqueoModal(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      const det = this.getShiftDetailsForCierre(c);
      const efDecl = c.efectivoDeclaradoCajero != null ? Number(c.efectivoDeclaradoCajero) : Number(c.efectivoContado);
      const taDecl = c.tarjetaDeclaradaCajero != null ? Number(c.tarjetaDeclaradaCajero) : Number(c.tarjetaContada || 0);
      const transfVal = c.transferenciaContada != null ? Number(c.transferenciaContada) : Number(c.transferenciaEsperada || 0);

      this.openModal(`Revisión y Arqueo — Cierre #${c.numero} · ${c.sucursalNombre}`, `
        <div class="space-y-4 text-xs">
          <div class="bg-slate-50 border border-slate-200 rounded-xl p-3.5 flex flex-wrap items-center justify-between gap-2">
            <div>
              <div class="font-bold text-sm text-slate-900">${this.esc(c.sucursalNombre)} · ${this.esc(c.cajaNumero || 'Caja 01')} — <span class="text-blue-700">${this.esc(this.formatCajeroCierreTag(c))}</span></div>
              <div class="text-[11px] text-slate-500 tabular-nums">Fecha: ${this.esc(c.fechaCierre)} · Horario: ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)} · Sobre efvo.: <b>${this.fmtMoney(c.efectivoRendidoSobre != null ? c.efectivoRendidoSobre : Math.max(0, (Number(c.efectivoContado)||0) - (Number(c.saldoDejadoEnCaja)||0)))}</b> · Fondo dejado: <b>${this.fmtMoney(c.saldoDejadoEnCaja || 0)}</b></div>
              ${c.observaciones ? `<div class="text-[11px] text-amber-800 font-medium mt-0.5">Nota del cajero: "${this.esc(c.observaciones)}"</div>` : ''}
            </div>
            <div class="flex flex-wrap items-center gap-2">
              ${this.renderArqueoBadge(c)}
              <button type="button" onclick="CajasApp.openA4ForCierre('${this.esc(c.id)}')" class="px-3 py-1.5 rounded-lg bg-white hover:bg-slate-100 border border-slate-200 font-semibold cursor-pointer">Hoja A4</button>
              <button type="button" onclick="CajasApp.printThermalCierre('${this.esc(c.id)}')" class="px-3 py-1.5 rounded-lg bg-slate-900 hover:bg-slate-800 text-white font-semibold cursor-pointer">Ticket térmico</button>
            </div>
          </div>

          <div class="grid grid-cols-1 lg:grid-cols-12 gap-4">
            <div class="lg:col-span-7 space-y-3">
              <div class="grid grid-cols-2 sm:grid-cols-6 gap-2">
                <div class="bg-slate-50 p-2.5 rounded-lg border border-slate-200"><div class="text-[10px] font-semibold uppercase text-slate-500">Fondo Ini.</div><div class="font-bold text-xs tabular-nums">${this.fmtMoney(c.fondoInicial)}</div></div>
                <div class="bg-slate-50 p-2.5 rounded-lg border border-slate-200"><div class="text-[10px] font-semibold uppercase text-slate-500">Monto Bruto</div><div class="font-bold text-xs tabular-nums">${this.fmtMoney(c.totalVentasBruto != null ? c.totalVentasBruto : ((Number(c.totalVentasMostrador)||0)+(Number(c.totalVentasDelivery)||0)+(Number(c.totalAnuladosMonto)||0)))}</div></div>
                <div class="bg-slate-50 p-2.5 rounded-lg border border-slate-200"><div class="text-[10px] font-semibold uppercase text-slate-500">Mostrador Act.</div><div class="font-bold text-xs tabular-nums">${this.fmtMoney(c.totalVentasMostrador)}</div></div>
                <div class="bg-blue-50 p-2.5 rounded-lg border border-blue-200"><div class="text-[10px] font-semibold uppercase text-blue-700">Monto Neto</div><div class="font-bold text-xs text-blue-900 tabular-nums">${this.fmtMoney(c.montoNetoCaja != null ? c.montoNetoCaja : ((Number(c.totalVentasMostrador)||0)-(Number(c.ventasCtaCte)||0)-(Number(c.egresosEfectivo)||0)-(Number(c.totalRetiros)||0)))}</div></div>
                <div class="bg-slate-50 p-2.5 rounded-lg border border-slate-200"><div class="text-[10px] font-semibold uppercase text-slate-500">Efvo. Sist.</div><div class="font-bold text-xs tabular-nums">${this.fmtMoney(c.efectivoEsperado)}</div></div>
                <div class="bg-slate-50 p-2.5 rounded-lg border border-slate-200"><div class="text-[10px] font-semibold uppercase text-slate-500">Tarj. Sist.</div><div class="font-bold text-xs tabular-nums">${this.fmtMoney(c.tarjetaEsperada)}</div></div>
              </div>
              ${((Number(c.retirosPendientesTesoreria)||0) > 0 || c.retirosModificadosTesoreria || det.anuladosUnified.length > 0) ? `
                <div class="flex flex-wrap gap-2 text-[11px] font-semibold">
                  ${(Number(c.retirosPendientesTesoreria)||0) > 0 ? `<span class="px-2.5 py-1 rounded-lg bg-amber-100 border border-amber-300 text-amber-950">${c.retirosPendientesTesoreria} retiro(s) pendiente(s) en Tesorería</span>` : ''}
                  ${c.retirosModificadosTesoreria ? `<span class="px-2.5 py-1 rounded-lg bg-amber-50 border border-amber-400 text-amber-950">Retiro ajustado por Tesorería</span>` : ''}
                  ${det.anuladosUnified.length > 0 ? `<span class="px-2.5 py-1 rounded-lg bg-rose-50 border border-rose-200 text-rose-800">${det.anuladosUnified.length} ticket(s) anulado(s) · ${this.fmtMoney(c.totalAnuladosMonto || 0)}</span>` : ''}
                </div>` : ''}

              <div class="border border-slate-200 rounded-xl overflow-hidden">
                <div class="px-3 py-2 bg-slate-50 border-b border-slate-200 flex justify-between font-bold text-slate-800"><span>Retiros a Tesorería (${det.retiros.length})</span><span class="tabular-nums">${this.fmtMoney(c.totalRetiros)}</span></div>
                <div class="divide-y divide-slate-100 max-h-32 overflow-y-auto bg-white">
                  ${det.retiros.map(r => {
                    if (typeof r === 'string') return `<div class="px-3 py-1.5 text-[11px]">${this.esc(r)}</div>`;
                    const tagOtro = this.formatCajeroMovTag(r);
                    return `<div class="px-3 py-1.5 flex items-center justify-between gap-2"><div><span class="text-slate-400 tabular-nums">${this.esc(r.hora || '')}</span> <b class="ml-1">${r.numero ? 'Sobre #' + r.numero : 'Retiro'}</b> ${this.esc(r.concepto || '')} ${this.formatRetiroEstadoBadge(r)}${tagOtro ? `<div class="text-[10px] font-semibold text-amber-800">${this.esc(tagOtro)}</div>` : ''}</div><span class="font-semibold tabular-nums shrink-0">${this.fmtMoney(r.monto)}</span></div>`;
                  }).join('') || `<div class="p-3 text-center text-slate-400">Sin retiros</div>`}
                </div>
              </div>

              <div class="border border-slate-200 rounded-xl overflow-hidden">
                <div class="px-3 py-2 bg-slate-50 border-b border-slate-200 flex justify-between font-bold text-slate-800"><span>Gastos y personal (${det.egresos.length})</span><span class="tabular-nums text-rose-700">${this.fmtMoney(c.totalEgresos)}</span></div>
                <div class="divide-y divide-slate-100 max-h-32 overflow-y-auto bg-white">
                  ${det.egresos.map(e => {
                    if (typeof e === 'string') return `<div class="px-3 py-1.5 text-[11px]">${this.esc(e)}</div>`;
                    const tagOtro = this.formatCajeroMovTag(e);
                    return `<div class="px-3 py-1.5 flex items-center justify-between gap-2"><div><span class="text-slate-400 tabular-nums">${this.esc(e.hora || '')}</span> <b class="ml-1">${this.esc(e.concepto || '')}</b>${tagOtro ? `<div class="text-[10px] font-semibold text-amber-800">${this.esc(tagOtro)}</div>` : ''}</div><span class="font-semibold text-rose-700 tabular-nums shrink-0">${this.fmtMoney(e.monto)}</span></div>`;
                  }).join('') || `<div class="p-3 text-center text-slate-400">Sin egresos</div>`}
                </div>
              </div>

              <div class="border border-blue-200 rounded-xl overflow-hidden">
                <div class="px-3 py-2 bg-blue-50 border-b border-blue-200 flex justify-between font-bold text-blue-900"><span>Ventas en Cuenta Corriente (${det.cuentasCorrientes.length})</span><span class="tabular-nums">${this.fmtMoney(c.ventasCtaCte || 0)}</span></div>
                <div class="divide-y divide-slate-100 max-h-28 overflow-y-auto bg-white">
                  ${det.cuentasCorrientes.map(l => `<div class="px-3 py-1.5 text-[11px] tabular-nums">${this.esc(l)}</div>`).join('') || `<div class="p-3 text-center text-slate-400">Sin ventas en cuenta corriente</div>`}
                </div>
              </div>

              ${det.anuladosUnified.length ? `
                <div class="border border-rose-200 rounded-xl overflow-hidden">
                  <div class="px-3 py-2 bg-rose-50 border-b border-rose-200 flex justify-between font-bold text-rose-900"><span>Tickets anulados (${det.anuladosUnified.length})</span><span class="tabular-nums">${this.fmtMoney(c.totalAnuladosMonto || 0)}</span></div>
                  <div class="divide-y divide-slate-100 max-h-28 overflow-y-auto bg-white">
                    ${det.anuladosUnified.map(a => a.rawLine ? `<div class="px-3 py-1.5 text-[11px]">${this.esc(a.rawLine)}</div>` : `<div class="px-3 py-1.5 flex justify-between gap-2"><div><b class="text-rose-800">${this.esc(a.numero)}</b> · ${this.esc(a.motivo)}</div><span class="font-semibold text-rose-700 tabular-nums shrink-0">${a.total != null ? this.fmtMoney(a.total) : ''}</span></div>`).join('')}
                  </div>
                </div>` : ''}
            </div>

            <form id="adm-arqueo-form" class="lg:col-span-5 bg-slate-50 border border-slate-200 rounded-xl p-4 space-y-3 flex flex-col justify-between">
              <div class="space-y-3">
                <div class="text-xs font-bold text-slate-900 border-b border-slate-200 pb-2">Valores verificados en arqueo</div>
                <div class="text-[11px] text-slate-500">Declarado por cajero — Efvo: <b>${this.fmtMoney(efDecl)}</b> · Tarj: <b>${this.fmtMoney(taDecl)}</b></div>
                <div>
                  <div class="flex items-center justify-between mb-1">
                    <label class="text-[11px] font-semibold text-slate-700">Efectivo real contado ($)</label>
                    <button type="button" onclick="document.getElementById('arq-bill-box').classList.toggle('hidden')" class="text-[11px] font-semibold text-blue-700 hover:underline cursor-pointer">Contar billetes</button>
                  </div>
                  <div class="flex gap-1.5">
                    <input id="arq-inp-efvo" name="efectivoArqueado" type="number" step="0.01" required value="${Number(c.efectivoContado).toFixed(2)}" oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')" class="flex-1 px-3 py-2 rounded-lg border border-slate-300 focus:border-blue-600 bg-white font-bold text-sm tabular-nums outline-none" />
                    <button type="button" onclick="document.getElementById('arq-inp-efvo').value='${Number(c.efectivoEsperado).toFixed(2)}'; CajasApp.recalcArqueoPreview('${this.esc(c.id)}');" class="px-2.5 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-[11px] font-semibold cursor-pointer">Exacto</button>
                  </div>
                  <div id="arq-bill-box" class="hidden mt-2 p-2.5 rounded-lg bg-white border border-slate-200 grid grid-cols-4 gap-1.5">
                    ${[20000,10000,2000,1000,500,200,100].map(d => `<div><label class="block text-[9.5px] font-semibold text-slate-500">$${d.toLocaleString('es-AR')}</label><input type="number" min="0" step="1" data-arq-denom="${d}" placeholder="0" oninput="CajasApp.calcArqueoBills('${this.esc(c.id)}')" class="arq-bill-inp w-full px-1.5 py-1 rounded border border-slate-300 text-right text-[11px] font-semibold tabular-nums" /></div>`).join('')}
                    <div><label class="block text-[9.5px] font-semibold text-slate-500">Monedas $</label><input id="arq-bill-coins" type="number" min="0" step="1" placeholder="0" oninput="CajasApp.calcArqueoBills('${this.esc(c.id)}')" class="w-full px-1.5 py-1 rounded border border-slate-300 text-right text-[11px] font-semibold tabular-nums" /></div>
                  </div>
                  <div id="arq-dif-efvo" class="text-[11px] mt-0.5 font-semibold tabular-nums"></div>
                </div>
                <div>
                  <label class="block text-[11px] font-semibold text-slate-700 mb-1">Tarjetas / Lote Posnet real ($)</label>
                  <div class="flex gap-1.5">
                    <input id="arq-inp-tarj" name="tarjetaArqueada" type="number" step="0.01" required value="${Number(c.tarjetaContada || 0).toFixed(2)}" oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')" class="flex-1 px-3 py-2 rounded-lg border border-slate-300 focus:border-blue-600 bg-white font-bold text-sm tabular-nums outline-none" />
                    <button type="button" onclick="document.getElementById('arq-inp-tarj').value='${Number(c.tarjetaEsperada || 0).toFixed(2)}'; CajasApp.recalcArqueoPreview('${this.esc(c.id)}');" class="px-2.5 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-[11px] font-semibold cursor-pointer">Exacto</button>
                  </div>
                  <div id="arq-dif-tarj" class="text-[11px] mt-0.5 font-semibold tabular-nums"></div>
                </div>
                <div class="grid grid-cols-2 gap-2">
                  <div>
                    <label class="block text-[11px] font-semibold text-slate-600 mb-1">Transferencias ($)</label>
                    <input id="arq-inp-transf" name="transferenciaArqueada" type="number" step="0.01" value="${Number(transfVal).toFixed(2)}" oninput="CajasApp.recalcArqueoPreview('${this.esc(c.id)}')" class="w-full px-2.5 py-1.5 rounded-lg border border-slate-300 bg-white font-semibold tabular-nums" />
                  </div>
                  <div>
                    <label class="block text-[11px] font-semibold text-slate-600 mb-1">Revisó</label>
                    <input name="arqueadoPor" required value="${this.esc(c.arqueadoPor || this.getAdminActorName())}" class="w-full px-2.5 py-1.5 rounded-lg border border-slate-300 bg-white font-medium" />
                  </div>
                </div>
                <div>
                  <label class="block text-[11px] font-semibold text-slate-600 mb-1">Observaciones</label>
                  <input name="notasArqueo" value="${this.esc(c.notasArqueo || '')}" placeholder="Nota opcional del arqueo..." class="w-full px-2.5 py-1.5 rounded-lg border border-slate-300 bg-white" />
                </div>
                <div id="arq-live-result" class="p-3 rounded-xl border text-center"></div>
                ${c.faltanteImputadoRrhh ? `<div class="p-2.5 rounded-lg bg-emerald-50 border border-emerald-200 text-emerald-800 text-[11px] font-semibold">Faltante ya imputado en RRHH a ${this.esc(c.faltanteImputadoEmpleadoNombre || 'Empleado')} (${this.fmtMoney(c.faltanteImputadoMonto || 0)}).</div>` : ''}
                <button type="button" id="arq-btn-rrhh" data-edit-only="true" onclick="CajasApp.imputarFaltanteRrhh('${this.esc(c.id)}')" class="hidden w-full py-2 rounded-lg border border-rose-300 bg-rose-50 hover:bg-rose-100 text-rose-800 font-semibold text-xs cursor-pointer">${c.faltanteImputadoRrhh ? 'Volver a imputar faltante a Personal (RRHH)' : 'Imputar faltante a Personal (RRHH)'}</button>
              </div>
              <button type="submit" data-edit-only="true" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold text-xs shadow-sm cursor-pointer">Guardar y marcar como arqueada</button>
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
        this.toast(`Caja #${c.numero} marcada como arqueada`);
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
      const totJust = (efvo - fondoIni - cobrosEfvo - (Number(c.totalIngresosCaja) || 0)) + tarj + transf + ctaCteSist + totRetiros + egrEfvo;
      const difFinal = totJust - totMostrador;

      const elEf = document.getElementById('arq-dif-efvo');
      const elTa = document.getElementById('arq-dif-tarj');
      const elRes = document.getElementById('arq-live-result');

      if (elEf) {
        elEf.textContent = `Esperado: ${this.fmtMoney(efvoSist)} · Dif.: ${difEf > 0.01 ? '+ ' : ''}${this.fmtMoney(difEf)}`;
        elEf.className = `text-[11px] mt-0.5 font-semibold tabular-nums ${difEf < -0.01 ? 'text-rose-700' : (difEf > 0.01 ? 'text-blue-700' : 'text-emerald-700')}`;
      }
      if (elTa) {
        elTa.textContent = `Esperado: ${this.fmtMoney(tarjSist)} · Dif.: ${difTa > 0.01 ? '+ ' : ''}${this.fmtMoney(difTa)}`;
        elTa.className = `text-[11px] mt-0.5 font-semibold tabular-nums ${difTa < -0.01 ? 'text-rose-700' : (difTa > 0.01 ? 'text-blue-700' : 'text-emerald-700')}`;
      }
      if (elRes) {
        if (Math.abs(difFinal) <= 0.01) {
          elRes.className = 'p-3 rounded-xl border border-emerald-300 bg-emerald-50 text-emerald-900 text-center';
          elRes.innerHTML = `<div class="text-[10px] font-semibold uppercase">Resultado</div><div class="text-base font-bold mt-0.5 tabular-nums">Caja controlada ($ 0,00)</div>`;
        } else if (difFinal > 0.01) {
          elRes.className = 'p-3 rounded-xl border border-blue-300 bg-blue-50 text-blue-900 text-center';
          elRes.innerHTML = `<div class="text-[10px] font-semibold uppercase">Sobrante a favor</div><div class="text-base font-bold mt-0.5 tabular-nums">+ ${this.fmtMoney(difFinal)}</div>`;
        } else {
          elRes.className = 'p-3 rounded-xl border border-rose-300 bg-rose-50 text-rose-900 text-center';
          elRes.innerHTML = `<div class="text-[10px] font-semibold uppercase">Faltante en contra</div><div class="text-base font-bold mt-0.5 tabular-nums">${this.fmtMoney(difFinal)}</div>`;
        }
      }
      const btnRrhh = document.getElementById('arq-btn-rrhh');
      if (btnRrhh) btnRrhh.classList.toggle('hidden', !(difFinal < -0.01));
    },

    calcArqueoBills(cierreId) {
      let sum = 0;
      document.querySelectorAll('.arq-bill-inp').forEach(inp => {
        const d = Number(inp.getAttribute('data-arq-denom')) || 0;
        const cnt = Number(inp.value) || 0;
        sum += d * cnt;
      });
      sum += Number(document.getElementById('arq-bill-coins')?.value) || 0;
      const target = document.getElementById('arq-inp-efvo');
      if (target) {
        target.value = sum.toFixed(2);
        this.recalcArqueoPreview(cierreId);
      }
    },

    imputarFaltanteRrhh(cierreId) {
      const c = (this.db.cierresCaja || []).find(x => x.id === cierreId);
      if (!c) return;
      const efvo = Number(document.getElementById('arq-inp-efvo')?.value) || Number(c.efectivoContado) || 0;
      const tarj = Number(document.getElementById('arq-inp-tarj')?.value) || Number(c.tarjetaContada) || 0;
      const transf = Number(document.getElementById('arq-inp-transf')?.value) || Number(c.transferenciaContada != null ? c.transferenciaContada : c.transferenciaEsperada) || 0;
      const totJust = (efvo - (Number(c.fondoInicial)||0) - (Number(c.cobrosCtaCteEfectivo)||0) - (Number(c.totalIngresosCaja)||0)) + tarj + transf + (Number(c.ventasCtaCte)||0) + (Number(c.totalRetiros)||0) + (Number(c.egresosEfectivo)||0);
      const dif = totJust - (Number(c.totalVentasMostrador)||0);
      const monto = Math.abs(dif);
      if (!(monto > 0.01)) { this.toast('No hay faltante para imputar', false); return; }

      const emps = (this.db.empleados || []).filter(e => e.activo !== false);
      if (!emps.length) { this.toast('No hay empleados activos en Personal y RRHH.', false); return; }
      const cNorm = normText(c.cajero);
      const opMatch = (this.db.usuarios || []).find(u => normText(u.nombre) === cNorm || normText(u.username) === cNorm);
      let guessed = (opMatch && opMatch.empleadoId) ? emps.find(e => e.id === opMatch.empleadoId) : null;
      if (!guessed) {
        guessed = emps.find(e => {
          const full1 = normText(`${e.nombre} ${e.apellido}`);
          const full2 = normText(`${e.apellido} ${e.nombre}`);
          return (full1 && (full1 === cNorm || full1.includes(cNorm) || cNorm.includes(full1)))
            || (full2 && (full2 === cNorm || full2.includes(cNorm) || cNorm.includes(full2)));
        }) || emps.find(e => {
          const n = normText(e.nombre);
          const a = normText(e.apellido);
          return (n.length >= 3 && cNorm.includes(n)) && (a.length >= 3 && cNorm.includes(a));
        });
      }

      this.openModal('Imputar Faltante de Caja a RRHH', `
        <form id="rrhh-faltante-form" class="space-y-3 text-xs">
          <div class="p-3 rounded-lg bg-rose-50 border border-rose-200 text-rose-900">
            Cierre <b>#${c.numero}</b> (${this.esc(c.sucursalNombre)}) · Cajero: <b>${this.esc(c.cajero)}</b> · Faltante: <b class="tabular-nums">${this.fmtMoney(monto)}</b>
          </div>
          ${c.faltanteImputadoRrhh ? `<div class="p-2.5 rounded-lg bg-amber-50 border border-amber-300 text-amber-900 font-semibold">Atención: este cierre ya tiene un faltante imputado a ${this.esc(c.faltanteImputadoEmpleadoNombre || 'Empleado')} por ${this.fmtMoney(c.faltanteImputadoMonto || 0)}.</div>` : ''}
          <div>
            <label class="block font-semibold text-slate-600 mb-1">Empleado a descontar *</label>
            <select name="empleadoId" required class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              ${emps.map(e => `<option value="${this.esc(e.id)}" ${(guessed && guessed.id === e.id) ? 'selected' : ''}>${this.esc(e.apellido)}, ${this.esc(e.nombre)}${e.sector ? ' · ' + this.esc(e.sector) : ''}</option>`).join('')}
            </select>
            ${guessed ? `<div class="text-[11px] text-emerald-700 font-medium mt-1">Vinculado automáticamente con el cajero ${this.esc(c.cajero)}.</div>` : `<div class="text-[11px] text-amber-700 mt-1">Podés vincular permanentemente este cajero con su legajo en "Usuarios de Caja y ARCA".</div>`}
          </div>
          <div>
            <label class="block font-semibold text-slate-600 mb-1">Monto del descuento ($)</label>
            <input name="monto" type="number" step="0.01" min="0.01" required value="${monto.toFixed(2)}" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-bold tabular-nums" />
          </div>
          <div>
            <label class="block font-semibold text-slate-600 mb-1">Descripción</label>
            <input name="descripcion" required value="Faltante cierre de caja #${c.numero} (${this.esc(c.sucursalNombre)})" class="w-full px-3 py-2 rounded-lg border border-slate-300" />
          </div>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-rose-600 hover:bg-rose-700 text-white font-semibold cursor-pointer">Registrar descuento en Personal</button>
        </form>`, 'max-w-md');

      document.getElementById('rrhh-faltante-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const btn = e.target.querySelector('button[type="submit"]');
        if (btn) btn.disabled = true;
        try {
          const res = await this.api('/api/rrhh/novedad', {
            cierreId: c.id,
            empleadoId: fd.get('empleadoId'),
            tipo: 'descuento',
            monto: Number(fd.get('monto')) || monto,
            descripcion: fd.get('descripcion'),
            fecha: this.todayISO(),
            usuario: this.getAdminActorName()
          });
          this.closeModal();
          await this.reload();
          this.render();
          this.toast(res && res.syncedToCloud
            ? `Faltante imputado en Personal y RRHH a ${res.empleadoNombre || 'empleado'}`
            : 'Descuento guardado localmente (se sincronizará al reconectar)', !!(res && res.syncedToCloud));
        } catch (err) {
          this.toast(err.message || 'No se pudo imputar el faltante', false);
          if (btn) btn.disabled = false;
        }
      };
    },

    buildCierrePrintPayload(c, format = 'A4') {
      const det = this.getShiftDetailsForCierre(c);
      const isArq = c.estadoArqueo === 'ARQUEADA';
      const resTxt = !isArq ? 'PENDIENTE DE ARQUEO' : (c.resultadoArqueo === 'CONTROLADA' ? 'CAJA CONTROLADA' : (c.resultadoArqueo === 'A_FAVOR' ? 'ARQUEADA - A FAVOR' : 'ARQUEADA - EN CONTRA'));

      const sections = [
        {
          title: '1. RENDICIÓN Y ARQUEO',
          lines: [
            `Fondo Fijo Inicial:  ${this.fmtMoney(c.fondoInicial)} (no cuenta como ingreso)`,
            `Efvo. Sobre Cierre:  ${this.fmtMoney(c.efectivoRendidoSobre != null ? c.efectivoRendidoSobre : Math.max(0, (Number(c.efectivoContado)||0) - (Number(c.saldoDejadoEnCaja)||0)))}`,
            `Fondo Dejado Caja:   ${this.fmtMoney(c.saldoDejadoEnCaja || 0)}`,
            `Efectivo Esperado:   ${this.fmtMoney(c.efectivoEsperado)}`,
            `Total Físico Cajón:  ${this.fmtMoney(c.efectivoContado)} (Dif: ${this.fmtMoney(c.diferenciaEfectivo)})`,
            `Tarjetas Esperadas:  ${this.fmtMoney(c.tarjetaEsperada)}`,
            `Tarjetas Arqueadas:  ${this.fmtMoney(c.tarjetaContada || 0)} (Dif: ${this.fmtMoney(c.diferenciaTarjeta)})`
          ]
        },
        {
          title: '2. CONCILIACIÓN BRUTO / NETO CONTRA VENTAS',
          lines: [
            `Monto Bruto Total:   ${this.fmtMoney(c.totalVentasBruto != null ? c.totalVentasBruto : ((Number(c.totalVentasMostrador)||0)+(Number(c.totalVentasDelivery)||0)+(Number(c.totalAnuladosMonto)||0)))}`,
            `(-) Anulados:        ${this.fmtMoney(c.totalAnuladosMonto || 0)}`,
            `(-) Delivery:        ${this.fmtMoney(c.totalVentasDelivery || 0)}`,
            `(=) Mostrador Act.:  ${this.fmtMoney(c.totalVentasMostrador)}`,
            `(-) Cta. Corriente:  ${this.fmtMoney(c.ventasCtaCte)}`,
            `(-) Egresos Efvo.:   ${this.fmtMoney(c.egresosEfectivo)}`,
            `(-) Retiros Tesor.:  ${this.fmtMoney(c.totalRetiros)}`,
            `(=) Neto en Caja:    ${this.fmtMoney(c.montoNetoCaja != null ? c.montoNetoCaja : ((Number(c.totalVentasMostrador)||0)-(Number(c.ventasCtaCte)||0)-(Number(c.egresosEfectivo)||0)-(Number(c.totalRetiros)||0)))}`,
            `Transferencias:      ${this.fmtMoney(c.transferenciaContada != null ? c.transferenciaContada : c.transferenciaEsperada)}`,
            `Total Justificado:   ${this.fmtMoney(c.totalJustificado)}`
          ]
        },
        {
          title: `3. RETIROS A TESORERÍA (${det.retiros.length})`,
          lines: det.retiros.length ? det.retiros.map(r => this.formatRetiroPlainText(r)) : ['Sin retiros en el turno']
        },
        {
          title: `4. VENTAS EN CUENTA CORRIENTE (${det.cuentasCorrientes.length})`,
          lines: det.cuentasCorrientes.length ? det.cuentasCorrientes : ['Sin ventas en cuenta corriente']
        }
      ];

      if (det.anuladosUnified && det.anuladosUnified.length > 0) {
        sections.push({
          title: `5. TICKETS ANULADOS (${det.anuladosUnified.length})`,
          lines: det.anuladosUnified.map(a => a.rawLine ? a.rawLine : `[${a.hora || '--:--'}] #${a.numero} ${a.total != null ? this.fmtMoney(a.total) : ''} - Motivo: ${a.motivo}`)
        });
      }

      return {
        format,
        empresa: `MIGNANI — ${c.sucursalNombre}`,
        banner: `PLANILLA DE CIERRE Y ARQUEO #${c.numero}`,
        metaLines: [
          `SUCURSAL: ${c.sucursalNombre} (${c.cajaNumero || 'Caja 01'})`,
          `CAJERO: ${this.formatCajeroCierreTag(c)}   FECHA: ${c.fechaCierre} (${c.horaApertura || '--'} a ${c.horaCierre})`,
          `ESTADO: ${resTxt}`
        ],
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
      this.toast('Cierre enviado a impresora térmica');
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
        <div class="space-y-3 text-[11px] leading-snug">
          <div style="display:flex; align-items:center; justify-content:space-between; gap:16px; border-bottom:2px solid #0f172a; padding-bottom:10px;">
            <div style="display:flex; align-items:center; gap:12px; min-width:0; flex:1;">
              <img src="logo-crop.png" alt="Logo" style="height:44px; max-width:140px; width:auto; object-fit:contain; flex-shrink:0; display:block;" />
              <div style="min-width:0;">
                <div class="text-sm font-bold uppercase tracking-wide">Planilla de Cierre y Arqueo de Caja #${c.numero}</div>
                <div class="text-slate-600">${this.esc(c.sucursalNombre)} · <b>${this.esc(c.cajaNumero || 'Caja 01')}</b> · <b>${this.esc(this.formatCajeroCierreTag(c))}</b></div>
              </div>
            </div>
            <div class="text-right tabular-nums" style="white-space:nowrap; flex-shrink:0;">
              <div class="font-bold">${this.esc(c.fechaCierre)} · ${this.esc(c.horaApertura || '--')} a ${this.esc(c.horaCierre)}</div>
              <div class="mt-0.5">${this.renderArqueoBadge(c)}</div>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-3">
            <div class="border border-slate-300 rounded-lg p-2.5 space-y-1">
              <div class="font-bold uppercase text-slate-700 border-b border-slate-200 pb-0.5 text-[10px]">1. Ventas y Movimientos del Sistema</div>
              <div class="flex justify-between"><span>Fondo inicial:</span><b class="tabular-nums">${this.fmtMoney(c.fondoInicial)}</b></div>
              <div class="flex justify-between font-bold text-slate-900"><span>Monto Bruto Total (incl. Anulados/Cta.Cte./Delivery):</span><span class="tabular-nums">${this.fmtMoney(c.totalVentasBruto != null ? c.totalVentasBruto : ((Number(c.totalVentasMostrador)||0)+(Number(c.totalVentasDelivery)||0)+(Number(c.totalAnuladosMonto)||0)))}</span></div>
              <div class="flex justify-between text-rose-700"><span>(−) Tickets anulados:</span><span class="tabular-nums">${this.fmtMoney(c.totalAnuladosMonto || 0)}</span></div>
              <div class="flex justify-between text-amber-900"><span>(−) Delivery (aparte):</span><span class="tabular-nums">${this.fmtMoney(c.totalVentasDelivery)}</span></div>
              <div class="flex justify-between font-bold border-t border-slate-200 pt-0.5"><span>(=) Venta mostrador activa:</span><span class="tabular-nums">${this.fmtMoney(c.totalVentasMostrador)}</span></div>
              <div class="flex justify-between"><span>(−) Ventas en cuenta corriente:</span><span class="tabular-nums">${this.fmtMoney(c.ventasCtaCte)}</span></div>
              <div class="flex justify-between"><span>(−) Retiros a Tesorería (${det.retiros.length}):</span><span class="tabular-nums">${this.fmtMoney(c.totalRetiros)}</span></div>
              <div class="flex justify-between"><span>(−) Gastos / adelantos efectivo (${det.egresos.length}):</span><span class="tabular-nums">${this.fmtMoney(c.egresosEfectivo)}</span></div>
              <div class="flex justify-between font-bold pt-0.5 border-t border-slate-200 text-blue-900"><span>(=) Monto neto en caja:</span><span class="tabular-nums">${this.fmtMoney(c.montoNetoCaja != null ? c.montoNetoCaja : ((Number(c.totalVentasMostrador)||0)-(Number(c.ventasCtaCte)||0)-(Number(c.egresosEfectivo)||0)-(Number(c.totalRetiros)||0)))}</span></div>
              <div class="flex justify-between text-slate-500"><span>Transferencias / QR:</span><span class="tabular-nums">${this.fmtMoney(c.transferenciaContada != null ? c.transferenciaContada : c.transferenciaEsperada)}</span></div>
            </div>

            <div class="border border-slate-300 rounded-lg p-2.5 space-y-1 flex flex-col justify-between">
              <div class="space-y-1">
                <div class="font-bold uppercase text-slate-700 border-b border-slate-200 pb-0.5 text-[10px]">2. Conciliación y Arqueo Final</div>
                <div class="flex justify-between text-slate-500"><span>Declarado cajero (Efvo Físico / Tarj):</span><span class="tabular-nums">${this.fmtMoney(efDecl)} / ${this.fmtMoney(taDecl)}</span></div>
                <div class="flex justify-between"><span>Efectivo entregado en sobre / Fondo dejado:</span><b class="tabular-nums">${this.fmtMoney(c.efectivoRendidoSobre != null ? c.efectivoRendidoSobre : Math.max(0, (Number(c.efectivoContado)||0) - (Number(c.saldoDejadoEnCaja)||0)))} / ${this.fmtMoney(c.saldoDejadoEnCaja || 0)}</b></div>
                <div class="flex justify-between"><span>Efectivo esperado vs. arqueado:</span><b class="tabular-nums">${this.fmtMoney(c.efectivoEsperado)} → ${this.fmtMoney(c.efectivoContado)}</b></div>
                <div class="flex justify-between"><span>Diferencia efectivo:</span><b class="tabular-nums ${Number(c.diferenciaEfectivo) < -0.01 ? 'text-rose-700' : ''}">${this.fmtMoney(c.diferenciaEfectivo)}</b></div>
                <div class="flex justify-between"><span>Tarjetas esperadas vs. arqueadas:</span><b class="tabular-nums">${this.fmtMoney(c.tarjetaEsperada)} → ${this.fmtMoney(c.tarjetaContada || 0)}</b></div>
                <div class="flex justify-between"><span>Diferencia tarjetas:</span><b class="tabular-nums ${Number(c.diferenciaTarjeta) < -0.01 ? 'text-rose-700' : ''}">${this.fmtMoney(c.diferenciaTarjeta)}</b></div>
              </div>
              <div class="flex justify-between pt-1 border-t-2 border-slate-900 text-xs font-bold">
                <span class="uppercase">Diferencia final caja:</span>
                <span class="tabular-nums ${dif < -0.01 ? 'text-rose-700' : 'text-emerald-800'}">${dif > 0.01 ? '+ ' : ''}${this.fmtMoney(dif)}</span>
              </div>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-3">
            <div class="border border-slate-300 rounded-lg overflow-hidden">
              <div class="px-2.5 py-1 bg-slate-100 font-bold uppercase text-[10px] border-b border-slate-300">3. Retiros a Tesorería (${det.retiros.length})</div>
              <div class="p-2 space-y-0.5 text-[10px]">
                ${det.retiros.length ? det.retiros.map(r => `<div>${this.esc(this.formatRetiroPlainText(r))}</div>`).join('') : '<div class="text-slate-400">Sin retiros</div>'}
              </div>
            </div>
            <div class="border border-slate-300 rounded-lg overflow-hidden">
              <div class="px-2.5 py-1 bg-slate-100 font-bold uppercase text-[10px] border-b border-slate-300">4. Gastos y personal (${det.egresos.length})</div>
              <div class="p-2 space-y-0.5 text-[10px]">
                ${det.egresos.length ? det.egresos.map(e => typeof e === 'string' ? `<div>${this.esc(e)}</div>` : `<div class="flex justify-between gap-2"><span>${this.esc(e.hora || '')} ${this.esc(e.concepto || '')}</span><b class="tabular-nums shrink-0">${this.fmtMoney(e.monto)}</b></div>`).join('') : '<div class="text-slate-400">Sin egresos</div>'}
              </div>
            </div>
          </div>

          <div class="grid grid-cols-2 gap-3">
            <div class="border border-blue-200 rounded-lg overflow-hidden">
              <div class="px-2.5 py-1 bg-blue-50 font-bold uppercase text-[10px] text-blue-900 border-b border-blue-200 flex justify-between">
                <span>5. Detalle Cuentas Corrientes (${det.cuentasCorrientes.length})</span>
                <span class="tabular-nums">${this.fmtMoney(c.ventasCtaCte || 0)}</span>
              </div>
              <div class="p-2 space-y-0.5 text-[10px] tabular-nums">
                ${det.cuentasCorrientes.length ? det.cuentasCorrientes.map(l => `<div>${this.esc(l)}</div>`).join('') : '<div class="text-slate-400">Sin ventas en cuenta corriente</div>'}
              </div>
            </div>
            <div class="border border-rose-200 rounded-lg overflow-hidden">
              <div class="px-2.5 py-1 bg-rose-50 font-bold uppercase text-[10px] text-rose-900 border-b border-rose-200 flex justify-between">
                <span>6. Tickets anulados (${det.anuladosUnified.length})</span>
                <span class="tabular-nums">${this.fmtMoney(c.totalAnuladosMonto || 0)}</span>
              </div>
              <div class="p-2 space-y-0.5 text-[10px]">
                ${det.anuladosUnified.length ? det.anuladosUnified.map(a => a.rawLine ? `<div>${this.esc(a.rawLine)}</div>` : `<div><b>${this.esc(a.numero)}</b> · ${this.esc(a.motivo)} ${a.total != null ? this.fmtMoney(a.total) : ''}</div>`).join('') : '<div class="text-slate-400">Sin tickets anulados</div>'}
              </div>
            </div>
          </div>

          ${c.notasArqueo || c.observaciones ? `<div class="border border-slate-200 rounded-lg p-2 bg-slate-50 text-[10px]">${c.observaciones ? `<div><b>Obs. cajero:</b> ${this.esc(c.observaciones)}</div>` : ''}${c.notasArqueo ? `<div><b>Obs. arqueo:</b> ${this.esc(c.notasArqueo)}</div>` : ''}</div>` : ''}

          <div class="grid grid-cols-2 gap-12 pt-7 pb-1 text-center text-[10.5px] text-slate-600">
            <div class="border-t border-slate-400 pt-1">Firma Cajero (${this.esc(c.cajero)})</div>
            <div class="border-t border-slate-400 pt-1">Firma Administración (${this.esc(c.arqueadoPor || 'Control de Cajas')})</div>
          </div>
        </div>`;

      document.getElementById('adm-a4-overlay').classList.remove('hidden');
    },

    closeA4Sheet() { document.getElementById('adm-a4-overlay').classList.add('hidden'); },

    async sendCurrentA4ToBackendPrinter() {
      if (!this.currentA4Payload) return;
      await this.api('/api/print', this.currentA4Payload);
      this.toast('Planilla enviada a impresora A4');
    },

    // =========================================================================
    // 2. VENTAS POR SUCURSAL EN TIEMPO REAL (Facturado / Presupuestado / Totales / Clientes)
    // =========================================================================
    setVentasFecha(val) {
      this.ventasFechaFilter = val;
      const inp = document.getElementById('vs-fecha-inp');
      if (inp) inp.value = val || '';
      this.paintVentasSucursalBody();
    },

    yesterdayISO() {
      const d = new Date();
      d.setDate(d.getDate() - 1);
      return this.todayISO(d);
    },

    isFiscalSale(v) {
      const tc = String(v.tipoComprobante || '').toUpperCase();
      return tc.startsWith('FACTURA_') || tc === 'CONTINGENCIA_ARCA';
    },

    renderVentasSucursal(box) {
      const branches = this.getRetailBranches();
      if (this.ventasFechaFilter === 'HOY') this.ventasFechaFilter = this.todayISO();
      box.innerHTML = `
        <section class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm flex flex-wrap items-end gap-3 text-xs">
          <div>
            <label class="block text-[11px] font-semibold uppercase text-slate-500 mb-1">Sucursal</label>
            <select id="vs-suc" onchange="CajasApp.ventasSucFilter=this.value; CajasApp.paintVentasSucursalBody();" class="px-3 py-2 rounded-lg border border-slate-200 bg-slate-50 focus:bg-white font-semibold text-slate-800">
              <option value="TODAS" ${this.ventasSucFilter === 'TODAS' ? 'selected' : ''}>Todas las sucursales</option>
              ${branches.map(b => `<option value="${this.esc(b.id)}" ${this.ventasSucFilter === b.id ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
            </select>
          </div>
          <div>
            <label class="block text-[11px] font-semibold uppercase text-slate-500 mb-1">Día</label>
            <div class="flex items-center gap-1.5">
              <input id="vs-fecha-inp" type="date" value="${this.esc(this.ventasFechaFilter === 'TODAS' ? '' : (this.ventasFechaFilter || ''))}" onchange="CajasApp.ventasFechaFilter=this.value || 'TODAS'; CajasApp.paintVentasSucursalBody();" class="px-3 py-2 rounded-lg border border-slate-200 bg-slate-50 focus:bg-white font-semibold text-slate-800" />
              <button type="button" onclick="CajasApp.setVentasFecha(CajasApp.todayISO())" class="px-2.5 py-2 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 font-semibold cursor-pointer">Hoy</button>
              <button type="button" onclick="CajasApp.setVentasFecha(CajasApp.yesterdayISO())" class="px-2.5 py-2 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 font-semibold cursor-pointer">Ayer</button>
              <button type="button" onclick="CajasApp.ventasFechaFilter='TODAS'; document.getElementById('vs-fecha-inp').value=''; CajasApp.paintVentasSucursalBody();" class="px-2.5 py-2 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 font-semibold cursor-pointer">Todo</button>
            </div>
          </div>
          <div>
            <label class="block text-[11px] font-semibold uppercase text-slate-500 mb-1">Tipo / Estado</label>
            <select id="vs-canal" onchange="CajasApp.ventasCanalFilter=this.value; CajasApp.paintVentasSucursalBody();" class="px-3 py-2 rounded-lg border border-slate-200 bg-slate-50 focus:bg-white font-semibold text-slate-800">
              <option value="TODOS" ${this.ventasCanalFilter === 'TODOS' ? 'selected' : ''}>Todos</option>
              <option value="FACTURADO" ${this.ventasCanalFilter === 'FACTURADO' ? 'selected' : ''}>Facturado (ARCA)</option>
              <option value="PRESUPUESTADO" ${this.ventasCanalFilter === 'PRESUPUESTADO' ? 'selected' : ''}>Presupuestado</option>
              <option value="DELIVERY" ${this.ventasCanalFilter === 'DELIVERY' ? 'selected' : ''}>Delivery</option>
              <option value="ANULADAS" ${this.ventasCanalFilter === 'ANULADAS' ? 'selected' : ''}>Anuladas</option>
            </select>
          </div>
          <div class="flex-1 min-w-[200px]">
            <label class="block text-[11px] font-semibold uppercase text-slate-500 mb-1">Buscar</label>
            <input id="vs-search" type="text" value="${this.esc(this.ventasSearch)}" oninput="CajasApp.ventasSearch=this.value; CajasApp.paintVentasSucursalBody();" placeholder="N° ticket, cliente, cajero o artículo..." class="w-full px-3 py-2 rounded-lg border border-slate-200 bg-slate-50 focus:bg-white focus:border-blue-600 outline-none" />
          </div>
        </section>

        <section class="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-4 gap-3 sm:gap-4">
          <div class="bg-white border border-emerald-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-emerald-700">Total Facturado (ARCA)</div>
            <div id="vs-kpi-fact" class="text-xl font-bold text-emerald-800 mt-1 tabular-nums">$ 0,00</div>
            <div id="vs-kpi-fact-cnt" class="text-[11px] text-slate-500 mt-1">0 comprobante(s)</div>
          </div>
          <div class="bg-white border border-amber-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-amber-800">Total Presupuestado</div>
            <div id="vs-kpi-pres" class="text-xl font-bold text-amber-800 mt-1 tabular-nums">$ 0,00</div>
            <div id="vs-kpi-pres-cnt" class="text-[11px] text-slate-500 mt-1">0 comprobante(s)</div>
          </div>
          <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-slate-600">Ventas Totales de la Sucursal</div>
            <div id="vs-kpi-total" class="text-xl font-bold text-slate-900 mt-1 tabular-nums">$ 0,00</div>
            <div id="vs-kpi-sub" class="text-[11px] text-slate-500 mt-1">Ventas activas del día</div>
          </div>
          <div class="bg-white border border-blue-200 rounded-xl p-4 shadow-sm">
            <div class="text-[11px] font-semibold uppercase text-blue-700">Clientes / Tickets Emitidos</div>
            <div id="vs-kpi-tickets" class="text-xl font-bold text-blue-700 mt-1 tabular-nums">0</div>
            <div id="vs-kpi-anu" class="text-[11px] text-rose-700 mt-1 tabular-nums">0 anulados</div>
          </div>
        </section>

        <section class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
          <div class="overflow-x-auto">
            <table class="w-full text-xs sm:text-sm min-w-[840px]">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                <tr>
                  <th class="text-left px-4 py-2.5 font-semibold">Fecha / Hora</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Sucursal / Caja</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Cajero</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Ticket / Tipo</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Cliente</th>
                  <th class="text-left px-3 py-2.5 font-semibold">Pago</th>
                  <th class="text-center px-3 py-2.5 font-semibold">Ítems</th>
                  <th class="text-right px-3 py-2.5 font-semibold">Total</th>
                  <th class="text-right px-4 py-2.5 font-semibold">Detalle</th>
                </tr>
              </thead>
              <tbody id="ventas-suc-tbody" class="divide-y divide-slate-100"></tbody>
            </table>
          </div>
        </section>`;
      this.paintVentasSucursalBody();
    },

    paintVentasSucursalBody() {
      const tb = document.getElementById('ventas-suc-tbody');
      if (!tb) return;
      const fechaTarget = (this.ventasFechaFilter === 'HOY') ? this.todayISO() : this.ventasFechaFilter;
      const q = (this.ventasSearch || '').trim().toUpperCase();

      // Base del día y sucursal para KPIs reales
      const baseDay = (this.db.ventas || []).filter(v => {
        if (this.ventasSucFilter !== 'TODAS' && v.sucursalId !== this.ventasSucFilter) return false;
        if (fechaTarget && fechaTarget !== 'TODAS' && v.fecha !== fechaTarget) return false;
        return true;
      });
      const activasDay = baseDay.filter(v => v.estado === 'ACTIVA');
      const factDay = activasDay.filter(v => this.isFiscalSale(v));
      const presDay = activasDay.filter(v => !this.isFiscalSale(v));
      const anuDay = baseDay.filter(v => v.estado !== 'ACTIVA');

      const totalFact = factDay.reduce((a, v) => a + (Number(v.total) || 0), 0);
      const totalPres = presDay.reduce((a, v) => a + (Number(v.total) || 0), 0);
      const totalAll = totalFact + totalPres;

      document.getElementById('vs-kpi-fact').textContent = this.fmtMoney(totalFact);
      document.getElementById('vs-kpi-fact-cnt').textContent = `${factDay.length} comprobante(s)`;
      document.getElementById('vs-kpi-pres').textContent = this.fmtMoney(totalPres);
      document.getElementById('vs-kpi-pres-cnt').textContent = `${presDay.length} comprobante(s)`;
      document.getElementById('vs-kpi-total').textContent = this.fmtMoney(totalAll);
      document.getElementById('vs-kpi-sub').textContent = `${fechaTarget === 'TODAS' ? 'Histórico completo' : fechaTarget} · ${this.ventasSucFilter === 'TODAS' ? 'Todas las sucursales' : (this.getRetailBranches().find(b => b.id === this.ventasSucFilter)?.nombre || this.ventasSucFilter)}`;
      document.getElementById('vs-kpi-tickets').textContent = String(activasDay.length);
      document.getElementById('vs-kpi-anu').textContent = `${anuDay.length} anulado(s)`;

      const all = baseDay.filter(v => {
        if (this.ventasCanalFilter === 'FACTURADO' && (!this.isFiscalSale(v) || v.estado !== 'ACTIVA')) return false;
        if (this.ventasCanalFilter === 'PRESUPUESTADO' && (this.isFiscalSale(v) || v.estado !== 'ACTIVA')) return false;
        if (this.ventasCanalFilter === 'DELIVERY' && (!v.esDelivery || v.estado !== 'ACTIVA')) return false;
        if (this.ventasCanalFilter === 'ANULADAS' && v.estado === 'ACTIVA') return false;
        if (!q) return true;
        return String(v.numero || '').toUpperCase().includes(q)
          || String(v.clienteNombre || '').toUpperCase().includes(q)
          || String(v.cajero || '').toUpperCase().includes(q)
          || (v.items || []).some(it => String(it.nombre || '').toUpperCase().includes(q));
      });

      tb.innerHTML = all.slice(0, 300).map(v => {
        const anulada = v.estado !== 'ACTIVA';
        const isFisc = this.isFiscalSale(v);
        const esAjena = !!(v.operadoPorOtroCajero || (v.cajaTitular && v.cajero && String(v.cajaTitular).toLowerCase() !== String(v.cajero).toLowerCase()));
        return `
          <tr class="${anulada ? 'bg-rose-50/40 text-slate-500' : 'hover:bg-slate-50'}">
            <td class="px-4 py-2.5 whitespace-nowrap tabular-nums">${this.esc(v.fecha)} <span class="text-slate-400">${this.esc(v.hora || '')}</span></td>
            <td class="px-3 py-2.5"><div class="font-medium text-slate-800">${this.esc(v.sucursalNombre || v.sucursalId)}</div><div class="text-[11px] text-slate-400">${this.esc(v.cajaNumero || 'Caja 01')}</div></td>
            <td class="px-3 py-2.5"><div class="font-semibold text-slate-800">${this.esc(v.cajero || '-')}</div>${esAjena ? `<div class="text-[10px] font-semibold text-amber-800">En caja de ${this.esc(v.cajaTitular)}</div>` : ''}</td>
            <td class="px-3 py-2.5 font-semibold whitespace-nowrap">
              ${this.esc(v.numero)}
              <span class="ml-1 px-1.5 py-0.5 rounded text-[10px] font-bold ${isFisc ? 'bg-emerald-50 text-emerald-700 border border-emerald-200' : 'bg-amber-50 text-amber-800 border border-amber-200'}">${isFisc ? this.esc(String(v.tipoComprobante || '').replace('_', ' ')) : 'Presupuesto'}</span>
              ${v.esDelivery ? '<span class="ml-1 px-1.5 py-0.5 rounded-full bg-amber-100 text-amber-800 text-[10px] font-bold">Delivery</span>' : ''}
              ${anulada ? '<span class="ml-1 px-1.5 py-0.5 rounded-full bg-rose-100 text-rose-800 text-[10px] font-bold">Anulado</span>' : ''}
            </td>
            <td class="px-3 py-2.5">${this.esc(v.clienteNombre || 'Consumidor Final')}</td>
            <td class="px-3 py-2.5 text-xs text-slate-600">${this.esc(v.metodoPagoResumen || '')}</td>
            <td class="px-3 py-2.5 text-center tabular-nums">${(v.items || []).length}</td>
            <td class="px-3 py-2.5 text-right font-bold tabular-nums ${anulada ? 'line-through text-rose-700' : 'text-slate-900'}">${this.fmtMoney(v.total)}</td>
            <td class="px-4 py-2.5 text-right"><button onclick="CajasApp.openSaleDetailModal('${this.esc(v.id)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-slate-700 text-xs font-semibold cursor-pointer">Ver</button></td>
          </tr>`;
      }).join('') || `<tr><td colspan="9" class="p-8 text-center text-slate-400">Sin ventas registradas para este día y filtros.</td></tr>`;
    },

    openSaleDetailModal(ventaId) {
      const v = (this.db.ventas || []).find(x => x.id === ventaId);
      if (!v) return;
      this.openModal(`Detalle de venta — ${v.numero}`, `
        <div class="space-y-3 text-xs">
          <div class="bg-slate-50 border border-slate-200 rounded-xl p-3 flex flex-wrap justify-between gap-2">
            <div><div class="font-bold text-slate-900">${this.esc(v.clienteNombre || 'Consumidor Final')}</div><div class="text-slate-500">${this.esc(v.sucursalNombre)} · ${this.esc(v.cajaNumero || '')} · ${this.esc(v.cajero || '')}</div></div>
            <div class="text-right tabular-nums"><div class="font-semibold">${this.esc(v.fecha)} ${this.esc(v.hora || '')}</div><div class="text-slate-500">${this.esc(v.metodoPagoResumen || '')}</div></div>
          </div>
          ${v.estado !== 'ACTIVA' ? `<div class="p-2.5 rounded-lg bg-rose-50 border border-rose-200 text-rose-800 font-semibold">Anulado — Motivo: ${this.esc(v.anuladaMotivo || 'S/D')} (${this.esc(v.anuladaPor || '')})</div>` : ''}
          <div class="border border-slate-200 rounded-xl overflow-hidden">
            <table class="w-full text-xs">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 uppercase text-[10px]">
                <tr><th class="text-left px-3 py-2">Artículo</th><th class="text-right px-3 py-2">Cant.</th><th class="text-right px-3 py-2">Unit.</th><th class="text-right px-3 py-2">Subtotal</th></tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${(v.items || []).map(it => `<tr><td class="px-3 py-2 font-semibold">${this.esc(it.nombre)}</td><td class="px-3 py-2 text-right tabular-nums">${this.fmtQty(it.cantidad, it.unidad)} ${this.esc(it.unidad)}</td><td class="px-3 py-2 text-right tabular-nums">${this.fmtMoney(it.precioUnitario)}</td><td class="px-3 py-2 text-right font-semibold tabular-nums">${this.fmtMoney(it.subtotal)}</td></tr>`).join('')}
              </tbody>
            </table>
          </div>
          <div class="flex items-center justify-between pt-1">
            <div class="text-base font-bold text-slate-900 tabular-nums">Total: ${this.fmtMoney(v.total)}</div>
            <button onclick="CajasApp.closeModal()" class="px-4 py-2 rounded-lg bg-slate-900 text-white font-semibold cursor-pointer">Cerrar</button>
          </div>
        </div>`, 'max-w-lg');
    },

    // =========================================================================
    // 3. PRECIOS, OFERTAS Y CARTELES
    // =========================================================================
    renderArticulos(box) {
      const branches = this.getRetailBranches();
      if ((!this.artSucId || !branches.some(b => b.id === this.artSucId)) && branches.length > 0) {
        this.artSucId = branches[0].id;
      }
      if (!this.artLabelSucId && this.artSucId) this.artLabelSucId = this.artSucId;
      const all = this.db.articulos || [];
      const promos = this.db.promociones || [];
      const pendEtq = all.filter(a => a.activo !== false && a.pendienteEtiqueta);
      const activeSucObj = branches.find(b => b.id === this.artSucId) || branches[0];
      const activeSucName = activeSucObj ? activeSucObj.nombre : 'Sucursal';

      box.innerHTML = `
        <div class="space-y-3">
          <!-- Línea 1: Pestañas y acciones principales -->
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="inline-flex rounded-lg border border-slate-200 bg-white p-0.5 shadow-sm text-xs font-semibold gap-0.5">
              <button onclick="CajasApp.artTab='matriz'; CajasApp.render();" class="px-3 py-1.5 rounded-md cursor-pointer ${this.artTab === 'matriz' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Precios (${all.length})</button>
              <button onclick="CajasApp.artTab='promos'; CajasApp.render();" class="px-3 py-1.5 rounded-md cursor-pointer ${this.artTab === 'promos' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Ofertas y Combos (${promos.length})</button>
              <button onclick="CajasApp.artTab='historial'; CajasApp.render();" class="px-3 py-1.5 rounded-md cursor-pointer ${this.artTab === 'historial' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Historial</button>
            </div>
            <div class="flex flex-wrap gap-2 items-center">
              <button data-edit-only="true" onclick="CajasApp.exportArticulosExcel()" class="px-3 py-1.5 rounded-lg bg-emerald-50 border border-emerald-200 hover:bg-emerald-100 text-emerald-800 text-xs font-semibold cursor-pointer">Exportar Excel</button>
              <button data-edit-only="true" onclick="CajasApp.openImportArticulosModal()" class="px-3 py-1.5 rounded-lg bg-white border border-slate-300 hover:bg-slate-100 text-slate-800 text-xs font-semibold cursor-pointer">Importar Lista</button>
              <button data-edit-only="true" onclick="CajasApp.openBulkPriceModal()" class="px-3 py-1.5 rounded-lg bg-white border border-slate-200 hover:bg-slate-100 text-slate-700 text-xs font-semibold cursor-pointer">% Ajuste Masivo</button>
              <button data-edit-only="true" onclick="CajasApp.openPromoAdminModal(null, 'COMBO')" class="px-3 py-1.5 rounded-lg bg-emerald-700 hover:bg-emerald-800 text-white text-xs font-semibold cursor-pointer">+ Nuevo Combo</button>
              <button data-edit-only="true" onclick="CajasApp.openPromoAdminModal(null)" class="px-3 py-1.5 rounded-lg bg-slate-900 hover:bg-slate-800 text-white text-xs font-semibold cursor-pointer">+ Nueva Oferta</button>
              <button data-edit-only="true" onclick="CajasApp.openArticuloModal(null)" class="px-3.5 py-1.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold cursor-pointer">+ Nuevo Artículo</button>
            </div>
          </div>

          ${this.artTab === 'matriz' ? `
            <!-- Línea 2: Filtros, selector de sucursal y modo de vista -->
            <div class="flex flex-wrap items-center justify-between gap-2 bg-white border border-slate-200 rounded-xl px-3.5 py-2.5 shadow-sm">
              <div class="flex flex-wrap items-center gap-2">
                <input id="adm-art-search" type="text" value="${this.esc(this.artSearch)}" oninput="CajasApp.artSearch=this.value; CajasApp.paintArticulosTableBody();" placeholder="Buscar artículo, código o PLU..." class="w-56 sm:w-64 px-3 py-1.5 rounded-lg bg-slate-50 border border-slate-200 text-xs focus:bg-white focus:border-blue-600 outline-none" />
                <select onchange="CajasApp.artSector=this.value; CajasApp.paintArticulosTableBody();" class="px-2.5 py-1.5 rounded-lg bg-white border border-slate-200 text-xs font-medium">
                  <option value="TODOS">Todos los sectores</option>
                  ${SECTORES.map(s => `<option value="${s}" ${this.artSector === s ? 'selected' : ''}>${s}</option>`).join('')}
                </select>
                <select onchange="CajasApp.artSucId=this.value; CajasApp.artLabelSucId=this.value; CajasApp.render();" class="px-2.5 py-1.5 rounded-lg bg-blue-50 border border-blue-200 text-blue-900 text-xs font-semibold">
                  ${branches.map(b => `<option value="${this.esc(b.id)}" ${this.artSucId === b.id ? 'selected' : ''}>Sucursal: ${this.esc(b.nombre)}</option>`).join('')}
                </select>
              </div>
              <div class="flex flex-wrap items-center gap-2">
                ${pendEtq.length > 0 ? `<button onclick="CajasApp.printGondolaBatchChanged()" class="px-3 py-1.5 rounded-lg bg-amber-500 hover:bg-amber-600 text-white text-xs font-semibold cursor-pointer">Imprimir ${pendEtq.length} pendiente(s)</button>` : ''}
                <div class="inline-flex rounded-lg border border-slate-200 bg-slate-100 p-0.5 text-[11px] font-semibold">
                  <button type="button" onclick="CajasApp.artViewMode='sucursal'; CajasApp.render();" class="px-2.5 py-1 rounded-md cursor-pointer ${this.artViewMode !== 'matriz' ? 'bg-white text-slate-900 shadow-sm' : 'text-slate-500 hover:text-slate-900'}">Vista Sucursal</button>
                  <button type="button" onclick="CajasApp.artViewMode='matriz'; CajasApp.render();" class="px-2.5 py-1 rounded-md cursor-pointer ${this.artViewMode === 'matriz' ? 'bg-white text-slate-900 shadow-sm' : 'text-slate-500 hover:text-slate-900'}">Comparar Todas</button>
                </div>
              </div>
            </div>
          ` : ''}
        </div>

        ${this.artTab === 'matriz' ? (
          this.artViewMode === 'matriz' ? `
            <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-x-auto">
              <table class="w-full text-xs">
                <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[10.5px] uppercase">
                  <tr>
                    <th class="sticky left-0 z-10 bg-slate-50 text-left px-3 py-2.5 font-semibold min-w-[210px] border-r border-slate-200">Artículo</th>
                    <th class="text-left px-2 py-2.5 font-semibold whitespace-nowrap">Sector</th>
                    ${branches.map(b => `<th class="text-right px-2 py-2.5 font-semibold whitespace-nowrap">${this.esc(b.nombre)}</th>`).join('')}
                    <th class="sticky right-0 z-10 bg-slate-50 text-right px-3 py-2.5 font-semibold border-l border-slate-200">Acciones</th>
                  </tr>
                </thead>
                <tbody id="adm-art-tbody" class="divide-y divide-slate-100"></tbody>
              </table>
            </div>
          ` : `
            <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
              <table class="w-full text-xs sm:text-sm">
                <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                  <tr>
                    <th class="text-left px-4 py-2.5 font-semibold w-24">Código</th>
                    <th class="text-left px-3 py-2.5 font-semibold w-36">Barras / PLU</th>
                    <th class="text-left px-3 py-2.5 font-semibold">Artículo</th>
                    <th class="text-left px-3 py-2.5 font-semibold w-28">Sector</th>
                    <th class="text-right px-3 py-2.5 font-semibold w-40">Precio (${this.esc(activeSucName)})</th>
                    <th class="text-right px-4 py-2.5 font-semibold w-44">Acciones</th>
                  </tr>
                </thead>
                <tbody id="adm-art-tbody" class="divide-y divide-slate-100"></tbody>
              </table>
            </div>
          `
        ) : this.artTab === 'promos' ? `
          <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
            <div class="px-5 py-3 bg-slate-50 border-b border-slate-200 text-xs font-bold text-slate-800">Ofertas por cantidad y carteles de góndola</div>
            <div class="overflow-x-auto">
              <table class="w-full text-xs sm:text-sm min-w-[740px]">
                <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                  <tr>
                    <th class="text-left px-4 py-2.5 font-semibold">Oferta</th>
                    <th class="text-left px-3 py-2.5 font-semibold">Artículo</th>
                    <th class="text-left px-3 py-2.5 font-semibold">Regla</th>
                    <th class="text-left px-3 py-2.5 font-semibold">Sucursal</th>
                    <th class="text-right px-4 py-2.5 font-semibold">Acciones</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-slate-100">
                  ${promos.map(pr => {
                    const isCombo = String(pr.tipoPromo || '').toUpperCase() === 'COMBO';
                    const sucObj = branches.find(b => b.id === pr.sucursalId);
                    let regla = '';
                    if (isCombo) regla = `Precio Combo: ${this.fmtMoney(pr.precioCombo || pr.nuevoPrecioUnitario || 0)}`;
                    else if (pr.tipoPromo === 'NXM') regla = `Lleva ${pr.lleva} y paga ${pr.paga}`;
                    else if (pr.tipoPromo === 'SEGUNDA_UNIDAD_PCT') regla = `2da unidad -${pr.pctDescuento}%`;
                    else regla = `Desde ${pr.cantidadMinima} ${pr.unidad} → ${this.fmtMoney(pr.nuevoPrecioUnitario)} /${(pr.unidad || 'un').toLowerCase()}`;
                    return `
                      <tr class="hover:bg-slate-50">
                        <td class="px-4 py-2.5 font-semibold text-slate-900">
                          ${isCombo ? '<span class="mr-1 px-1.5 py-0.5 rounded bg-emerald-700 text-white text-[10px] font-bold uppercase">COMBO</span>' : ''}
                          ${this.esc(pr.nombre)} ${pr.activa === false ? '<span class="text-rose-700 text-[11px]">(Pausada)</span>' : ''}
                        </td>
                        <td class="px-3 py-2.5">${this.esc(pr.articuloNombre)} ${!isCombo ? `<span class="text-slate-400">(${this.esc(pr.codigoInterno)})</span>` : ''}</td>
                        <td class="px-3 py-2.5 font-semibold ${isCombo ? 'text-emerald-700' : 'text-blue-700'}">${this.esc(regla)}</td>
                        <td class="px-3 py-2.5 text-slate-500">${pr.sucursalId === 'TODAS' ? 'Todas' : this.esc(sucObj ? sucObj.nombre : pr.sucursalId)}</td>
                        <td class="px-4 py-2.5 text-right whitespace-nowrap space-x-1">
                          ${isCombo
                            ? `<button onclick="CajasApp.printComboGondolaAdmin('${this.esc(pr.id)}')" class="px-2.5 py-1 rounded-lg bg-slate-900 hover:bg-slate-800 text-white text-xs font-semibold cursor-pointer">Cartel Combo</button>`
                            : `<button onclick="CajasApp.printSingleGondolaLabel('${this.esc(pr.codigoInterno)}')" class="px-2.5 py-1 rounded-lg bg-slate-900 hover:bg-slate-800 text-white text-xs font-semibold cursor-pointer">Cartel Oferta</button>`}
                          <button data-edit-only="true" onclick="CajasApp.openPromoAdminModal('${this.esc(pr.id)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-slate-700 text-xs font-semibold cursor-pointer">Editar</button>
                          <button data-edit-only="true" onclick="CajasApp.deletePromoAdmin('${this.esc(pr.id)}')" class="px-2.5 py-1 rounded-lg border border-rose-200 bg-rose-50 hover:bg-rose-100 text-rose-700 text-xs font-semibold cursor-pointer">Eliminar</button>
                        </td>
                      </tr>`;
                  }).join('') || `<tr><td colspan="5" class="py-8 text-center text-slate-400">Sin ofertas ni combos configurados</td></tr>`}
                </tbody>
              </table>
            </div>
          </div>
        ` : `
          <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-x-auto">
            <table class="w-full text-xs sm:text-sm min-w-[700px]">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                <tr><th class="text-left px-4 py-2.5 font-semibold">Fecha</th><th class="text-left px-3 py-2.5 font-semibold">Artículo</th><th class="text-left px-3 py-2.5 font-semibold">Sucursal</th><th class="text-right px-3 py-2.5 font-semibold">Anterior</th><th class="text-right px-3 py-2.5 font-semibold">Nuevo</th><th class="text-left px-4 py-2.5 font-semibold">Usuario</th></tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${(this.db.historialPrecios || []).map(h => {
                  const sb = branches.find(b => b.id === h.sucursalId);
                  return `<tr><td class="px-4 py-2.5 text-slate-500 tabular-nums">${this.esc(h.fechaHora)}</td><td class="px-3 py-2.5 font-semibold">${this.esc(h.nombre)}</td><td class="px-3 py-2.5">${this.esc(sb ? sb.nombre : h.sucursalId)}</td><td class="px-3 py-2.5 text-right text-slate-500 tabular-nums">${this.fmtMoney(h.precioAnterior)}</td><td class="px-3 py-2.5 text-right font-bold text-blue-700 tabular-nums">${this.fmtMoney(h.precioNuevo)}</td><td class="px-4 py-2.5">${this.esc(h.usuario)}</td></tr>`;
                }).join('') || `<tr><td colspan="6" class="py-8 text-center text-slate-400">Sin cambios registrados</td></tr>`}
              </tbody>
            </table>
          </div>
        `}`;

      if (this.artTab === 'matriz') this.paintArticulosTableBody();
    },

    paintArticulosTableBody() {
      const tb = document.getElementById('adm-art-tbody');
      if (!tb) return;
      const branches = this.getRetailBranches();
      const q = (this.artSearch || '').trim().toUpperCase();
      const promos = this.db.promociones || [];
      const filtered = (this.db.articulos || []).filter(a => {
        if (this.artSector !== 'TODOS' && a.sector !== this.artSector) return false;
        if (!q) return true;
        return a.nombre.toUpperCase().includes(q) || a.codigoInterno.includes(q) || String(a.codigoBarras || '').includes(q);
      }).slice(0, 120);

      if (this.artViewMode === 'matriz') {
        tb.innerHTML = filtered.map(a => {
          const ps = a.preciosSucursal || {};
          const artPromos = promos.filter(p => p.activa !== false && String(p.codigoInterno).toUpperCase() === String(a.codigoInterno).toUpperCase());
          const rowBg = a.pendienteEtiqueta ? 'bg-amber-50/40' : 'bg-white';
          return `
            <tr class="${rowBg} hover:bg-slate-50">
              <td class="sticky left-0 z-10 ${rowBg} px-3 py-1.5 border-r border-slate-100">
                <div class="font-semibold text-slate-900 truncate max-w-[200px]" title="${this.esc(a.nombre)}">${this.esc(a.nombre)}</div>
                <div class="text-[10.5px] text-slate-400 tabular-nums">${this.esc(a.codigoInterno)} · <b class="text-slate-600">${a.esPesable ? 'KG' : 'UN'}</b> · IVA ${Math.abs(Number(a.iva) - 10.5) < 0.2 ? '10,5%' : '21%'}${artPromos.length ? ' · <span class="text-emerald-700 font-semibold">Oferta</span>' : ''}</div>
              </td>
              <td class="px-2 py-1.5 text-slate-500 whitespace-nowrap">${this.esc(a.sector)}</td>
              ${branches.map(b => {
                const hasKey = Object.prototype.hasOwnProperty.call(ps, b.id);
                const val = hasKey ? Number(ps[b.id]) : (a.creadoEnPos ? 0 : (Number(a.precioBase) || 0));
                const isZero = !(val > 0);
                return `<td class="px-1.5 py-1.5 text-right"><input type="number" step="0.01" min="0" value="${val}" onchange="CajasApp.saveInlineBranchPrice('${this.esc(a.codigoInterno)}', '${this.esc(b.id)}', this.value)" class="w-20 px-1.5 py-1 text-right font-semibold rounded border ${isZero ? 'border-amber-400 bg-amber-50 text-amber-900' : 'border-slate-200 bg-slate-50'} focus:border-blue-600 outline-none focus:bg-white tabular-nums" /></td>`;
              }).join('')}
              <td class="sticky right-0 z-10 ${rowBg} px-2.5 py-1.5 text-right whitespace-nowrap space-x-1 border-l border-slate-100">
                <button onclick="CajasApp.printSingleGondolaLabel('${this.esc(a.codigoInterno)}')" class="px-2 py-1 rounded bg-slate-900 hover:bg-slate-800 text-white text-[11px] font-semibold cursor-pointer">Etq.</button>
                <button data-edit-only="true" onclick="CajasApp.openArticuloModal('${this.esc(a.codigoInterno)}')" class="px-2 py-1 rounded border border-slate-200 bg-white hover:bg-slate-100 text-slate-700 text-[11px] font-semibold cursor-pointer">Editar</button>
              </td>
            </tr>`;
        }).join('') || `<tr><td colspan="${3 + branches.length}" class="py-8 text-center text-slate-400">Sin artículos con ese filtro</td></tr>`;
        return;
      }

      const sucId = this.artSucId || (branches[0] && branches[0].id) || '';
      tb.innerHTML = filtered.map(a => {
        const ps = a.preciosSucursal || {};
        const artPromos = promos.filter(p => p.activa !== false && String(p.codigoInterno).toUpperCase() === String(a.codigoInterno).toUpperCase());
        const hasKey = Object.prototype.hasOwnProperty.call(ps, sucId);
        const val = hasKey ? Number(ps[sucId]) : (a.creadoEnPos ? 0 : (Number(a.precioBase) || 0));
        const isZero = !(val > 0);
        const cb = String(a.codigoBarras || '').trim();
        const isBalanza = /^\d{1,5}$/.test(cb);
        return `
          <tr class="${a.pendienteEtiqueta ? 'bg-amber-50/40' : 'hover:bg-slate-50'}">
            <td class="px-4 py-2 text-slate-500 font-medium tabular-nums">${this.esc(a.codigoInterno)}</td>
            <td class="px-3 py-2 text-slate-600 font-mono text-xs whitespace-nowrap">${cb ? `${this.esc(cb)}${isBalanza ? ' <span class="font-sans text-[10px] px-1.5 py-0.5 rounded bg-slate-100 text-slate-500">PLU</span>' : ''}` : '<span class="text-slate-300">—</span>'}</td>
            <td class="px-3 py-2 font-semibold text-slate-900">
              ${this.esc(a.nombre)} <span class="ml-1 px-1.5 py-0.5 rounded bg-slate-100 text-slate-600 text-[10px] font-semibold">${a.esPesable ? 'KG' : 'UN'}</span> <span class="px-1.5 py-0.5 rounded bg-slate-100 text-slate-500 text-[10px] font-medium">IVA ${Math.abs(Number(a.iva) - 10.5) < 0.2 ? '10,5%' : '21%'}</span>
              ${a.pendienteEtiqueta ? `<span class="ml-1 px-1.5 py-0.5 rounded-full bg-amber-100 text-amber-800 text-[10px] font-semibold">Etiqueta pend.</span>` : ''}
              ${artPromos.length ? `<span class="ml-1 px-1.5 py-0.5 rounded-full bg-emerald-50 text-emerald-700 border border-emerald-200 text-[10px] font-semibold">Oferta</span>` : ''}
            </td>
            <td class="px-3 py-2 text-slate-500">${this.esc(a.sector)}</td>
            <td class="px-3 py-1.5 text-right"><input type="number" step="0.01" min="0" value="${val}" title="${isZero ? 'Sin precio en esta sucursal' : ''}" onchange="CajasApp.saveInlineBranchPrice('${this.esc(a.codigoInterno)}', '${this.esc(sucId)}', this.value)" class="w-28 px-2.5 py-1 text-right font-semibold rounded-lg border ${isZero ? 'border-amber-400 bg-amber-50 text-amber-900' : 'border-slate-200 bg-slate-50'} focus:border-blue-600 outline-none focus:bg-white tabular-nums" /></td>
            <td class="px-4 py-2 text-right whitespace-nowrap space-x-1">
              <button onclick="CajasApp.printSingleGondolaLabel('${this.esc(a.codigoInterno)}', '${this.esc(sucId)}')" class="px-2.5 py-1 rounded-lg bg-slate-900 hover:bg-slate-800 text-white text-xs font-semibold cursor-pointer">${artPromos.length ? 'Cartel Oferta' : 'Etiqueta'}</button>
              <button data-edit-only="true" onclick="CajasApp.openArticuloModal('${this.esc(a.codigoInterno)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-slate-700 text-xs font-semibold cursor-pointer">Editar</button>
            </td>
          </tr>`;
      }).join('') || `<tr><td colspan="6" class="py-8 text-center text-slate-400">Sin artículos con ese filtro</td></tr>`;
    },

    buildAdminGondolaLabel(art, sucId = '') {
      const targetSuc = sucId || this.artLabelSucId || ((this.getRetailBranches()[0] || {}).id) || 'SUC-01';
      const ps = art.preciosSucursal || {};
      const precioNormal = Number(ps[targetSuc] != null ? ps[targetSuc] : art.precioBase) || 0;
      const u = art.esPesable ? 'KG' : 'UN';
      const pr = (this.db.promociones || []).find(p =>
        p.activa !== false
        && String(p.codigoInterno).toUpperCase() === String(art.codigoInterno).toUpperCase()
        && (!p.sucursalId || p.sucursalId === 'TODAS' || p.sucursalId === targetSuc)
      );

      let esPromo = false, promoTitulo = '', promoCondicion = '', promoDestacado = '', promoSubdetalle = '';
      if (pr) {
        esPromo = true;
        promoTitulo = (pr.nombre || 'OFERTA').toUpperCase();
        if (pr.tipoPromo === 'PRECIO_POR_CANTIDAD') {
          const minQ = Number(pr.cantidadMinima) || 2;
          const pUnit = Number(pr.nuevoPrecioUnitario) || precioNormal;
          promoCondicion = `LLEVANDO ${minQ} ${u} O MÁS`;
          promoDestacado = `${this.fmtMoney(pUnit)} /${u}`;
        } else if (pr.tipoPromo === 'NXM') {
          const ll = Number(pr.lleva) || 3;
          const pg = Number(pr.paga) || 2;
          const pEf = ll > 0 ? Math.round((precioNormal * pg) / ll) : precioNormal;
          promoCondicion = `LLEVANDO ${ll} UNIDADES PAGA ${pg}`;
          promoDestacado = `${this.fmtMoney(pEf)} c/u`;
        } else if (pr.tipoPromo === 'SEGUNDA_UNIDAD_PCT') {
          const pct = Number(pr.pctDescuento) || 50;
          const segP = Math.round(precioNormal * (1 - pct / 100));
          const pEf = Math.round((precioNormal + segP) / 2);
          promoCondicion = 'LLEVANDO 2 UNIDADES';
          promoDestacado = `${this.fmtMoney(pEf)} c/u`;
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
        banner: lbl.esPromo ? 'CARTEL OFERTA GÓNDOLA' : 'ETIQUETA DE GÓNDOLA',
        labels: [lbl]
      });
      await this.api('/api/articulos/marcar-etiquetas-impresas', { codigos: [art.codigoInterno] });
      await this.reload();
      this.render();
      this.toast(lbl.esPromo ? `Cartel de oferta enviado (${art.nombre})` : `Etiqueta de góndola enviada (${art.nombre})`);
    },

    async printGondolaBatchChanged() {
      const pend = (this.db.articulos || []).filter(a => a.activo !== false && a.pendienteEtiqueta);
      if (!pend.length) return;
      const labels = pend.map(art => this.buildAdminGondolaLabel(art, art.ultimoCambioSucursal || this.artLabelSucId));
      await this.api('/api/print', { format: 'GONDOLA_LABELS', empresa: 'MIGNANI — CARNES PREMIADAS', banner: `LOTE GÓNDOLA (${labels.length})`, labels });
      await this.api('/api/articulos/marcar-etiquetas-impresas', { codigos: pend.map(a => a.codigoInterno) });
      await this.reload();
      this.render();
      this.toast(`${labels.length} etiqueta(s) / cartel(es) enviado(s)`);
    },

    exportArticulosExcel() {
      if (!window.XLSX) { this.toast('Librería Excel no disponible', false); return; }
      const branches = this.getRetailBranches();
      const rows = (this.db.articulos || []).map(a => {
        const obj = {
          CodigoInterno: a.codigoInterno || '',
          CodigoBarras: a.codigoBarras || '',
          Nombre: a.nombre || '',
          Sector: a.sector || a.rubro || 'Almacén',
          Pesable: a.esPesable ? 'SI' : 'NO',
          IVA: Number(a.iva) || 21,
          PrecioBase: Number(a.precioBase) || 0,
          Activo: a.activo === false ? 'NO' : 'SI'
        };
        branches.forEach(b => {
          obj['Precio_' + b.nombre] = (a.preciosSucursal && a.preciosSucursal[b.id] != null) ? Number(a.preciosSucursal[b.id]) : 0;
        });
        return obj;
      });
      const ws = window.XLSX.utils.json_to_sheet(rows);
      const wb = window.XLSX.utils.book_new();
      window.XLSX.utils.book_append_sheet(wb, ws, 'Articulos');
      window.XLSX.writeFile(wb, `Lista_Articulos_Precios_${this.todayISO()}.xlsx`);
      this.toast(`Exportados ${rows.length} artículos a Excel`);
    },

    downloadPlantillaArticulos(mode = 'sucursal', sucId = '') {
      if (!window.XLSX) { this.toast('Librería Excel no disponible', false); return; }
      const branches = this.getRetailBranches();
      const targetSucId = sucId || this.artSucId || (branches[0] && branches[0].id) || '';
      const targetSuc = branches.find(b => b.id === targetSucId);
      const targetName = targetSuc ? targetSuc.nombre : 'Sucursal';
      const safeName = targetName.replace(/[^a-zA-Z0-9_-]+/g, '_');
      const fecha = this.todayISO();

      const inferTipoCod = (a) => {
        const cb = String(a.codigoBarras || '').trim();
        if (/^\d{1,5}$/.test(cb)) return 'BALANZA';
        if (cb.length >= 8) return 'ENVASE';
        return (String(a.rubro || '').toUpperCase() === 'ALMACEN') ? 'ENVASE' : 'BALANZA';
      };

      const arts = (this.db.articulos || []).slice().sort((a, b) => String(a.codigoInterno || '').localeCompare(String(b.codigoInterno || '')));
      const rows = arts.map(a => {
        const ps = a.preciosSucursal || {};
        if (mode === 'todas') {
          const obj = {
            CodigoInterno: a.codigoInterno || '',
            CodigoBarras: a.codigoBarras || '',
            Nombre: a.nombre || '',
            Sector: a.sector || a.rubro || 'Almacén',
            TipoCodigo: inferTipoCod(a),
            Pesable: a.esPesable ? 'SI' : 'NO'
          };
          branches.forEach(b => {
            const hasKey = Object.prototype.hasOwnProperty.call(ps, b.id);
            obj['Precio_' + b.nombre] = hasKey ? Number(ps[b.id]) : (a.creadoEnPos ? 0 : (Number(a.precioBase) || 0));
          });
          return obj;
        }
        const hasKey = Object.prototype.hasOwnProperty.call(ps, targetSucId);
        return {
          CodigoInterno: a.codigoInterno || '',
          CodigoBarras: a.codigoBarras || '',
          Nombre: a.nombre || '',
          Sector: a.sector || a.rubro || 'Almacén',
          TipoCodigo: inferTipoCod(a),
          Pesable: a.esPesable ? 'SI' : 'NO',
          Precio: hasKey ? Number(ps[targetSucId]) : (a.creadoEnPos ? 0 : (Number(a.precioBase) || 0))
        };
      });

      const instrucciones = [
        { Paso: '1', Descripcion: 'Para actualizar precios existentes: modificá solo el número en la columna Precio (o Precio_Sucursal) y guardá el archivo.' },
        { Paso: '2', Descripcion: 'Para agregar artículos nuevos: agregá filas al final dejando CodigoInterno vacío (el sistema genera C/F/V/P/A automático).' },
        { Paso: '3', Descripcion: 'TipoCodigo = BALANZA: dejá CodigoBarras vacío para que se asigne consecutivo (Carne 1-399, Fiambre 400-799, Verduras 800-899, Panadería 900-999).' },
        { Paso: '4', Descripcion: 'TipoCodigo = ENVASE: escribí el código de barras de la caja o envase del producto.' },
        { Paso: '5', Descripcion: 'Los artículos sin cambios se omiten automáticamente y no generan etiquetas pendientes.' }
      ];

      const wb = window.XLSX.utils.book_new();
      window.XLSX.utils.book_append_sheet(wb, window.XLSX.utils.json_to_sheet(rows), 'Articulos');
      window.XLSX.utils.book_append_sheet(wb, window.XLSX.utils.json_to_sheet(instrucciones), 'Instrucciones');
      const fileName = mode === 'todas'
        ? `Plantilla_Completa_Todas_Sucursales_${fecha}.xlsx`
        : `Plantilla_Precios_${safeName}_${fecha}.xlsx`;
      window.XLSX.writeFile(wb, fileName);
      this.toast(`Plantilla descargada con ${rows.length} artículos`);
    },

    openImportArticulosModal() {
      const branches = this.getRetailBranches();
      const defSucId = this.artSucId || (branches[0] && branches[0].id) || '';
      const defSucObj = branches.find(b => b.id === defSucId) || branches[0];
      const defSucName = defSucObj ? defSucObj.nombre : 'Sucursal';

      this.openModal('Importar Lista de Artículos y Precios (Excel / CSV)', `
        <div class="space-y-4 text-xs">
          <div class="space-y-2">
            <label class="block font-semibold text-slate-700">1. Sucursal destino</label>
            <select id="imp-suc-def" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              ${branches.map(b => `<option value="${this.esc(b.id)}" ${b.id === defSucId ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
            </select>
          </div>
          <div class="bg-slate-50 border border-slate-200 rounded-xl p-3.5 text-slate-600 space-y-2">
            <div class="font-bold text-slate-800">2. Descargá la plantilla con todos los artículos</div>
            <p>Incluye todos los artículos actuales con sus precios cargados. Modificá precios o agregá filas nuevas al final (dejando <b>CodigoInterno</b> vacío).</p>
            <div class="flex flex-wrap gap-2 pt-1">
              <button type="button" id="imp-btn-dl-suc" class="px-3 py-2 rounded-lg bg-slate-900 hover:bg-slate-800 text-white font-semibold cursor-pointer">Descargar plantilla para ${this.esc(defSucName)}</button>
              <button type="button" onclick="CajasApp.downloadPlantillaArticulos('todas')" class="px-3 py-2 rounded-lg border border-slate-300 bg-white hover:bg-slate-100 text-slate-700 font-semibold cursor-pointer">Plantilla todas las sucursales</button>
            </div>
          </div>
          <div class="space-y-1.5">
            <label class="block font-semibold text-slate-700">3. Subí el archivo completado (.xlsx / .csv)</label>
            <input id="imp-file" type="file" accept=".xlsx,.xls,.csv" class="w-full px-2 py-2 rounded-lg border border-slate-300 bg-white" />
          </div>
          <label class="flex items-start gap-2 rounded-xl border border-amber-200 bg-amber-50/70 p-2.5 cursor-pointer text-amber-950">
            <input id="imp-replace-all" type="checkbox" class="mt-0.5 rounded border-amber-400" />
            <span><b>Reemplazar catálogo completo</b> (reescribe todos los códigos internos con los del Excel y limpia los códigos anteriores). Úsalo solo cuando subís una lista maestra completa reorganizada.</span>
          </label>
          <div id="imp-preview" class="hidden rounded-xl border border-slate-200 bg-blue-50/60 p-3 text-slate-800"></div>
          <div class="flex justify-end gap-2">
            <button type="button" onclick="CajasApp.closeModal()" class="px-4 py-2 rounded-lg border border-slate-300 bg-white font-semibold cursor-pointer">Cancelar</button>
            <button type="button" id="imp-btn-run" disabled class="px-4 py-2 rounded-lg bg-blue-600 disabled:bg-slate-300 text-white font-semibold cursor-pointer">Importar Lista</button>
          </div>
        </div>
      `, 'max-w-xl');

      const sucSel = document.getElementById('imp-suc-def');
      const dlSucBtn = document.getElementById('imp-btn-dl-suc');
      const updateDlLabel = () => {
        const b = branches.find(x => x.id === sucSel.value);
        dlSucBtn.textContent = `Descargar plantilla para ${b ? b.nombre : 'Sucursal'}`;
      };
      sucSel.onchange = () => { updateDlLabel(); };
      dlSucBtn.onclick = () => this.downloadPlantillaArticulos('sucursal', sucSel.value);

      let parsedItems = [];
      const fileInp = document.getElementById('imp-file');
      const prevEl = document.getElementById('imp-preview');
      const runBtn = document.getElementById('imp-btn-run');

      fileInp.onchange = async (ev) => {
        const file = ev.target.files && ev.target.files[0];
        if (!file || !window.XLSX) return;
        const buf = await file.arrayBuffer();
        const wb = window.XLSX.read(buf, { type: 'array' });
        const ws = wb.Sheets[wb.SheetNames[0]];
        const rows = window.XLSX.utils.sheet_to_json(ws, { defval: '' });
        parsedItems = rows.map(r => {
          const preciosSucursal = {};
          branches.forEach(b => {
            const colKey = Object.keys(r).find(k => k.trim().toLowerCase() === ('precio_' + b.nombre).toLowerCase());
            if (colKey && r[colKey] !== '' && !isNaN(Number(r[colKey]))) {
              preciosSucursal[b.id] = Number(r[colKey]);
            }
          });
          const item = {
            codigoInterno: String(r.CodigoInterno || r.codigoInterno || r.Codigo || '').trim().toUpperCase(),
            codigoBarras: String(r.CodigoBarras || r.codigoBarras || r.Barras || '').trim(),
            tipoCodigo: String(r.TipoCodigo || r.tipoCodigo || '').trim().toUpperCase(),
            nombre: String(r.Nombre || r.nombre || r.Descripcion || r.Producto || '').trim(),
            sector: String(r.Sector || r.sector || r.Rubro || 'Almacén').trim(),
            esPesable: /^(si|s|true|1|kg)$/i.test(String(r.Pesable || r.pesable || '').trim()),
            iva: Number(r.IVA || r.iva) || 21,
            precioBase: Number(r.PrecioBase || r.precioBase || 0) || 0
          };
          if (Object.keys(preciosSucursal).length > 0) item.preciosSucursal = preciosSucursal;
          else if (r.Precio !== undefined && r.Precio !== '' && !isNaN(Number(r.Precio))) item.precio = Number(r.Precio);
          return item;
        }).filter(x => x.codigoInterno || x.nombre);

        const existingMap = new Set((this.db.articulos || []).map(a => String(a.codigoInterno || '').toUpperCase()));
        let cntNew = 0, cntExisting = 0;
        parsedItems.forEach(it => {
          if (it.codigoInterno && existingMap.has(it.codigoInterno)) cntExisting++;
          else cntNew++;
        });
        prevEl.classList.remove('hidden');
        prevEl.innerHTML = `<strong>${parsedItems.length}</strong> fila(s) leída(s): <b>${cntExisting}</b> existente(s) para verificar/actualizar y <b>${cntNew}</b> artículo(s) nuevo(s) para dar de alta.`;
        runBtn.disabled = parsedItems.length === 0;
      };

      runBtn.onclick = async () => {
        if (!parsedItems.length) return;
        const replaceAll = Boolean(document.getElementById('imp-replace-all') && document.getElementById('imp-replace-all').checked);
        if (replaceAll) {
          const okConfirm = await window.SuiteDialog.confirm(
            `Se va a reemplazar TODO el catálogo actual por los ${parsedItems.length} artículos del Excel (reescribiendo códigos internos y precios). ¿Deseás continuar?`,
            { title: 'Confirmar reemplazo de catálogo', confirmText: 'Sí, reemplazar todo', danger: true }
          );
          if (!okConfirm) return;
        }
        runBtn.disabled = true;
        runBtn.textContent = replaceAll ? 'Reemplazando catálogo...' : 'Importando...';
        try {
          const sucId = sucSel.value;
          const res = await this.api('/api/articulos/importar-masivo', {
            sucursalId: sucId,
            usuario: this.getAdminActorName(),
            reemplazarCatalogo: replaceAll,
            items: parsedItems
          });
          await this.reload();
          this.closeModal();
          this.render();
          let msg = `Importación lista:\n• ${res.creados} artículo(s) nuevo(s) creado(s)\n• ${res.actualizados} artículo(s) actualizado(s)\n• ${res.sinCambios || 0} sin cambios\n• ${res.omitidos} omitido(s)`;
          if (res.errores && res.errores.length) msg += `\n\nObservaciones:\n- ` + res.errores.slice(0, 8).join('\n- ');
          window.SuiteDialog.alert(msg, { title: 'Importación de artículos', type: 'success' });
        } catch (err) {
          this.toast(err.message, false);
          runBtn.disabled = false;
          runBtn.textContent = 'Importar Lista';
        }
      };
    },

    renderMovimientosCajeros(box) {
      const branches = this.getRetailBranches();
      const fSuc = this.movSucFilter || 'TODAS';
      const fTipo = this.movTipoFilter || 'TODOS';
      const fFecha = this.movFechaFilter || '';
      const allMovs = (this.db.movimientosCajaSucursal || []).filter(m => {
        if (fSuc !== 'TODAS' && m.sucursalId !== fSuc) return false;
        if (fTipo !== 'TODOS' && String(m.tipo || '').toUpperCase() !== fTipo) return false;
        if (fFecha && String(m.fecha || '').slice(0, 10) !== fFecha) return false;
        return true;
      });
      const anulados = (this.db.ventas || []).filter(v => {
        if (String(v.estado || '').toUpperCase() !== 'ANULADA') return false;
        if (fSuc !== 'TODAS' && v.sucursalId !== fSuc) return false;
        if (fFecha && String(v.fecha || '').slice(0, 10) !== fFecha) return false;
        return true;
      });

      const totIng = allMovs.filter(m => m.tipo === 'INGRESO_CAJA').reduce((a, b) => a + Number(b.monto || 0), 0);
      const totRet = allMovs.filter(m => m.tipo === 'RETIRO_TESORERIA').reduce((a, b) => a + Number(b.monto || 0), 0);
      const totEgr = allMovs.filter(m => m.tipo !== 'INGRESO_CAJA' && m.tipo !== 'RETIRO_TESORERIA').reduce((a, b) => a + Number(b.monto || 0), 0);

      box.innerHTML = `
        <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm flex flex-wrap items-end justify-between gap-3 text-xs">
          <div class="flex flex-wrap items-end gap-2.5">
            <div>
              <label class="block text-[10.5px] font-bold uppercase text-slate-500 mb-1">Sucursal</label>
              <select onchange="CajasApp.movSucFilter=this.value; CajasApp.render();" class="px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="TODAS">Todas las sucursales</option>
                ${branches.map(b => `<option value="${this.esc(b.id)}" ${fSuc === b.id ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
              </select>
            </div>
            <div>
              <label class="block text-[10.5px] font-bold uppercase text-slate-500 mb-1">Tipo</label>
              <select onchange="CajasApp.movTipoFilter=this.value; CajasApp.render();" class="px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="TODOS" ${fTipo === 'TODOS' ? 'selected' : ''}>Todos</option>
                <option value="INGRESO_CAJA" ${fTipo === 'INGRESO_CAJA' ? 'selected' : ''}>Ingresos de Caja</option>
                <option value="GASTO_SUCURSAL" ${fTipo === 'GASTO_SUCURSAL' ? 'selected' : ''}>Gastos de Sucursal</option>
                <option value="RETIRO_TESORERIA" ${fTipo === 'RETIRO_TESORERIA' ? 'selected' : ''}>Retiros a Tesorería</option>
                <option value="ADELANTO_EMPLEADO" ${fTipo === 'ADELANTO_EMPLEADO' ? 'selected' : ''}>Adelantos RRHH</option>
                <option value="MERCADERIA_EMPLEADO" ${fTipo === 'MERCADERIA_EMPLEADO' ? 'selected' : ''}>Mercadería RRHH</option>
                <option value="PAGO_COMPRA_LOCAL" ${fTipo === 'PAGO_COMPRA_LOCAL' ? 'selected' : ''}>Compras en Efectivo</option>
              </select>
            </div>
            <div>
              <label class="block text-[10.5px] font-bold uppercase text-slate-500 mb-1">Fecha</label>
              <input type="date" value="${this.esc(fFecha)}" onchange="CajasApp.movFechaFilter=this.value; CajasApp.render();" class="px-3 py-1.5 rounded-lg border border-slate-300 bg-white" />
            </div>
            ${fFecha ? `<button onclick="CajasApp.movFechaFilter=''; CajasApp.render();" class="px-2.5 py-1.5 rounded-lg border border-slate-200 text-slate-600 hover:bg-slate-100 font-semibold cursor-pointer">Todas</button>` : ''}
          </div>
          <div class="flex flex-wrap gap-3 text-right">
            <div><div class="text-[10px] uppercase text-slate-500 font-semibold">Ingresos Caja</div><div class="font-bold text-emerald-700 tabular-nums">${this.fmtMoney(totIng)}</div></div>
            <div><div class="text-[10px] uppercase text-slate-500 font-semibold">Retiros</div><div class="font-bold text-blue-700 tabular-nums">${this.fmtMoney(totRet)}</div></div>
            <div><div class="text-[10px] uppercase text-slate-500 font-semibold">Egresos/RRHH</div><div class="font-bold text-rose-700 tabular-nums">${this.fmtMoney(totEgr)}</div></div>
          </div>
        </div>

        <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-hidden">
          <div class="px-5 py-3 bg-slate-50 border-b border-slate-200 text-xs font-bold text-slate-800">Movimientos registrados por cajeros (${allMovs.length})</div>
          <div class="overflow-x-auto">
            <table class="w-full text-xs">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[10.5px] uppercase">
                <tr>
                  <th class="px-4 py-2.5 text-left font-semibold">Fecha / Hora</th>
                  <th class="px-3 py-2.5 text-left font-semibold">Sucursal</th>
                  <th class="px-3 py-2.5 text-left font-semibold">Tipo</th>
                  <th class="px-3 py-2.5 text-left font-semibold">Detalle</th>
                  <th class="px-3 py-2.5 text-left font-semibold">Cajero</th>
                  <th class="px-4 py-2.5 text-right font-semibold">Importe</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${allMovs.map(m => {
                  const isIng = m.tipo === 'INGRESO_CAJA';
                  const isRet = m.tipo === 'RETIRO_TESORERIA';
                  return `<tr class="hover:bg-slate-50">
                    <td class="px-4 py-2.5 whitespace-nowrap text-slate-600">${this.esc(m.fecha)} ${this.esc(m.hora || '')}</td>
                    <td class="px-3 py-2.5 font-semibold">${this.esc(m.sucursalNombre || m.sucursalId)}</td>
                    <td class="px-3 py-2.5"><span class="px-2 py-0.5 rounded-full text-[10px] font-bold ${isIng ? 'bg-emerald-50 text-emerald-700 border border-emerald-200' : (isRet ? 'bg-blue-50 text-blue-700 border border-blue-200' : 'bg-rose-50 text-rose-700 border border-rose-200')}">${this.esc(String(m.tipo || '').replace(/_/g, ' '))}</span>${isRet ? this.formatRetiroEstadoBadge(m) : ''}</td>
                    <td class="px-3 py-2.5 text-slate-700">${this.esc(m.concepto || '')}</td>
                    <td class="px-3 py-2.5 text-slate-600">${this.esc(m.cajero || m.responsable || '-')}</td>
                    <td class="px-4 py-2.5 text-right font-bold tabular-nums ${isIng ? 'text-emerald-700' : 'text-slate-900'}">${isIng ? '+' : ''}${this.fmtMoney(m.monto)}</td>
                  </tr>`;
                }).join('') || '<tr><td colspan="6" class="px-4 py-10 text-center text-slate-400">Sin movimientos con estos filtros.</td></tr>'}
              </tbody>
            </table>
          </div>
        </div>

        ${anulados.length > 0 ? `
          <div class="bg-white border border-rose-200 rounded-xl shadow-sm overflow-hidden">
            <div class="px-5 py-3 bg-rose-50 border-b border-rose-200 text-xs font-bold text-rose-900">Tickets Anulados (${anulados.length})</div>
            <div class="overflow-x-auto">
              <table class="w-full text-xs">
                <thead class="bg-rose-50/50 border-b border-rose-100 text-rose-800 text-[10.5px] uppercase">
                  <tr>
                    <th class="px-4 py-2 text-left">Fecha / Hora</th>
                    <th class="px-3 py-2 text-left">Sucursal</th>
                    <th class="px-3 py-2 text-left">Ticket</th>
                    <th class="px-3 py-2 text-left">Motivo</th>
                    <th class="px-3 py-2 text-left">Autorizó</th>
                    <th class="px-4 py-2 text-right">Importe</th>
                  </tr>
                </thead>
                <tbody class="divide-y divide-rose-100">
                  ${anulados.map(a => `<tr>
                    <td class="px-4 py-2 whitespace-nowrap">${this.esc(a.fecha)} ${this.esc(a.anuladaHora || a.hora || '')}</td>
                    <td class="px-3 py-2 font-semibold">${this.esc(a.sucursalNombre || a.sucursalId)}</td>
                    <td class="px-3 py-2 font-mono font-bold">#${this.esc(a.numero)}</td>
                    <td class="px-3 py-2">${this.esc(a.anuladaMotivo || 'Sin motivo')}</td>
                    <td class="px-3 py-2">${this.esc(a.anuladaPor || a.cajero || '-')}</td>
                    <td class="px-4 py-2 text-right font-bold text-rose-800 tabular-nums">${this.fmtMoney(a.total)}</td>
                  </tr>`).join('')}
                </tbody>
              </table>
            </div>
          </div>` : ''}
      `;
    },

    async printComboGondolaAdmin(promoId) {
      const pr = (this.db.promociones || []).find(p => p.id === promoId);
      if (!pr) return;
      const arts = this.db.articulos || [];
      let sumReg = 0;
      const parts = [];
      (pr.componentes || []).forEach(c => {
        const a = arts.find(x => x.codigoInterno === c.codigoInterno);
        const pu = a ? (Number(a.precioBase) || 0) : 0;
        const qty = Number(c.cantidad) || 1;
        sumReg += pu * qty;
        parts.push(c.esPesable ? `${qty}kg ${c.nombre}` : `${qty}x ${c.nombre}`);
      });
      const precioCombo = Number(pr.precioCombo) || Number(pr.nuevoPrecioUnitario) || 0;
      await this.api('/api/impresion/comandera', {
        format: 'GONDOLA_LABELS',
        sucursal: pr.sucursalId || 'TODAS',
        labels: [{
          esPromo: true,
          codigoInterno: pr.codigoInterno || pr.id,
          codigoBarras: pr.codigoInterno || pr.id,
          nombre: pr.nombre || 'COMBO',
          precio: precioCombo,
          precioNormal: Math.round(sumReg * 100) / 100,
          unidad: 'COMBO',
          promoTitulo: 'COMBO',
          promoCondicion: parts.join(' + ').toUpperCase(),
          promoDestacado: this.fmtMoney(precioCombo),
          promoSubdetalle: '',
          promoTexto: 'COMBO · ' + parts.join(' + '),
          fecha: new Date().toLocaleDateString('es-AR')
        }]
      });
      this.toast('Cartel de combo enviado a impresora');
    },

    openPromoAdminModal(promoId = null, defaultTipo = null) {
      const branches = this.getRetailBranches();
      const existing = promoId ? (this.db.promociones || []).find(p => p.id === promoId) : null;
      const initTipo = existing ? String(existing.tipoPromo || 'PRECIO_POR_CANTIDAD').toUpperCase() : (defaultTipo || 'PRECIO_POR_CANTIDAD');
      const arts = (this.db.articulos || []).filter(a => a.activo !== false);
      let selectedArt = (existing && initTipo !== 'COMBO') ? (arts.find(a => a.codigoInterno === existing.codigoInterno) || arts[0]) : arts[0];
      let comboComps = (existing && initTipo === 'COMBO' && Array.isArray(existing.componentes))
        ? existing.componentes.map(c => ({
            codigoInterno: c.codigoInterno,
            nombre: c.nombre,
            unidad: c.unidad || (c.esPesable ? 'KG' : 'UN'),
            esPesable: !!c.esPesable,
            cantidad: Number(c.cantidad) || 1,
            toleranciaKg: c.esPesable ? (Number(c.toleranciaKg) >= 0 ? Number(c.toleranciaKg) : 0.15) : 0
          }))
        : [];

      this.openModal(existing ? (initTipo === 'COMBO' ? 'Editar combo' : 'Editar oferta') : (initTipo === 'COMBO' ? 'Nuevo combo de productos' : 'Nueva oferta / combo'), `
        <form id="adm-promo-form" class="space-y-3 text-xs">
          <div class="grid grid-cols-2 gap-2.5">
            <select name="tipoPromo" id="adm-prm-tipo" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              <option value="COMBO" ${initTipo === 'COMBO' ? 'selected' : ''}>Combo de productos (2+ art., UN o KG)</option>
              <option value="PRECIO_POR_CANTIDAD" ${initTipo === 'PRECIO_POR_CANTIDAD' ? 'selected' : ''}>Precio por cantidad</option>
              <option value="NXM" ${initTipo === 'NXM' ? 'selected' : ''}>Lleva N y paga M (ej: 3x2)</option>
              <option value="SEGUNDA_UNIDAD_PCT" ${initTipo === 'SEGUNDA_UNIDAD_PCT' ? 'selected' : ''}>2da unidad con % descuento</option>
            </select>
            <select name="sucursalId" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              <option value="TODAS" ${(!existing || existing.sucursalId === 'TODAS') ? 'selected' : ''}>Todas las sucursales</option>
              ${branches.map(b => `<option value="${this.esc(b.id)}" ${(existing && existing.sucursalId === b.id) ? 'selected' : ''}>${this.esc(b.nombre)}</option>`).join('')}
            </select>
          </div>
          <div id="adm-prm-single-wrap">
            <label class="block font-semibold text-slate-600 mb-1">Buscar artículo *</label>
            <input type="hidden" name="codigoInterno" id="adm-prm-ci" value="${selectedArt ? this.esc(selectedArt.codigoInterno) : ''}" />
            <input type="text" id="adm-prm-q" value="${existing && initTipo !== 'COMBO' ? this.esc(existing.articuloNombre) : ''}" placeholder="Nombre o código..." class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
            <div id="adm-prm-list" class="mt-1 max-h-28 overflow-y-auto border border-slate-200 rounded-lg divide-y divide-slate-100 bg-white"></div>
          </div>
          <div id="adm-prm-dyn" class="bg-slate-50 border border-slate-200 rounded-xl p-3"></div>
          <div class="grid grid-cols-2 gap-2.5 items-center">
            <input name="nombre" value="${this.esc(existing ? existing.nombre : '')}" placeholder="Nombre (ej: Combo Fernet / OFERTA)" class="px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
            <label class="flex items-center gap-2 font-semibold"><input type="checkbox" name="activa" ${(!existing || existing.activa !== false) ? 'checked' : ''} /> Activa</label>
          </div>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Guardar</button>
        </form>`, 'max-w-xl');

      const singleWrap = document.getElementById('adm-prm-single-wrap');
      const qInp = document.getElementById('adm-prm-q');
      const ciInp = document.getElementById('adm-prm-ci');
      const listEl = document.getElementById('adm-prm-list');
      const tipoSel = document.getElementById('adm-prm-tipo');
      const dynEl = document.getElementById('adm-prm-dyn');

      const renderAdmCombo = () => {
        const sumReg = comboComps.reduce((acc, c) => {
          const a = arts.find(x => x.codigoInterno === c.codigoInterno);
          return acc + (a ? (Number(a.precioBase) || 0) : 0) * (Number(c.cantidad) || 0);
        }, 0);
        const curPriceEl = document.getElementById('adm-cmb-precio');
        const curVal = curPriceEl ? curPriceEl.value : (existing && (existing.precioCombo || existing.nuevoPrecioUnitario) ? (existing.precioCombo || existing.nuevoPrecioUnitario) : (sumReg > 0 ? Math.round((sumReg * 0.9) / 100) * 100 : ''));
        const prevQ = document.getElementById('adm-cmb-q') ? document.getElementById('adm-cmb-q').value : '';
        dynEl.innerHTML = `
          <div class="space-y-2.5">
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Agregar productos al combo (mínimo 2)</label>
              <input type="text" id="adm-cmb-q" value="${this.esc(prevQ)}" placeholder="Buscar artículo por nombre o código..." class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-semibold" />
              <div id="adm-cmb-slist" class="mt-1 max-h-28 overflow-y-auto border border-slate-200 rounded-lg divide-y divide-slate-100 bg-white"></div>
            </div>
            <div class="border border-slate-200 rounded-lg bg-white overflow-hidden">
              <div class="px-3 py-1.5 bg-slate-800 text-white text-[10px] font-bold uppercase flex justify-between">
                <span>Componentes (${comboComps.length})</span>
                <span class="tabular-nums">Ref. lista: ${this.fmtMoney(sumReg)}</span>
              </div>
              <div class="divide-y divide-slate-100">
                ${comboComps.map((c, i) => `
                  <div class="p-2 flex flex-wrap items-center justify-between gap-2">
                    <div class="min-w-0 flex-1 font-semibold text-slate-800 truncate">${this.esc(c.nombre)} <span class="text-slate-400 text-[10px]">(${this.esc(c.codigoInterno)})</span></div>
                    <div class="flex items-center gap-1.5">
                      <label class="text-[10px] text-slate-500 font-semibold">${c.esPesable ? 'Kg:' : 'Cant:'}</label>
                      <input type="number" step="${c.esPesable ? '0.05' : '1'}" min="${c.esPesable ? '0.05' : '1'}" value="${c.cantidad}" data-acmb-qty="${i}" class="w-16 px-1.5 py-1 rounded border border-slate-300 text-right font-bold tabular-nums" />
                      ${c.esPesable ? `<label class="text-[10px] text-amber-700 font-semibold">±Kg:</label><input type="number" step="0.01" min="0" max="2" value="${c.toleranciaKg}" data-acmb-tol="${i}" class="w-16 px-1.5 py-1 rounded border border-amber-300 bg-amber-50 text-right font-bold tabular-nums" />` : ''}
                      <button type="button" data-acmb-del="${i}" class="px-1.5 py-1 rounded bg-rose-50 text-rose-700 font-bold cursor-pointer">✕</button>
                    </div>
                  </div>`).join('') || `<div class="p-3 text-center text-slate-400">Hacé clic en 2 o más artículos arriba para armar el combo.</div>`}
              </div>
            </div>
            <div>
              <label class="block font-semibold text-slate-700 mb-1">Precio final del combo ($) *</label>
              <input name="precioCombo" id="adm-cmb-precio" type="number" step="0.01" min="1" value="${curVal}" required class="w-full px-3 py-2 rounded-lg border-2 border-emerald-600 bg-white font-bold text-emerald-800 tabular-nums" />
            </div>
          </div>`;

        const paintS = () => {
          const q = (document.getElementById('adm-cmb-q')?.value || '').trim().toUpperCase();
          const m = (!q ? arts.slice(0, 15) : arts.filter(a => a.nombre.toUpperCase().includes(q) || a.codigoInterno.includes(q)).slice(0, 20));
          const sl = document.getElementById('adm-cmb-slist');
          if (!sl) return;
          sl.innerHTML = m.map(a => `<div data-add-ci="${this.esc(a.codigoInterno)}" class="acmb-add px-3 py-1.5 flex justify-between hover:bg-blue-50 cursor-pointer"><span class="truncate">${this.esc(a.nombre)}</span><span class="tabular-nums text-slate-500 ml-2">+ ${this.fmtMoney(a.precioBase)}/${a.esPesable ? 'kg' : 'un'}</span></div>`).join('');
          sl.querySelectorAll('.acmb-add').forEach(r => {
            r.onclick = () => {
              const a = arts.find(x => x.codigoInterno === r.getAttribute('data-add-ci'));
              if (!a) return;
              const ex = comboComps.find(x => x.codigoInterno === a.codigoInterno);
              if (ex) ex.cantidad = Math.round((Number(ex.cantidad) + 1) * 1000) / 1000;
              else comboComps.push({ codigoInterno: a.codigoInterno, nombre: a.nombre, unidad: a.esPesable ? 'KG' : 'UN', esPesable: !!a.esPesable, cantidad: 1, toleranciaKg: a.esPesable ? 0.15 : 0 });
              renderAdmCombo();
            };
          });
        };
        document.getElementById('adm-cmb-q').oninput = paintS;
        paintS();
        dynEl.querySelectorAll('[data-acmb-qty]').forEach(inp => { inp.oninput = () => { const i = Number(inp.getAttribute('data-acmb-qty')); if (comboComps[i]) comboComps[i].cantidad = Math.max(0.01, Number(inp.value) || 1); }; });
        dynEl.querySelectorAll('[data-acmb-tol]').forEach(inp => { inp.oninput = () => { const i = Number(inp.getAttribute('data-acmb-tol')); if (comboComps[i]) comboComps[i].toleranciaKg = Math.max(0, Number(inp.value) || 0); }; });
        dynEl.querySelectorAll('[data-acmb-del]').forEach(btn => { btn.onclick = () => { comboComps.splice(Number(btn.getAttribute('data-acmb-del')), 1); renderAdmCombo(); }; });
      };

      const paintDyn = () => {
        const t = tipoSel.value;
        singleWrap.classList.toggle('hidden', t === 'COMBO');
        if (t === 'COMBO') { renderAdmCombo(); return; }
        const uLbl = (selectedArt && selectedArt.esPesable) ? 'KG' : 'UN';
        const baseP = selectedArt ? Number(selectedArt.precioBase) || 1000 : 1000;
        if (t === 'NXM') {
          dynEl.innerHTML = `<div class="grid grid-cols-2 gap-2.5"><div><label class="block font-semibold mb-1">Lleva *</label><input name="lleva" type="number" min="2" value="${existing && existing.lleva ? existing.lleva : 3}" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-bold tabular-nums"/></div><div><label class="block font-semibold mb-1">Paga *</label><input name="paga" type="number" min="1" value="${existing && existing.paga ? existing.paga : 2}" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-bold tabular-nums"/></div></div>`;
        } else if (t === 'SEGUNDA_UNIDAD_PCT') {
          dynEl.innerHTML = `<div><label class="block font-semibold mb-1">% descuento en 2da unidad *</label><input name="pctDescuento" type="number" min="5" max="100" value="${existing && existing.pctDescuento ? existing.pctDescuento : 50}" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-bold tabular-nums"/></div>`;
        } else {
          dynEl.innerHTML = `<div class="grid grid-cols-2 gap-2.5"><div><label class="block font-semibold mb-1">Cantidad mínima (${uLbl}) *</label><input name="cantidadMinima" type="number" step="${uLbl === 'KG' ? '0.1' : '1'}" min="0.5" value="${existing && existing.cantidadMinima ? existing.cantidadMinima : 3}" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-bold tabular-nums"/></div><div><label class="block font-semibold mb-1">Precio oferta /${uLbl} ($) *</label><input name="nuevoPrecioUnitario" type="number" step="0.01" min="1" value="${existing && existing.nuevoPrecioUnitario ? existing.nuevoPrecioUnitario : Math.round((baseP * 0.9) / 50) * 50}" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white font-bold text-blue-700 tabular-nums"/></div></div>`;
        }
      };

      const paintArts = () => {
        const q = qInp.value.trim().toUpperCase();
        const m = (!q ? arts.slice(0, 20) : arts.filter(a => a.nombre.toUpperCase().includes(q) || a.codigoInterno.includes(q)).slice(0, 25));
        listEl.innerHTML = m.map(a => `<div data-ci="${this.esc(a.codigoInterno)}" class="adm-prm-row px-3 py-1.5 flex justify-between cursor-pointer ${selectedArt && selectedArt.codigoInterno === a.codigoInterno ? 'bg-blue-600 text-white font-semibold' : 'hover:bg-slate-50'}"><span class="truncate">${this.esc(a.nombre)}</span><span class="tabular-nums ml-2">${this.fmtMoney(a.precioBase)}</span></div>`).join('');
        listEl.querySelectorAll('.adm-prm-row').forEach(r => {
          r.onclick = () => {
            selectedArt = arts.find(x => x.codigoInterno === r.getAttribute('data-ci')) || selectedArt;
            ciInp.value = selectedArt.codigoInterno;
            if (selectedArt.esPesable && tipoSel.value !== 'PRECIO_POR_CANTIDAD' && tipoSel.value !== 'COMBO') tipoSel.value = 'PRECIO_POR_CANTIDAD';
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
        const tipo = String(fd.get('tipoPromo') || '').toUpperCase();
        if (tipo === 'COMBO') {
          if (comboComps.length < 2) { this.toast('Agregá al menos 2 productos al combo'); return; }
          await this.api('/api/promociones/guardar', {
            id: existing ? existing.id : '',
            tipoPromo: 'COMBO',
            nombre: fd.get('nombre') || 'Combo',
            sucursalId: fd.get('sucursalId'),
            precioCombo: Number(fd.get('precioCombo')) || 0,
            componentes: comboComps,
            activa: fd.get('activa') === 'on',
            autorizadoPor: this.getAdminActorName()
          });
        } else {
          await this.api('/api/promociones/guardar', {
            id: existing ? existing.id : '',
            codigoInterno: fd.get('codigoInterno'),
            nombre: fd.get('nombre'),
            tipoPromo: tipo,
            sucursalId: fd.get('sucursalId'),
            lleva: Number(fd.get('lleva')) || 0,
            paga: Number(fd.get('paga')) || 0,
            cantidadMinima: Number(fd.get('cantidadMinima')) || 0,
            nuevoPrecioUnitario: Number(fd.get('nuevoPrecioUnitario')) || 0,
            pctDescuento: Number(fd.get('pctDescuento')) || 0,
            activa: fd.get('activa') === 'on',
            autorizadoPor: this.getAdminActorName()
          });
        }
        this.closeModal();
        this.artTab = 'promos';
        await this.reload();
        this.render();
        this.toast(tipo === 'COMBO' ? 'Combo guardado' : 'Oferta guardada');
      };
    },

    async deletePromoAdmin(id) {
      await this.api('/api/promociones/eliminar', { id, autorizadoPor: this.getAdminActorName() });
      await this.reload();
      this.render();
      this.toast('Oferta eliminada');
    },

    async saveInlineBranchPrice(ci, sucId, val) {
      const num = Number(val);
      if (isNaN(num) || num < 0) return;
      await this.api('/api/articulos/precio-sucursal', { codigoInterno: ci, sucursalId: sucId, nuevoPrecio: num, usuario: this.getAdminActorName(), origen: 'Panel Unificado' });
      await this.reload();
      this.toast(num > 0 ? 'Precio actualizado' : 'Precio fijado en $ 0,00');
    },

    openArticuloModal(ci = null) {
      const branches = this.getRetailBranches();
      const art = ci ? (this.db.articulos || []).find(a => a.codigoInterno === ci) : null;
      const ps = (art && art.preciosSucursal) || {};
      const initIsBalanza = art ? /^\d{1,5}$/.test(String(art.codigoBarras || '').trim()) : true;
      const initIva = (art && Math.abs(Number(art.iva) - 10.5) < 0.2) ? '10.5' : '21';
      const origRubro = art ? String(art.rubro || 'ALMACEN').toUpperCase() : '';
      const origCode = art ? String(art.codigoInterno || '') : '';

      this.openModal(art ? `${art.nombre} (${art.codigoInterno})` : 'Alta de artículo', `
        <form id="adm-art-form" class="space-y-3.5 text-xs">
          <div class="grid grid-cols-2 gap-2">
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Sector *</label>
              <select id="adm-art-rubro" name="rubro" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                ${[['CARNE', 'Carne (C)'], ['FIAMBRE', 'Fiambre (F)'], ['VERDURA', 'Verduras (V)'], ['PANADERIA', 'Panadería (P)'], ['ALMACEN', 'Almacén (A)']].map(([k, lbl]) => `<option value="${k}" ${(art && art.rubro === k) ? 'selected' : ''}>${lbl}</option>`).join('')}
              </select>
            </div>
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Código interno (auto)</label>
              <input id="adm-art-ci" name="codigoInterno" value="${this.esc(origCode)}" readonly placeholder="Código (auto)" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-slate-100 font-semibold font-mono" />
            </div>
          </div>
          <div id="adm-art-sector-change-note" class="hidden p-2.5 rounded-lg bg-amber-50 border border-amber-200 text-amber-900 text-[11px] font-medium"></div>
          <div class="grid grid-cols-2 gap-2">
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Tipo de código de barras</label>
              <select id="adm-art-tipo-cod" name="tipoCodigo" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="BALANZA" ${initIsBalanza ? 'selected' : ''}>Balanza (consecutivo por sector)</option>
                <option value="ENVASE" ${!initIsBalanza ? 'selected' : ''}>Envase / Caja (manual o lector)</option>
              </select>
            </div>
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Código de barras / PLU</label>
              <input id="adm-art-barras" name="codigoBarras" value="${this.esc(art ? art.codigoBarras : '')}" placeholder="Barras o PLU (único)" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold font-mono" />
              <div id="adm-art-barras-hint" class="text-[10.5px] text-slate-500 mt-0.5"></div>
            </div>
          </div>
          <input name="nombre" required value="${this.esc(art ? art.nombre : '')}" placeholder="Descripción del artículo *" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold uppercase" />
          <div class="grid grid-cols-1 sm:grid-cols-3 gap-2 items-end">
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Unidad de venta *</label>
              <select id="adm-art-unidad" name="unidadVenta" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="KG" ${(art && art.esPesable) ? 'selected' : ''}>Por Kilo (KG — pesable)</option>
                <option value="UN" ${(!art || !art.esPesable) ? 'selected' : ''}>Por Unidad (UN)</option>
              </select>
            </div>
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Alícuota IVA *</label>
              <select id="adm-art-iva" name="iva" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="21" ${initIva === '21' ? 'selected' : ''}>IVA 21% (General)</option>
                <option value="10.5" ${initIva === '10.5' ? 'selected' : ''}>IVA 10,5% (Reducida)</option>
              </select>
            </div>
            <div>
              <label class="block text-[11px] font-semibold text-slate-600 mb-1">Precio base $</label>
              <div class="flex items-center gap-1.5">
                <input id="art-base-p" name="precioBase" type="number" step="0.01" min="0" value="${art ? Number(art.precioBase || 0) : 0}" class="w-full px-2.5 py-2 rounded-lg border border-slate-300 font-semibold tabular-nums" />
                <button type="button" onclick="document.querySelectorAll('.suc-p-inp').forEach(i=>i.value=document.getElementById('art-base-p').value)" class="px-2 py-2 rounded-lg border border-slate-200 bg-slate-100 hover:bg-slate-200 font-semibold cursor-pointer whitespace-nowrap" title="Copiar precio base a todas las sucursales">Copiar</button>
              </div>
            </div>
          </div>
          <div class="grid grid-cols-2 sm:grid-cols-3 gap-2 bg-slate-50 p-3 rounded-xl border border-slate-200 max-h-52 overflow-y-auto">
            ${branches.map(b => {
              const hasKey = Object.prototype.hasOwnProperty.call(ps, b.id);
              const defVal = art ? (hasKey ? Number(ps[b.id]) : (art.creadoEnPos ? 0 : Number(art.precioBase || 0))) : 0;
              return `<div><label class="block text-[11px] font-semibold text-slate-600 mb-1 truncate">${this.esc(b.nombre)}</label><input data-suc="${this.esc(b.id)}" type="number" step="0.01" min="0" value="${defVal}" class="suc-p-inp w-full px-2.5 py-1.5 rounded-lg border border-slate-300 bg-white font-semibold tabular-nums" /></div>`;
            }).join('')}
          </div>
          <p class="text-[11px] text-slate-500">Las sucursales dejadas en <b>0</b> no podrán vender el artículo hasta cargar su precio.</p>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Guardar artículo</button>
        </form>`);

      const rubSel = document.getElementById('adm-art-rubro');
      const ciInp = document.getElementById('adm-art-ci');
      const tipoCodSel = document.getElementById('adm-art-tipo-cod');
      const barrasInp = document.getElementById('adm-art-barras');
      const barrasHint = document.getElementById('adm-art-barras-hint');
      const uniSel = document.getElementById('adm-art-unidad');
      const ivaSel = document.getElementById('adm-art-iva');
      const secNote = document.getElementById('adm-art-sector-change-note');
      let lastSigData = null;

      const applyTipoCod = () => {
        if (tipoCodSel.value === 'BALANZA') {
          if (!art && lastSigData && lastSigData.codigoBalanza) barrasInp.value = lastSigData.codigoBalanza;
          barrasInp.readOnly = !art;
          barrasInp.classList.toggle('bg-slate-100', !art);
          barrasHint.textContent = lastSigData ? `PLU balanza consecutivo · Rango ${lastSigData.rangoBalanza}` : 'Código numérico de balanza.';
        } else {
          if (!art && lastSigData && barrasInp.value === lastSigData.codigoBalanza) barrasInp.value = '';
          barrasInp.readOnly = false;
          barrasInp.classList.remove('bg-slate-100');
          barrasHint.textContent = 'Escribí o escaneá el código del envase.';
        }
      };

      const refreshCode = async (autoSelectTipo) => {
        try {
          const r = await this.api('/api/articulos/siguiente-codigo', { rubro: rubSel.value });
          if (r) {
            lastSigData = r;
            if (!art) {
              if (r.codigoInterno) ciInp.value = r.codigoInterno;
              if (autoSelectTipo) {
                tipoCodSel.value = r.defaultTipoCodigo || 'BALANZA';
                uniSel.value = r.defaultPesable ? 'KG' : 'UN';
                if (rubSel.value === 'CARNE' || rubSel.value === 'VERDURA' || rubSel.value === 'PANADERIA') ivaSel.value = '10.5';
                else ivaSel.value = '21';
              }
            } else {
              const changedSector = rubSel.value !== origRubro;
              if (changedSector && r.codigoInterno) {
                ciInp.value = r.codigoInterno;
                secNote.classList.remove('hidden');
                secNote.innerHTML = `Cambio de sector: el código interno pasará de <b>${this.esc(origCode)}</b> a <b>${this.esc(r.codigoInterno)}</b>. El lugar <b>${this.esc(origCode)}</b> quedará disponible para el próximo artículo que se cree en el sector anterior.`;
              } else {
                ciInp.value = origCode;
                secNote.classList.add('hidden');
              }
            }
            applyTipoCod();
          }
        } catch (e) {}
      };
      tipoCodSel.onchange = applyTipoCod;
      rubSel.onchange = () => refreshCode(!art);
      refreshCode(!art);

      document.getElementById('adm-art-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const preciosSucursal = {};
        document.querySelectorAll('.suc-p-inp').forEach(inp => { preciosSucursal[inp.getAttribute('data-suc')] = Number(inp.value) || 0; });
        try {
          const res = await this.api('/api/articulos/guardar', {
            codigoInternoOriginal: origCode,
            codigoInterno: fd.get('codigoInterno'),
            tipoCodigo: tipoCodSel.value,
            codigoBarras: String(fd.get('codigoBarras') || '').trim(),
            nombre: String(fd.get('nombre') || '').toUpperCase(),
            rubro: fd.get('rubro'),
            iva: parseFloat(fd.get('iva')) || 21,
            esPesable: fd.get('unidadVenta') === 'KG',
            precioBase: Number(fd.get('precioBase')) || 0,
            preciosSucursal,
            usuario: this.getAdminActorName()
          });
          this.closeModal();
          await this.reload();
          this.render();
          this.toast(res && res.codigoReasignado ? `Sector actualizado: ${res.codigoAnterior} → ${res.articulo.codigoInterno}` : 'Artículo guardado');
        } catch (err) {
          this.toast(err.message || 'No se pudo guardar el artículo', false);
        }
      };
    },

    openBulkPriceModal() {
      const branches = this.getRetailBranches();
      this.openModal('Ajuste masivo de precios', `
        <form id="bulk-p-form" class="space-y-3 text-xs">
          <div class="grid grid-cols-2 gap-2.5">
            <select name="sucursalId" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold"><option value="TODAS">Todas las sucursales</option>${branches.map(b => `<option value="${this.esc(b.id)}">${this.esc(b.nombre)}</option>`).join('')}</select>
            <select name="rubro" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold"><option value="TODOS">Todos los sectores</option><option value="CARNE">Carne</option><option value="FIAMBRE">Fiambre</option><option value="VERDURA">Verduras</option><option value="PANADERIA">Panadería</option><option value="ALMACEN">Almacén</option></select>
          </div>
          <div class="grid grid-cols-2 gap-2.5">
            <input name="porcentaje" type="number" step="0.5" value="5" placeholder="Variación %" class="px-3 py-2 rounded-lg border border-slate-300 font-bold text-base tabular-nums" />
            <select name="copiarDesdeSucursal" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold"><option value="">Sobre lista actual</option>${branches.map(b => `<option value="${this.esc(b.id)}">Copiar de ${this.esc(b.nombre)}</option>`).join('')}</select>
          </div>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Aplicar ajuste</button>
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
    // 4. CAJEROS, AUDITORÍA Y CONFIGURACIÓN FISCAL (ARCA)
    // =========================================================================
    renderSeguridad(box) {
      const branches = this.getRetailBranches();
      const users = this.db.usuarios || [];
      const arca = this.db.arcaConfig || {};
      const pvMap = arca.puntosVentaPorSucursal || {};
      const logs = this.db.auditoria || [];

      box.innerHTML = `
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="inline-flex rounded-lg border border-slate-200 bg-white p-0.5 shadow-sm text-xs font-semibold gap-0.5">
            <button onclick="CajasApp.secTab='auditoria'; CajasApp.render();" class="px-3.5 py-1.5 rounded-md cursor-pointer ${this.secTab === 'auditoria' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Auditoría (${logs.length})</button>
            <button onclick="CajasApp.secTab='usuarios'; CajasApp.render();" class="px-3.5 py-1.5 rounded-md cursor-pointer ${this.secTab === 'usuarios' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Cajeros y Encargados (${users.length})</button>
            <button onclick="CajasApp.secTab='arca'; CajasApp.render();" class="px-3.5 py-1.5 rounded-md cursor-pointer ${this.secTab === 'arca' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:text-slate-900'}">Configuración Fiscal (ARCA)</button>
          </div>
          ${this.secTab === 'usuarios' ? `<button data-edit-only="true" onclick="CajasApp.openUserModal(null)" class="px-4 py-1.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold cursor-pointer">+ Nuevo Cajero / Encargado</button>` : ''}
        </div>

        ${this.secTab === 'auditoria' ? `
          <div class="bg-white border border-slate-200 rounded-xl shadow-sm overflow-x-auto">
            <table class="w-full text-xs sm:text-sm min-w-[740px]">
              <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 text-[11px] uppercase">
                <tr><th class="text-left px-4 py-2.5 font-semibold">Fecha y Hora</th><th class="text-left px-3 py-2.5 font-semibold">Operador</th><th class="text-left px-3 py-2.5 font-semibold">Evento</th><th class="text-left px-4 py-2.5 font-semibold">Detalle</th></tr>
              </thead>
              <tbody class="divide-y divide-slate-100">
                ${logs.map(l => {
                  const warn = this.isWarningAudit(l.accion);
                  return `<tr class="${warn ? 'bg-rose-50/40' : 'hover:bg-slate-50'}"><td class="px-4 py-2.5 text-slate-500 whitespace-nowrap tabular-nums">${this.esc(l.fechaHora)}</td><td class="px-3 py-2.5 font-semibold text-slate-800">${this.esc(l.usuario)}</td><td class="px-3 py-2.5"><span class="px-2 py-0.5 rounded-full text-[10px] font-semibold ${warn ? 'bg-rose-100 text-rose-800 border border-rose-200' : 'bg-slate-100 text-slate-700'}">${this.esc(l.accion)}</span></td><td class="px-4 py-2.5 text-slate-600">${this.esc(l.detalle)}</td></tr>`;
                }).join('') || `<tr><td colspan="4" class="p-8 text-center text-slate-400">Sin eventos registrados</td></tr>`}
              </tbody>
            </table>
          </div>
        ` : this.secTab === 'usuarios' ? `
          <div class="grid grid-cols-1 md:grid-cols-2 gap-4">
            ${users.map(u => {
              const isSup = u.rol === 'ADMIN' || u.rol === 'SUPERVISOR';
              const linkedEmp = u.empleadoId ? (this.db.empleados || []).find(e => e.id === u.empleadoId) : null;
              return `
                <div class="bg-white border border-slate-200 rounded-xl p-4 shadow-sm flex flex-col gap-3">
                  <div class="flex items-start justify-between">
                    <div>
                      <div class="flex flex-wrap items-center gap-1.5">
                        <span class="px-2 py-0.5 rounded-full text-[10px] font-semibold uppercase ${isSup ? 'bg-blue-50 text-blue-700 border border-blue-200' : 'bg-slate-100 text-slate-700'}">${this.esc(u.rol)}</span>
                        ${linkedEmp ? `<span class="px-2 py-0.5 rounded-full text-[10px] font-semibold bg-emerald-50 text-emerald-700 border border-emerald-200">RRHH: ${this.esc(linkedEmp.apellido)}, ${this.esc(linkedEmp.nombre)}</span>` : `<span class="px-2 py-0.5 rounded-full text-[10px] font-medium bg-slate-50 text-slate-500 border border-slate-200">Sin vincular a RRHH</span>`}
                      </div>
                      <div class="text-sm font-bold text-slate-900 mt-1">${this.esc(u.nombre)}</div>
                      <div class="text-xs text-slate-500">Usuario: <b class="text-slate-800">${this.esc(u.username)}</b> · Cambia precios: <b>${u.cambiarPreciosSucursal ? 'Sí' : 'No'}</b></div>
                    </div>
                    <button data-edit-only="true" onclick="CajasApp.openUserModal('${this.esc(u.id)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 text-xs font-semibold cursor-pointer">Editar</button>
                  </div>
                </div>`;
            }).join('')}
          </div>
        ` : `
          <div class="space-y-4">
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div>
                <h3 class="text-sm font-bold text-slate-900">Razones Sociales Fiscales (ARCA)</h3>
                <p class="text-xs text-slate-500">Asigná una o varias sucursales a cada razón social. Una misma sucursal no puede pertenecer a dos razones sociales.</p>
              </div>
              <button data-edit-only="true" onclick="CajasApp.openRazonSocialModal(null)" class="px-4 py-2 rounded-lg bg-blue-600 hover:bg-blue-700 text-white text-xs font-semibold cursor-pointer">+ Nueva Razón Social</button>
            </div>

            ${(() => {
              const razones = Array.isArray(arca.razonesSociales) ? arca.razonesSociales : [];
              const assignedElsewhere = {};
              razones.forEach(rs => {
                (rs.sucursalesAsignadas || []).forEach(sid => {
                  assignedElsewhere[sid] = rs.razonSocial;
                });
              });
              const unassigned = branches.filter(b => !assignedElsewhere[b.id]);

              return `
                ${razones.length === 0 ? `
                  <div class="bg-slate-50 border border-dashed border-slate-300 rounded-xl p-8 text-center space-y-2 text-xs">
                    <div class="font-bold text-slate-800 text-sm">Todavía no cargaste razones sociales fiscales</div>
                    <p class="text-slate-500 max-w-md mx-auto">Mientras no exista una razón social configurada y asignada a cada sucursal, los puntos de venta solo pueden emitir Presupuestos.</p>
                    <button data-edit-only="true" onclick="CajasApp.openRazonSocialModal(null)" class="mt-2 px-4 py-2 rounded-lg bg-slate-900 hover:bg-slate-800 text-white font-semibold cursor-pointer">Crear primera Razón Social</button>
                  </div>
                ` : `
                  <div class="grid grid-cols-1 lg:grid-cols-2 gap-4">
                    ${razones.map(rs => {
                      const asig = rs.sucursalesAsignadas || [];
                      const pvsRs = rs.puntosVentaPorSucursal || {};
                      const parsePvs = (v) => {
                        if (Array.isArray(v)) return v.map(x => parseInt(x, 10)).filter(n => n > 0);
                        return String(v || '').split(/[,;\s\/|]+/).map(x => parseInt(x, 10)).filter(n => n > 0);
                      };
                      const cuitClean = String(rs.cuit || '').replace(/-/g, '').trim();
                      const completa = !!rs.habilitadoFiscal && (rs.modo === 'HOMOLOGACION' || rs.modo === 'PRODUCCION') && cuitClean.length === 11 && !!(rs.certificadoRuta || rs.certificadoCargado) && !!rs.clavePrivadaCargada && asig.length > 0 && asig.every(sid => parsePvs(pvsRs[sid]).length > 0);
                      return `
                        <div class="bg-white border border-slate-200 rounded-xl shadow-sm p-4 space-y-3 text-xs">
                          <div class="flex items-start justify-between gap-2">
                            <div class="min-w-0">
                              <div class="flex items-center gap-2 flex-wrap">
                                <span class="font-bold text-sm text-slate-900">${this.esc(rs.razonSocial)}</span>
                                <span class="px-2 py-0.5 rounded-full text-[10px] font-semibold ${completa ? 'bg-emerald-50 text-emerald-700 border border-emerald-200' : 'bg-amber-50 text-amber-800 border border-amber-200'}">${completa ? ('Habilitada · ' + this.esc(rs.modo)) : 'Incompleta / Bloqueada'}</span>
                                ${rs.arcaVerificadoFecha ? `<span class="px-2 py-0.5 rounded-full text-[10px] font-semibold ${rs.arcaVerificadoOk ? 'bg-blue-50 text-blue-700 border border-blue-200' : 'bg-rose-50 text-rose-700 border border-rose-200'}" title="${this.esc(rs.arcaVerificadoMensaje || '')}">${rs.arcaVerificadoOk ? 'ARCA Verificada ✓' : 'ARCA con error'} (${this.esc(rs.arcaVerificadoFecha)})</span>` : ''}
                              </div>
                              <div class="text-slate-500 mt-0.5 tabular-nums">CUIT: <b class="text-slate-800">${this.esc(rs.cuit || 'Sin cargar')}</b> · ${this.esc(rs.condicionIva || 'IVA Resp. Inscripto')}${rs.inicioActividades ? ` · Inicio Act.: <b class="text-slate-800">${this.esc(rs.inicioActividades)}</b>` : ''}</div>
                              ${rs.domicilioFiscal ? `<div class="text-slate-500 text-[11px]">${this.esc(rs.domicilioFiscal)}</div>` : ''}
                            </div>
                            <div class="flex flex-wrap gap-1.5 shrink-0">
                              <button onclick="CajasApp.testArcaConnection('${this.esc(rs.id)}')" class="px-2.5 py-1 rounded-lg border border-blue-200 bg-blue-50 hover:bg-blue-100 text-blue-700 font-semibold cursor-pointer">Probar ARCA</button>
                              <button data-edit-only="true" onclick="CajasApp.openRazonSocialModal('${this.esc(rs.id)}')" class="px-2.5 py-1 rounded-lg border border-slate-200 bg-white hover:bg-slate-100 font-semibold cursor-pointer">Editar</button>
                              <button data-edit-only="true" onclick="CajasApp.deleteRazonSocial('${this.esc(rs.id)}')" class="px-2.5 py-1 rounded-lg border border-rose-200 bg-rose-50 hover:bg-rose-100 text-rose-700 font-semibold cursor-pointer">Eliminar</button>
                            </div>
                          </div>

                          <div class="grid grid-cols-2 gap-2 text-[11px] bg-slate-50 rounded-lg p-2.5 border border-slate-100">
                            <div>Certificado: <b class="${rs.certificadoCargado ? 'text-emerald-700' : 'text-rose-700'}">${rs.certificadoCargado ? ('Cargado' + (rs.certificadoVencimiento ? ' (vto ' + this.esc(rs.certificadoVencimiento) + ')' : '')) : 'Pendiente'}</b></div>
                            <div>Clave privada: <b class="${rs.clavePrivadaCargada ? 'text-emerald-700' : 'text-rose-700'}">${rs.clavePrivadaCargada ? 'Cargada (nube + local)' : 'Pendiente'}</b></div>
                            <div>IIBB: <b>${this.esc(rs.ingresosBrutos || '—')}</b></div>
                            <div>Inicio Actividades: <b>${this.esc(rs.inicioActividades || 'Sin cargar')}</b></div>
                          </div>

                          <div>
                            <div class="text-[10.5px] font-bold uppercase text-slate-500 mb-1.5">Sucursales y Puntos de Venta asignados (${asig.length})</div>
                            ${asig.length === 0 ? `<div class="text-slate-400 italic">Sin sucursales asignadas</div>` : `
                              <div class="flex flex-wrap gap-1.5">
                                ${asig.map(sid => {
                                  const b = branches.find(x => x.id === sid);
                                  const bName = b ? b.nombre : sid;
                                  const pvNums = parsePvs(pvsRs[sid]);
                                  const pvTxt = pvNums.length > 0 ? pvNums.map(n => String(n).padStart(4, '0')).join(', ') : 'S/A';
                                  return `<span class="px-2 py-1 rounded-lg bg-slate-100 border border-slate-200 text-slate-800 font-semibold">${this.esc(bName)} · <span class="tabular-nums text-blue-700">PV ${pvTxt}</span></span>`;
                                }).join('')}
                              </div>`}
                          </div>
                        </div>`;
                    }).join('')}
                  </div>
                `}

                ${unassigned.length > 0 ? `
                  <div class="bg-amber-50 border border-amber-200 rounded-xl p-3.5 text-xs text-amber-900">
                    <div class="font-bold">Sucursales sin razón social asignada (${unassigned.length}):</div>
                    <div class="mt-1 flex flex-wrap gap-1.5">
                      ${unassigned.map(b => `<span class="px-2 py-0.5 rounded bg-white border border-amber-200 font-semibold">${this.esc(b.nombre)}</span>`).join('')}
                    </div>
                  </div>
                ` : ''}
              `;
            })()}
          </div>
        `}`;

      if (this.secTab === 'usuarios') {
        document.querySelectorAll('.barcode-svg').forEach(svg => {
          const code = svg.getAttribute('data-code') || '';
          if (window.JsBarcode) {
            try { JsBarcode(svg, code, { format: 'CODE128', width: 1.6, height: 38, displayValue: true, fontSize: 11, margin: 4 }); return; } catch (e) {}
          }
          svg.outerHTML = this.renderOfflineBarcodeSvg(code, 36, true);
        });
      }
    },

    async testArcaConnection(rsId) {
      this.openModal('Verificación de Conexión Real con ARCA', `
        <div class="py-8 text-center space-y-2 text-xs text-slate-600">
          <div class="font-bold text-slate-900 text-sm">Consultando servidores oficiales de ARCA (WSAA + WSFEv1)...</div>
          <div>Verificando conectividad, certificado digital, Ticket de Acceso y puntos de venta habilitados.</div>
        </div>`, 'max-w-lg');
      try {
        const httpRes = await fetch('/api/arca/probar-conexion', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ razonSocialId: rsId, usuario: this.getAdminActorName() })
        });
        const res = await httpRes.json();
        if (res && res.error && (!res.steps || !res.steps.length)) throw new Error(res.error);
        const steps = Array.isArray(res.steps) ? res.steps : [];
        this.openModal('Resultado de Conexión Real con ARCA', `
          <div class="space-y-3 text-xs">
            <div class="p-3 rounded-xl border ${res.ok ? 'bg-emerald-50 border-emerald-200 text-emerald-900' : 'bg-rose-50 border-rose-200 text-rose-900'}">
              <div class="font-bold text-sm">${res.ok ? 'Conectado y verificado con ARCA ✓' : 'No se pudo completar la conexión con ARCA'}</div>
              <div class="mt-0.5">${this.esc(res.message || '')}</div>
              <div class="text-[10.5px] opacity-80 mt-1">Entorno: <b>${this.esc(res.modo || '')}</b> · CUIT: <b>${this.esc(res.cuit || '—')}</b> · Verificado: ${this.esc(res.checkedAt || '')}</div>
            </div>
            <div class="space-y-2">
              ${steps.map(st => `
                <div class="p-2.5 rounded-lg border ${st.ok ? 'bg-white border-slate-200' : 'bg-rose-50/40 border-rose-200'}">
                  <div class="flex items-center justify-between gap-2">
                    <span class="font-bold text-slate-800">${this.esc(st.paso)}</span>
                    <span class="px-2 py-0.5 rounded-full text-[10px] font-bold ${st.ok ? 'bg-emerald-100 text-emerald-800' : 'bg-rose-100 text-rose-800'}">${st.ok ? 'OK' : 'ERROR'}</span>
                  </div>
                  <div class="text-slate-600 mt-1 break-words">${this.esc(st.detalle || '')}</div>
                </div>`).join('')}
            </div>
            <button onclick="CajasApp.closeModal()" class="w-full py-2 rounded-lg bg-slate-900 hover:bg-slate-800 text-white font-semibold cursor-pointer">Cerrar</button>
          </div>`, 'max-w-lg');
        await this.reload();
        this.render();
      } catch (err) {
        this.openModal('Error al probar conexión ARCA', `
          <div class="space-y-3 text-xs">
            <div class="p-3 rounded-xl bg-rose-50 border border-rose-200 text-rose-900 font-semibold">${this.esc(err.message || 'Error consultando ARCA')}</div>
            <button onclick="CajasApp.closeModal()" class="w-full py-2 rounded-lg bg-slate-900 text-white font-semibold cursor-pointer">Cerrar</button>
          </div>`, 'max-w-md');
      }
    },

    openRazonSocialModal(rsId = null) {
      const arca = this.db.arcaConfig || {};
      const razones = Array.isArray(arca.razonesSociales) ? arca.razonesSociales : [];
      const rs = rsId ? razones.find(x => x.id === rsId) : null;
      const branches = this.getRetailBranches();
      const myAsig = new Set(rs && Array.isArray(rs.sucursalesAsignadas) ? rs.sucursalesAsignadas : []);
      const myPvs = (rs && rs.puntosVentaPorSucursal) || {};
      const fmtPvInput = (v) => {
        if (Array.isArray(v)) return v.filter(n => Number(n) > 0).join(', ');
        const n = parseInt(v, 10);
        return n > 0 ? String(n) : (typeof v === 'string' ? v : '');
      };

      // Mapa de sucursales ya tomadas por OTRA razón social
      const otherOwners = {};
      razones.forEach(o => {
        if (rs && o.id === rs.id) return;
        (o.sucursalesAsignadas || []).forEach(sid => {
          otherOwners[sid] = o.razonSocial;
        });
      });

      this.openModal(rs ? `Editar Razón Social — ${rs.razonSocial}` : 'Nueva Razón Social Fiscal', `
        <form id="rs-form" class="space-y-3.5 text-xs">
          <label class="flex items-center gap-2.5 p-2.5 rounded-lg bg-slate-50 border border-slate-200 font-semibold text-slate-800 cursor-pointer">
            <input type="checkbox" name="habilitadoFiscal" ${(rs && rs.habilitadoFiscal) ? 'checked' : ''} />
            <span>Habilitar facturación fiscal ARCA para las sucursales de esta razón social</span>
          </label>

          <div class="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Razón Social *</label>
              <input name="razonSocial" required value="${this.esc(rs ? rs.razonSocial : '')}" placeholder="Ej: Carnes Mignani S.R.L." class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
            </div>
            <div>
              <label class="block font-semibold text-slate-600 mb-1">CUIT (11 dígitos) *</label>
              <input name="cuit" value="${this.esc(rs ? rs.cuit : '')}" placeholder="30-12345678-9" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold tabular-nums" />
            </div>
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Entorno ARCA</label>
              <select name="modo" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                <option value="NO_CONFIGURADO" ${(!rs || !rs.modo || rs.modo === 'NO_CONFIGURADO') ? 'selected' : ''}>Sin configurar</option>
                <option value="HOMOLOGACION" ${(rs && rs.modo === 'HOMOLOGACION') ? 'selected' : ''}>Homologación (Pruebas ARCA)</option>
                <option value="PRODUCCION" ${(rs && rs.modo === 'PRODUCCION') ? 'selected' : ''}>Producción (Legal)</option>
              </select>
            </div>
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Condición IVA</label>
              <select name="condicionIva" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
                <option ${(!rs || rs.condicionIva === 'IVA Responsable Inscripto') ? 'selected' : ''}>IVA Responsable Inscripto</option>
                <option ${(rs && rs.condicionIva === 'Responsable Monotributo') ? 'selected' : ''}>Responsable Monotributo</option>
              </select>
            </div>
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Fecha Inicio de Actividades *</label>
              <input name="inicioActividades" value="${this.esc(rs ? rs.inicioActividades : '')}" placeholder="Ej: 01/03/2018" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold tabular-nums" />
            </div>
            <div>
              <label class="block font-semibold text-slate-600 mb-1">Ingresos Brutos</label>
              <input name="ingresosBrutos" value="${this.esc(rs ? rs.ingresosBrutos : '')}" placeholder="N° IIBB" class="w-full px-3 py-2 rounded-lg border border-slate-300" />
            </div>
            <div class="sm:col-span-2">
              <label class="block font-semibold text-slate-600 mb-1">Domicilio Fiscal</label>
              <input name="domicilioFiscal" value="${this.esc(rs ? rs.domicilioFiscal : '')}" placeholder="Dirección fiscal completa" class="w-full px-3 py-2 rounded-lg border border-slate-300" />
            </div>
          </div>

          <div class="p-3 rounded-xl bg-slate-50 border border-slate-200 space-y-2.5">
            <div class="flex items-center justify-between gap-2">
              <div class="font-bold text-slate-800">Certificado Digital ARCA (se guarda cifrado en la nube y en caché local de cada caja)</div>
              ${rs && rs.certificadoCargado ? `<span class="px-2 py-0.5 rounded-full text-[10px] font-bold bg-emerald-100 text-emerald-800">Cargado${rs.certificadoVencimiento ? ' · vto ' + this.esc(rs.certificadoVencimiento) : ''}</span>` : ''}
            </div>
            <div class="grid grid-cols-1 sm:grid-cols-2 gap-2.5">
              <div>
                <label class="block font-semibold text-slate-600 mb-1">Opción A: Certificado (.crt / .pem)</label>
                <input id="rs-file-crt" type="file" accept=".crt,.pem,.cer" class="w-full text-[11px] bg-white px-2 py-1.5 rounded-lg border border-slate-300" />
              </div>
              <div>
                <label class="block font-semibold text-slate-600 mb-1">Clave Privada (.key / .pem)</label>
                <input id="rs-file-key" type="file" accept=".key,.pem" class="w-full text-[11px] bg-white px-2 py-1.5 rounded-lg border border-slate-300" />
              </div>
              <div>
                <label class="block font-semibold text-slate-600 mb-1">Opción B: Archivo único (.pfx / .p12)</label>
                <input id="rs-file-pfx" type="file" accept=".pfx,.p12" class="w-full text-[11px] bg-white px-2 py-1.5 rounded-lg border border-slate-300" />
              </div>
              <div>
                <label class="block font-semibold text-slate-600 mb-1">Contraseña del .pfx (si tiene)</label>
                <input id="rs-pfx-pass" name="pfxPassword" type="password" placeholder="Opcional" class="w-full px-3 py-1.5 rounded-lg border border-slate-300 bg-white" />
              </div>
            </div>
            <div id="rs-cert-status" class="text-[11px] text-slate-500">
              ${rs && rs.certificadoRuta ? `Actual: <b>${this.esc(rs.certificadoRuta)}</b>${rs.clavePrivadaRuta ? ' + <b>' + this.esc(rs.clavePrivadaRuta) + '</b>' : ''}. Subí nuevos archivos solo si querés reemplazarlo.` : 'Cargá el .crt + .key emitidos por ARCA (o un .pfx) y se sincronizarán cifrados a todas las cajas.'}
            </div>
          </div>

          <div class="pt-1 space-y-2">
            <div>
              <div class="font-bold text-slate-800">Sucursales asignadas y Puntos de Venta ARCA</div>
              <div class="text-[11px] text-slate-500">Si una sucursal tiene más de un punto de venta (ej: varias cajas), escribí los números separados por coma (ej: <b>1, 2, 3</b>).</div>
            </div>
            <div class="border border-slate-200 rounded-xl overflow-hidden max-h-52 overflow-y-auto">
              <table class="w-full text-xs">
                <thead class="bg-slate-50 border-b border-slate-200 text-slate-500 uppercase text-[10px]">
                  <tr><th class="text-left px-3 py-2">Sucursal</th><th class="text-right px-3 py-2 w-44">N° Punto(s) de Venta</th></tr>
                </thead>
                <tbody class="divide-y divide-slate-100">
                  ${branches.map(b => {
                    const owner = otherOwners[b.id];
                    const checked = myAsig.has(b.id);
                    const pvValStr = fmtPvInput(myPvs[b.id]);
                    return `
                      <tr class="${owner ? 'bg-slate-50 opacity-60' : ''}">
                        <td class="px-3 py-2">
                          <label class="flex items-center gap-2 ${owner ? 'cursor-not-allowed' : 'cursor-pointer'}">
                            <input type="checkbox" class="rs-suc-chk" value="${this.esc(b.id)}" ${checked ? 'checked' : ''} ${owner ? 'disabled' : ''} />
                            <span class="font-semibold text-slate-800">${this.esc(b.nombre)}</span>
                            ${owner ? `<span class="text-[10px] font-semibold text-amber-800 bg-amber-100 px-1.5 py-0.5 rounded">Asignada a: ${this.esc(owner)}</span>` : ''}
                          </label>
                        </td>
                        <td class="px-3 py-1.5 text-right">
                          <input type="text" data-rs-pv="${this.esc(b.id)}" value="${this.esc(pvValStr)}" ${owner ? 'disabled' : ''} placeholder="Ej: 1, 2" class="rs-pv-inp w-36 px-2.5 py-1 text-right rounded border border-slate-300 font-semibold tabular-nums" />
                        </td>
                      </tr>`;
                  }).join('')}
                </tbody>
              </table>
            </div>
          </div>

          <div class="flex gap-2">
            <button type="submit" class="flex-1 py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Guardar Razón Social</button>
            ${rs ? `<button type="button" onclick="CajasApp.testArcaConnection('${this.esc(rs.id)}')" class="px-4 py-2.5 rounded-lg border border-blue-200 bg-blue-50 hover:bg-blue-100 text-blue-700 font-semibold cursor-pointer">Probar Conexión ARCA</button>` : ''}
          </div>
        </form>`, 'max-w-2xl');

      const readFileAsText = (f) => new Promise((res, rej) => { const r = new FileReader(); r.onload = () => res(String(r.result || '')); r.onerror = rej; r.readAsText(f); });
      const readFileAsBase64 = (f) => new Promise((res, rej) => {
        const r = new FileReader();
        r.onload = () => {
          const bytes = new Uint8Array(r.result);
          let bin = '';
          for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
          res(btoa(bin));
        };
        r.onerror = rej;
        r.readAsArrayBuffer(f);
      });

      document.getElementById('rs-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        const sucursalesAsignadas = [];
        const puntosVentaPorSucursal = {};
        document.querySelectorAll('.rs-suc-chk').forEach(chk => {
          if (chk.checked && !chk.disabled) {
            const sid = chk.value;
            sucursalesAsignadas.push(sid);
            const pvInp = document.querySelector(`.rs-pv-inp[data-rs-pv="${sid}"]`);
            const rawPv = pvInp ? String(pvInp.value || '').trim() : '';
            const pvArr = rawPv.split(/[,;\s\/|]+/).map(x => parseInt(x, 10)).filter(n => n > 0);
            puntosVentaPorSucursal[sid] = pvArr.length > 1 ? pvArr : (pvArr[0] || 0);
          }
        });

        const payload = {
          id: rs ? rs.id : '',
          habilitadoFiscal: fd.get('habilitadoFiscal') === 'on',
          razonSocial: fd.get('razonSocial'),
          cuit: fd.get('cuit'),
          modo: fd.get('modo'),
          condicionIva: fd.get('condicionIva'),
          inicioActividades: String(fd.get('inicioActividades') || '').trim(),
          ingresosBrutos: fd.get('ingresosBrutos'),
          domicilioFiscal: fd.get('domicilioFiscal'),
          sucursalesAsignadas,
          puntosVentaPorSucursal
        };

        const crtFile = document.getElementById('rs-file-crt')?.files?.[0];
        const keyFile = document.getElementById('rs-file-key')?.files?.[0];
        const pfxFile = document.getElementById('rs-file-pfx')?.files?.[0];
        try {
          if (pfxFile) {
            payload.pfxFileName = pfxFile.name;
            payload.pfxBase64Content = await readFileAsBase64(pfxFile);
            payload.pfxPassword = String(fd.get('pfxPassword') || '');
          } else if (crtFile || keyFile) {
            if (!crtFile || !keyFile) throw new Error('Subí ambos archivos: certificado (.crt) y clave privada (.key).');
            payload.certFileName = crtFile.name;
            payload.keyFileName = keyFile.name;
            payload.certPemContent = await readFileAsText(crtFile);
            payload.keyPemContent = await readFileAsText(keyFile);
          }

          await this.api('/api/arca/razon-social/guardar', payload);
          this.closeModal();
          await this.reload();
          this.render();
          this.toast('Razón social fiscal guardada correctamente');
        } catch (err) {
          this.toast(err.message || 'No se pudo guardar', false);
        }
      };
    },

    async deleteRazonSocial(rsId) {
      if (!(await window.SuiteDialog.confirm('¿Eliminar esta razón social fiscal? Sus sucursales quedarán sin asignar (bloqueadas para facturar).', { title: 'Eliminar razón social', type: 'danger' }))) return;
      await this.api('/api/arca/razon-social/eliminar', { id: rsId });
      await this.reload();
      this.render();
      this.toast('Razón social eliminada');
    },

    openUserModal(id = null) {
      const u = id ? (this.db.usuarios || []).find(x => x.id === id) : null;
      const emps = (this.db.empleados || []).filter(e => e.activo !== false);
      this.openModal(u ? 'Editar operador de caja' : 'Nuevo cajero / encargado', `
        <form id="usr-form" class="space-y-3 text-xs">
          <div>
            <label class="block text-[11px] font-semibold text-slate-600 mb-1">Empleado vinculado (Personal y RRHH)</label>
            <select id="usr-emp-sel" name="empleadoId" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              <option value="">— Sin vincular —</option>
              ${emps.map(e => `<option value="${this.esc(e.id)}" data-nom="${this.esc((e.nombre + ' ' + e.apellido).trim())}" data-user="${this.esc(normText(e.nombre).split(/\s+/)[0] || '')}" ${(u && u.empleadoId === e.id) ? 'selected' : ''}>${this.esc(e.apellido)}, ${this.esc(e.nombre)}${e.sector ? ' · ' + this.esc(e.sector) : ''}</option>`).join('')}
            </select>
            <div class="text-[10.5px] text-slate-500 mt-0.5">Permite imputar faltantes de caja directamente a la cuenta del empleado.</div>
          </div>
          <input id="usr-nom-inp" name="nombre" required value="${this.esc(u ? u.nombre : '')}" placeholder="Nombre completo *" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
          <div class="grid grid-cols-2 gap-2">
            <input id="usr-user-inp" name="username" required value="${this.esc(u ? u.username : '')}" placeholder="Usuario *" class="px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
            <select name="rol" class="px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold"><option value="CAJERO" ${(u && u.rol === 'CAJERO') ? 'selected' : ''}>Cajero</option><option value="SUPERVISOR" ${(u && u.rol === 'SUPERVISOR') ? 'selected' : ''}>Encargado / Supervisor</option><option value="ADMIN" ${(u && u.rol === 'ADMIN') ? 'selected' : ''}>Administrador</option></select>
          </div>
          <input name="pin" type="password" placeholder="PIN ${u ? '(vacío = mantener)' : '(mín. 4 caracteres) *'}" class="w-full px-3 py-2 rounded-lg border border-slate-300 font-semibold" />
          <label class="flex items-center gap-2 font-semibold pt-1"><input type="checkbox" name="cambiarPreciosSucursal" ${(u && u.cambiarPreciosSucursal) ? 'checked' : ''} /> Puede cambiar precios en sucursal</label>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Guardar</button>
        </form>`, 'max-w-sm');

      const empSel = document.getElementById('usr-emp-sel');
      const nomInp = document.getElementById('usr-nom-inp');
      const userInp = document.getElementById('usr-user-inp');
      if (empSel && !u) {
        empSel.onchange = () => {
          const opt = empSel.options[empSel.selectedIndex];
          if (!opt || !opt.value) return;
          if (!nomInp.value.trim()) nomInp.value = String(opt.getAttribute('data-nom') || '').toUpperCase();
          if (!userInp.value.trim()) userInp.value = String(opt.getAttribute('data-user') || '');
        };
      }

      document.getElementById('usr-form').onsubmit = async (e) => {
        e.preventDefault();
        const fd = new FormData(e.target);
        try {
          await this.api('/api/usuarios/guardar', {
            id: u ? u.id : '',
            empleadoId: String(fd.get('empleadoId') || '').trim(),
            nombre: fd.get('nombre'),
            username: fd.get('username'),
            rol: fd.get('rol'),
            pin: fd.get('pin'),
            cambiarPreciosSucursal: fd.get('cambiarPreciosSucursal') === 'on'
          });
          this.closeModal();
          await this.reload();
          this.render();
          this.toast('Operador guardado correctamente');
        } catch (err) {
          this.toast(err.message || 'No se pudo guardar el operador', false);
        }
      };
    },

    openPrinterConfigModal() {
      const pc = this.pcSettings || {};
      const printers = this.printers || ['SIMULADOR_VIRTUAL'];
      const realPrinters = printers.filter(p => p !== 'SIMULADOR_VIRTUAL');

      this.openModal('Configurar impresoras', `
        <form id="adm-printer-form" class="space-y-3.5 text-xs">
          <div>
            <label class="block font-semibold text-slate-600 mb-1">1. Impresora térmica (tickets y carteles de oferta)</label>
            <select name="printerName" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              ${printers.map(p => `<option value="${this.esc(p)}" ${pc.printerName === p ? 'selected' : ''}>${p === 'SIMULADOR_VIRTUAL' ? 'Vista previa en pantalla' : this.esc(p)}</option>`).join('')}
            </select>
          </div>
          <div>
            <label class="block font-semibold text-slate-600 mb-1">2. Impresora A4 (planillas de cierre y arqueo)</label>
            <select name="printerA4Name" class="w-full px-3 py-2 rounded-lg border border-slate-300 bg-white font-semibold">
              <option value="VISTA_PREVIA_A4" ${(!pc.printerA4Name || pc.printerA4Name === 'VISTA_PREVIA_A4') ? 'selected' : ''}>Vista previa hoja A4 / PDF</option>
              ${realPrinters.map(p => `<option value="${this.esc(p)}" ${pc.printerA4Name === p ? 'selected' : ''}>${this.esc(p)}</option>`).join('')}
            </select>
          </div>
          <label class="flex items-center gap-2 font-semibold"><input type="checkbox" name="escPosCut" ${pc.escPosCut !== false ? 'checked' : ''} /> Corte automático de papel</label>
          <button type="submit" class="w-full py-2.5 rounded-lg bg-blue-600 hover:bg-blue-700 text-white font-semibold cursor-pointer">Guardar impresoras</button>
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
      this.toast('Los comprobantes se envían directamente a la impresora configurada.');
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
      return `<div><svg viewBox="0 0 ${bits.length * 1.5} ${height}" class="mx-auto max-w-full" style="height:${height}px">${rects}</svg>${showLabel ? `<div class="text-[11px] font-bold mt-1 tabular-nums">${this.esc(s)}</div>` : ''}</div>`;
    }
  };

  document.addEventListener('DOMContentLoaded', () => window.CajasApp.init());
})();
