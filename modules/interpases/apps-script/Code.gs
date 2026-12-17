/**
 * SISTEMA DE INTERPASES ENTRE SUCURSALES Y PRODUCCIÓN
 * Backend Google Apps Script conectado a Google Sheets y Google Drive.
 *
 * Planilla principal: "Registro de Interpases entre Sucursales"
 * Catálogo origen en Drive: "Buscador de Códigos y Productos.xlsx"
 */

var SPREADSHEET_ID_FALLBACK = '1W-M1X2SJA3WOySEd-xnLyWAudnXlhWE-MH-XAntd6S8';
var DEFAULT_EXCEL_CATALOGO_ID = '1OMf7VgNa0DEmevYQygYGXhfCLra2SRfU';

var SHEETS = {
  INTERPASES: 'INTERPASES',
  DETALLE_ENVIADO: 'DETALLE_ENVIADO',
  DETALLE_DEVUELTO: 'DETALLE_DEVUELTO',
  SUCURSALES: 'SUCURSALES',
  CAJEROS: 'CAJEROS',
  PRECIOS_SUCURSAL: 'PRECIOS_SUCURSAL',
  CATALOGO: 'CATALOGO_PRODUCTOS',
  CONFIG: 'CONFIGURACION'
};

function doGet(e) {
  if (e && e.parameter && e.parameter.action) {
    return handleApiRequest_(e.parameter.action, e.parameter);
  }
  return HtmlService.createTemplateFromFile('Index')
    .evaluate()
    .setTitle('Sistema de Interpases entre Sucursales')
    .setXFrameOptionsMode(HtmlService.XFrameOptionsMode.ALLOWALL)
    .addMetaTag('viewport', 'width=device-width, initial-scale=1');
}

/**
 * Endpoint JSON para la aplicación de escritorio Windows (.exe) en cada sucursal.
 */
function doPost(e) {
  try {
    var body = {};
    if (e && e.postData && e.postData.contents) {
      body = JSON.parse(e.postData.contents);
    }
    var action = body.action || '';
    var args = body.args || [];
    return handleApiRequest_(action, args);
  } catch (err) {
    return jsonResponse_({ ok: false, error: err && err.message ? err.message : String(err) });
  }
}

function handleApiRequest_(action, args) {
  try {
    var result;
    if (action === 'getPublicBootstrap') result = getPublicBootstrap();
    else if (action === 'loginSucursal') result = loginSucursal(args[0], args[1]);
    else if (action === 'refrescarDatos') result = refrescarDatos(args[0]);
    else if (action === 'checkNuevos') result = checkNuevosParaSucursal(args[0]);
    else if (action === 'crearInterpase') result = crearInterpase(args[0]);
    else if (action === 'confirmarRecepcion') result = confirmarRecepcion(args[0], args[1], args[2]);
    else if (action === 'completarProduccion') result = completarProduccion(args[0], args[1], args[2], args[3]);
    else if (action === 'anularInterpase') result = anularInterpase(args[0], args[1], args[2]);
    else if (action === 'actualizarProductoPesable') result = actualizarProductoPesable(args[0], args[1]);
    else if (action === 'guardarProducto') result = guardarProducto(args[0]);
    else if (action === 'actualizarPrecioProducto') result = actualizarPrecioProducto(args[0], args[1], args[2]);
    else if (action === 'aumentarPreciosRubro') result = aumentarPreciosRubro(args[0], args[1], args[2]);
    else if (action === 'copiarPreciosSucursal') result = copiarPreciosSucursal(args[0], args[1]);
    else if (action === 'guardarSucursal') result = guardarSucursal(args[0]);
    else if (action === 'guardarCajero') result = guardarCajero(args[0]);
    else if (action === 'actualizarCajeroInterpase') result = actualizarCajeroInterpase(args[0], args[1]);
    else if (action === 'guardarConfiguracion') result = guardarConfiguracion(args[0]);
    else if (action === 'sincronizarDesdeExcelDrive') result = sincronizarDesdeExcelDrive();
    else throw new Error('Acción desconocida: ' + action);
    return jsonResponse_(result);
  } catch (err) {
    return jsonResponse_({ ok: false, error: err && err.message ? err.message : String(err) });
  }
}

function jsonResponse_(obj) {
  return ContentService
    .createTextOutput(JSON.stringify(obj))
    .setMimeType(ContentService.MimeType.JSON);
}

/**
 * Consulta liviana para notificaciones en segundo plano de la app Windows (.exe).
 */
function checkNuevosParaSucursal(sucursalId) {
  var all = getInterpasesCompleto_();
  var entrantes = [];
  for (var i = 0; i < all.length; i++) {
    var x = all[i];
    if (x.destinoId === sucursalId && (x.estado === 'ENVIADO' || x.estado === 'EN_PRODUCCION')) {
      entrantes.push({
        id: x.id,
        tipo: x.tipo,
        origenNombre: x.origenNombre,
        destinoNombre: x.destinoNombre,
        estado: x.estado,
        totalEnviado: x.totalEnviado,
        cantItems: x.itemsEnviados.length,
        fechaCreacion: x.fechaCreacion
      });
    }
  }
  return { ok: true, entrantes: entrantes };
}

function getSS_() {
  var active = SpreadsheetApp.getActiveSpreadsheet();
  if (active) return active;
  return SpreadsheetApp.openById(SPREADSHEET_ID_FALLBACK);
}

function getSheet_(name) {
  var ss = getSS_();
  var sh = ss.getSheetByName(name);
  if (!sh) throw new Error('No se encontró la hoja: ' + name);
  return sh;
}

function formatNow_() {
  var tz = Session.getScriptTimeZone() || 'America/Argentina/Buenos_Aires';
  return Utilities.formatDate(new Date(), tz, 'yyyy-MM-dd HH:mm:ss');
}

function getConfigMap_() {
  var sh = getSheet_(SHEETS.CONFIG);
  var vals = sh.getDataRange().getValues();
  var cfg = {
    NOMBRE_EMPRESA: 'Mi Empresa',
    CUIT_EMPRESA: '',
    DIRECCION_EMPRESA: '',
    TELEFONO_EMPRESA: '',
    FORMATO_IMPRESION: '80MM',
    EXCEL_CATALOGO_ID: DEFAULT_EXCEL_CATALOGO_ID,
    FORMATO_NO_PESABLE: 'UU000',
    PROXIMO_NRO_SUCURSAL: '1',
    PROXIMO_NRO_PRODUCCION: '1'
  };
  for (var i = 1; i < vals.length; i++) {
    var k = String(vals[i][0] || '').trim();
    if (k) cfg[k] = String(vals[i][1] === undefined || vals[i][1] === null ? '' : vals[i][1]).trim();
  }
  return cfg;
}

function setConfigValue_(clave, valor) {
  var sh = getSheet_(SHEETS.CONFIG);
  var vals = sh.getDataRange().getValues();
  for (var i = 1; i < vals.length; i++) {
    if (String(vals[i][0] || '').trim() === clave) {
      sh.getRange(i + 1, 2).setValue(String(valor));
      return;
    }
  }
  sh.appendRow([clave, String(valor)]);
}

function getSucursalesRaw_() {
  var sh = getSheet_(SHEETS.SUCURSALES);
  var vals = sh.getDataRange().getValues();
  var list = [];
  for (var i = 1; i < vals.length; i++) {
    var r = vals[i];
    if (!r[0]) continue;
    list.push({
      id: String(r[0]).trim(),
      nombre: String(r[1] || '').trim(),
      esProduccion: String(r[2] || 'NO').toUpperCase() === 'SI',
      rol: String(r[3] || 'SUCURSAL').toUpperCase(),
      pin: String(r[4] === undefined || r[4] === null ? '' : r[4]).trim(),
      activa: String(r[5] || 'SI').toUpperCase() === 'SI',
      rowIndex: i + 1
    });
  }
  return list;
}

function getCajerosRaw_() {
  var ss = getSS_();
  var sh = ss.getSheetByName(SHEETS.CAJEROS);
  if (!sh) {
    sh = ss.insertSheet(SHEETS.CAJEROS);
    sh.getRange(1, 1, 4, 4).setValues([
      ['ID', 'NOMBRE', 'ACTIVO', 'SUCURSAL_ID'],
      ['CAJ-01', 'Cajero 1', 'SI', 'SUC-01'],
      ['CAJ-02', 'Cajero 2', 'SI', 'SUC-02'],
      ['CAJ-03', 'Encargado', 'SI', 'SUC-03']
    ]);
  }
  var vals = sh.getDataRange().getValues();
  var list = [];
  for (var i = 1; i < vals.length; i++) {
    if (!vals[i][0] && !vals[i][1]) continue;
    list.push({
      id: String(vals[i][0] || ('CAJ-' + padNum_(i, 2))).trim(),
      nombre: String(vals[i][1] || '').trim(),
      activo: String(vals[i][2] || 'SI').toUpperCase() === 'SI',
      sucursalId: String(vals[i][3] || '').trim(),
      rowIndex: i + 1
    });
  }
  return list;
}

function getPreciosSucursalMap_() {
  var ss = getSS_();
  var sh = ss.getSheetByName(SHEETS.PRECIOS_SUCURSAL);
  if (!sh) {
    sh = ss.insertSheet(SHEETS.PRECIOS_SUCURSAL);
    sh.getRange(1, 1, 1, 4).setValues([['SUCURSAL_ID', 'CODIGO_INTERNO', 'PRECIO', 'FECHA_ACTUALIZACION']]);
    return {};
  }
  var lastRow = sh.getLastRow();
  if (lastRow < 2) return {};
  var vals = sh.getRange(2, 1, lastRow - 1, 3).getValues();
  var map = {};
  for (var i = 0; i < vals.length; i++) {
    var sucId = String(vals[i][0] || '').trim();
    var cod = String(vals[i][1] || '').trim();
    var pr = Number(vals[i][2]) || 0;
    if (!sucId || !cod) continue;
    if (!map[sucId]) map[sucId] = {};
    map[sucId][cod] = pr;
  }
  return map;
}

function getCatalogoRaw_() {
  var sh = getSheet_(SHEETS.CATALOGO);
  var lastRow = sh.getLastRow();
  if (lastRow < 2) return [];
  var vals = sh.getRange(2, 1, lastRow - 1, 6).getValues();
  var list = [];
  for (var i = 0; i < vals.length; i++) {
    var r = vals[i];
    if (!r[0] && !r[1] && !r[2]) continue;
    list.push({
      codigoInterno: String(r[0] || '').trim(),
      codigoBarras: String(r[1] === undefined || r[1] === null ? '' : r[1]).trim(),
      nombre: String(r[2] || '').trim(),
      rubro: String(r[3] || 'ALMACEN').trim().toUpperCase(),
      esPesable: String(r[4] || 'NO').toUpperCase() === 'SI',
      precioUltimo: Number(r[5]) || 0
    });
  }
  return list;
}

function getInterpasesCompleto_() {
  var shH = getSheet_(SHEETS.INTERPASES);
  var shE = getSheet_(SHEETS.DETALLE_ENVIADO);
  var shD = getSheet_(SHEETS.DETALLE_DEVUELTO);

  var headersVals = shH.getLastRow() >= 2 ? shH.getRange(2, 1, shH.getLastRow() - 1, 20).getValues() : [];
  var envVals = shE.getLastRow() >= 2 ? shE.getRange(2, 1, shE.getLastRow() - 1, 13).getValues() : [];
  var devVals = shD.getLastRow() >= 2 ? shD.getRange(2, 1, shD.getLastRow() - 1, 12).getValues() : [];

  var envMap = {};
  for (var i = 0; i < envVals.length; i++) {
    var e = envVals[i];
    var idE = String(e[0] || '').trim();
    if (!idE) continue;
    if (!envMap[idE]) envMap[idE] = [];
    envMap[idE].push({
      codigoInterno: String(e[5] || ''),
      codigoBarras: String(e[6] || ''),
      nombre: String(e[7] || ''),
      rubro: String(e[8] || ''),
      unidad: String(e[9] || 'UN'),
      cantidad: Number(e[10]) || 0,
      precioUnitario: Number(e[11]) || 0,
      subtotal: Number(e[12]) || 0
    });
  }

  var devMap = {};
  for (var j = 0; j < devVals.length; j++) {
    var d = devVals[j];
    var idD = String(d[0] || '').trim();
    if (!idD) continue;
    if (!devMap[idD]) devMap[idD] = [];
    devMap[idD].push({
      codigoInterno: String(d[4] || ''),
      codigoBarras: String(d[5] || ''),
      nombre: String(d[6] || ''),
      rubro: String(d[7] || ''),
      unidad: String(d[8] || 'UN'),
      cantidad: Number(d[9]) || 0,
      precioUnitario: Number(d[10]) || 0,
      subtotal: Number(d[11]) || 0
    });
  }

  var result = [];
  for (var k = headersVals.length - 1; k >= 0; k--) {
    var h = headersVals[k];
    var id = String(h[0] || '').trim();
    if (!id) continue;
    result.push({
      id: id,
      fechaCreacion: formatDateCell_(h[1]),
      tipo: String(h[2] || 'SUCURSAL'),
      origenId: String(h[3] || ''),
      origenNombre: String(h[4] || ''),
      destinoId: String(h[5] || ''),
      destinoNombre: String(h[6] || ''),
      estado: String(h[7] || 'ENVIADO'),
      totalEnviado: Number(h[8]) || 0,
      totalKgEnviado: Number(h[9]) || 0,
      totalUnidEnviado: Number(h[10]) || 0,
      totalDevuelto: Number(h[11]) || 0,
      totalKgDevuelto: Number(h[12]) || 0,
      totalUnidDevuelto: Number(h[13]) || 0,
      fechaRecepcion: formatDateCell_(h[14]),
      recibidoPor: String(h[15] || ''),
      observaciones: String(h[16] || ''),
      impreso: String(h[17] || 'NO') === 'SI',
      sector: String(h[18] || 'GENERAL').trim().toUpperCase() || 'GENERAL',
      cajero: String(h[19] || '').trim(),
      itemsEnviados: envMap[id] || [],
      itemsDevueltos: devMap[id] || []
    });
  }
  return result;
}

function formatDateCell_(val) {
  if (!val) return '';
  if (val instanceof Date) {
    var tz = Session.getScriptTimeZone() || 'America/Argentina/Buenos_Aires';
    return Utilities.formatDate(val, tz, 'yyyy-MM-dd HH:mm:ss');
  }
  return String(val).trim();
}

/**
 * Datos públicos para pantalla de inicio de sesión (sin exponer PINs).
 */
function getPublicBootstrap() {
  var cfg = getConfigMap_();
  var sucs = getSucursalesRaw_()
    .filter(function(s) { return s.activa; })
    .map(function(s) {
      return {
        id: s.id,
        nombre: s.nombre,
        esProduccion: s.esProduccion,
        rol: s.rol,
        activa: s.activa
      };
    });
  return {
    config: {
      nombreEmpresa: cfg.NOMBRE_EMPRESA,
      cuitEmpresa: cfg.CUIT_EMPRESA || '',
      direccionEmpresa: cfg.DIRECCION_EMPRESA || '',
      telefonoEmpresa: cfg.TELEFONO_EMPRESA || '',
      formatoImpresion: cfg.FORMATO_IMPRESION,
      formatoNoPesable: cfg.FORMATO_NO_PESABLE,
      excelCatalogoId: cfg.EXCEL_CATALOGO_ID
    },
    sucursales: sucs
  };
}

function autoSyncSiCorresponde_() {
  try {
    var cfg = getConfigMap_();
    var last = Number(cfg.ULTIMA_SYNC_CATALOGO || 0);
    var now = new Date().getTime();
    // Sincronizar automáticamente desde el Excel de Drive cada 1 hora (3.600.000 ms)
    if (!last || (now - last) >= 3600000) {
      sincronizarDesdeExcelDrive();
    }
  } catch (e) {}
}

/**
 * Valida PIN de sucursal o administrador y devuelve estado completo.
 */
function loginSucursal(sucursalId, pin) {
  var sucs = getSucursalesRaw_();
  var found = null;
  for (var i = 0; i < sucs.length; i++) {
    if (sucs[i].id === sucursalId && sucs[i].activa) {
      found = sucs[i];
      break;
    }
  }
  if (!found) {
    return { ok: false, error: 'Sucursal no encontrada o inactiva.' };
  }
  if (String(pin || '').trim() !== String(found.pin || '').trim()) {
    return { ok: false, error: 'PIN incorrecto. Verificá la clave de acceso.' };
  }

  var cfg = getConfigMap_();
  var isAdmin = found.rol === 'ADMIN';
  var sucsResp = sucs.map(function(s) {
    return {
      id: s.id,
      nombre: s.nombre,
      esProduccion: s.esProduccion,
      rol: s.rol,
      activa: s.activa,
      pin: isAdmin ? s.pin : ''
    };
  });

  return {
    ok: true,
    usuario: {
      id: found.id,
      nombre: found.nombre,
      esProduccion: found.esProduccion,
      rol: found.rol
    },
    config: {
      nombreEmpresa: cfg.NOMBRE_EMPRESA,
      cuitEmpresa: cfg.CUIT_EMPRESA || '',
      direccionEmpresa: cfg.DIRECCION_EMPRESA || '',
      telefonoEmpresa: cfg.TELEFONO_EMPRESA || '',
      formatoImpresion: cfg.FORMATO_IMPRESION,
      formatoNoPesable: cfg.FORMATO_NO_PESABLE,
      excelCatalogoId: cfg.EXCEL_CATALOGO_ID
    },
    sucursales: sucsResp,
    cajeros: getCajerosRaw_(),
    preciosSucursal: getPreciosSucursalMap_(),
    catalogo: getCatalogoRaw_(),
    interpases: getInterpasesCompleto_()
  };
}

/**
 * Refresca datos en vivo para la sucursal conectada.
 */
function refrescarDatos(rolUsuario) {
  var cfg = getConfigMap_();
  var isAdmin = String(rolUsuario || '').toUpperCase() === 'ADMIN';
  var sucs = getSucursalesRaw_().map(function(s) {
    return {
      id: s.id,
      nombre: s.nombre,
      esProduccion: s.esProduccion,
      rol: s.rol,
      activa: s.activa,
      pin: isAdmin ? s.pin : ''
    };
  });
  return {
    ok: true,
    config: {
      nombreEmpresa: cfg.NOMBRE_EMPRESA,
      cuitEmpresa: cfg.CUIT_EMPRESA || '',
      direccionEmpresa: cfg.DIRECCION_EMPRESA || '',
      telefonoEmpresa: cfg.TELEFONO_EMPRESA || '',
      formatoImpresion: cfg.FORMATO_IMPRESION,
      formatoNoPesable: cfg.FORMATO_NO_PESABLE,
      excelCatalogoId: cfg.EXCEL_CATALOGO_ID
    },
    sucursales: sucs,
    cajeros: getCajerosRaw_(),
    preciosSucursal: getPreciosSucursalMap_(),
    catalogo: getCatalogoRaw_(),
    interpases: getInterpasesCompleto_()
  };
}

function padNum_(n, len) {
  var s = String(n);
  while (s.length < len) s = '0' + s;
  return s;
}

function round2_(n) {
  return Math.round((Number(n) || 0) * 100) / 100;
}

function round3_(n) {
  return Math.round((Number(n) || 0) * 1000) / 1000;
}

/**
 * Actualiza el último precio utilizado EXCLUSIVAMENTE para la sucursal indicada.
 */
function actualizarPreciosCatalogo_(sucursalId, items) {
  if (!sucursalId) return;
  var priceByCode = {};
  var hasAny = false;
  for (var i = 0; i < items.length; i++) {
    var it = items[i];
    if (it.codigoInterno && Number(it.precioUnitario) > 0) {
      priceByCode[String(it.codigoInterno).trim()] = round2_(it.precioUnitario);
      hasAny = true;
    }
  }
  if (!hasAny) return;

  var ss = getSS_();
  var sh = ss.getSheetByName(SHEETS.PRECIOS_SUCURSAL);
  if (!sh) {
    sh = ss.insertSheet(SHEETS.PRECIOS_SUCURSAL);
    sh.getRange(1, 1, 1, 4).setValues([['SUCURSAL_ID', 'CODIGO_INTERNO', 'PRECIO', 'FECHA_ACTUALIZACION']]);
  }
  var now = formatNow_();
  var lastRow = sh.getLastRow();
  var existing = lastRow >= 2 ? sh.getRange(2, 1, lastRow - 1, 4).getValues() : [];
  var updatedCodes = {};
  var dirty = false;

  for (var r = 0; r < existing.length; r++) {
    var sId = String(existing[r][0] || '').trim();
    var c = String(existing[r][1] || '').trim();
    if (sId === sucursalId && priceByCode[c] !== undefined) {
      existing[r][2] = priceByCode[c];
      existing[r][3] = now;
      updatedCodes[c] = true;
      dirty = true;
    }
  }
  if (dirty && existing.length > 0) {
    sh.getRange(2, 1, existing.length, 4).setValues(existing);
  }

  var toAppend = [];
  for (var code in priceByCode) {
    if (!updatedCodes[code]) {
      toAppend.push([sucursalId, code, priceByCode[code], now]);
    }
  }
  if (toAppend.length > 0) {
    sh.getRange(sh.getLastRow() + 1, 1, toAppend.length, 4).setValues(toAppend);
  }
}

/**
 * Crea un nuevo interpase (SUCURSAL o PRODUCCION).
 * Regla clave: si es PRODUCCION nace en estado EN_PRODUCCION con IMPRESO = NO
 * (no habilita ticket hasta que se registre la devolución de lo producido).
 */
function crearInterpase(payload) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    if (!payload || !payload.items || !payload.items.length) {
      throw new Error('Debés agregar al menos un producto al interpase.');
    }
    var tipo = String(payload.tipo || 'SUCURSAL').toUpperCase();
    if (tipo !== 'SUCURSAL' && tipo !== 'PRODUCCION') tipo = 'SUCURSAL';

    var sucs = getSucursalesRaw_();
    var origen = null, destino = null;
    for (var i = 0; i < sucs.length; i++) {
      if (sucs[i].id === payload.origenId) origen = sucs[i];
      if (sucs[i].id === payload.destinoId) destino = sucs[i];
    }
    if (!origen || !destino) throw new Error('Sucursal de origen o destino inválida.');
    if (origen.id === destino.id) throw new Error('El origen y el destino no pueden ser la misma sucursal.');

    var cfg = getConfigMap_();
    var seqKey = tipo === 'PRODUCCION' ? 'PROXIMO_NRO_PRODUCCION' : 'PROXIMO_NRO_SUCURSAL';
    var nextNum = parseInt(cfg[seqKey] || '1', 10) || 1;
    var prefix = tipo === 'PRODUCCION' ? 'PROD-' : 'INT-';
    var idInterpase = prefix + padNum_(nextNum, 5);
    setConfigValue_(seqKey, String(nextNum + 1));

    var fecha = formatNow_();
    var totalMonto = 0;
    var totalKg = 0;
    var totalUnid = 0;
    var detailRows = [];
    var cleanItems = [];

    for (var j = 0; j < payload.items.length; j++) {
      var it = payload.items[j];
      var unidad = String(it.unidad || 'UN').toUpperCase() === 'KG' ? 'KG' : 'UN';
      var cant = unidad === 'KG' ? round3_(it.cantidad) : round3_(it.cantidad);
      var precio = round2_(it.precioUnitario);
      var sub = round2_(cant * precio);
      totalMonto = round2_(totalMonto + sub);
      if (unidad === 'KG') totalKg = round3_(totalKg + cant);
      else totalUnid = round3_(totalUnid + cant);

      var clean = {
        codigoInterno: String(it.codigoInterno || ''),
        codigoBarras: String(it.codigoBarras || ''),
        nombre: String(it.nombre || ''),
        rubro: String(it.rubro || 'ALMACEN'),
        unidad: unidad,
        cantidad: cant,
        precioUnitario: precio,
        subtotal: sub
      };
      cleanItems.push(clean);
      detailRows.push([
        idInterpase,
        fecha,
        origen.nombre,
        destino.nombre,
        tipo,
        clean.codigoInterno,
        clean.codigoBarras,
        clean.nombre,
        clean.rubro,
        clean.unidad,
        clean.cantidad,
        clean.precioUnitario,
        clean.subtotal
      ]);
    }

    var estado = tipo === 'PRODUCCION' ? 'EN_PRODUCCION' : 'ENVIADO';
    var impreso = tipo === 'PRODUCCION' ? 'NO' : 'SI';
    var obs = String(payload.observaciones || '').trim();
    var sector = String(payload.sector || 'GENERAL').trim().toUpperCase() || 'GENERAL';
    var cajero = String(payload.cajero || '').trim();

    var shH = getSheet_(SHEETS.INTERPASES);
    shH.appendRow([
      idInterpase,
      fecha,
      tipo,
      origen.id,
      origen.nombre,
      destino.id,
      destino.nombre,
      estado,
      totalMonto,
      totalKg,
      totalUnid,
      0,
      0,
      0,
      '',
      '',
      obs,
      impreso,
      sector,
      cajero
    ]);

    var shE = getSheet_(SHEETS.DETALLE_ENVIADO);
    shE.getRange(shE.getLastRow() + 1, 1, detailRows.length, 13).setValues(detailRows);

    actualizarPreciosCatalogo_(origen.id, cleanItems);

    return {
      ok: true,
      interpase: {
        id: idInterpase,
        fechaCreacion: fecha,
        tipo: tipo,
        origenId: origen.id,
        origenNombre: origen.nombre,
        destinoId: destino.id,
        destinoNombre: destino.nombre,
        estado: estado,
        totalEnviado: totalMonto,
        totalKgEnviado: totalKg,
        totalUnidEnviado: totalUnid,
        totalDevuelto: 0,
        totalKgDevuelto: 0,
        totalUnidDevuelto: 0,
        fechaRecepcion: '',
        recibidoPor: '',
        observaciones: obs,
        impreso: impreso === 'SI',
        sector: sector,
        cajero: cajero,
        itemsEnviados: cleanItems,
        itemsDevueltos: []
      }
    };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Confirma recepción de un interpase común (SUCURSAL) desde el local de destino.
 */
function confirmarRecepcion(idInterpase, recibidoPor, observaciones) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    var shH = getSheet_(SHEETS.INTERPASES);
    var vals = shH.getDataRange().getValues();
    var rowIdx = -1;
    for (var i = 1; i < vals.length; i++) {
      if (String(vals[i][0]).trim() === String(idInterpase).trim()) {
        rowIdx = i + 1;
        break;
      }
    }
    if (rowIdx === -1) throw new Error('Interpase no encontrado: ' + idInterpase);

    var tipo = String(vals[rowIdx - 1][2]);
    var estadoActual = String(vals[rowIdx - 1][7]);
    if (tipo === 'PRODUCCION') {
      throw new Error('Los interpases de producción se completan cargando los artículos devueltos ya producidos.');
    }
    if (estadoActual === 'ANULADO') throw new Error('El interpase está anulado.');

    var fechaRec = formatNow_();
    var obsPrev = String(vals[rowIdx - 1][16] || '').trim();
    var obsNueva = String(observaciones || '').trim();
    var obsFinal = obsNueva ? (obsPrev ? obsPrev + ' | Recepción: ' + obsNueva : 'Recepción: ' + obsNueva) : obsPrev;

    shH.getRange(rowIdx, 8).setValue('RECIBIDO');
    shH.getRange(rowIdx, 15).setValue(fechaRec);
    shH.getRange(rowIdx, 16).setValue(String(recibidoPor || 'Destino'));
    shH.getRange(rowIdx, 17).setValue(obsFinal);

    return { ok: true, fechaRecepcion: fechaRec, observaciones: obsFinal };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Completa un interpase de PRODUCCIÓN registrando lo devuelto ya producido (B -> A)
 * en el MISMO interpase y habilitando la impresión del comprobante Original y Copia.
 */
function completarProduccion(idInterpase, itemsDevueltos, recibidoPor, observaciones) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    if (!itemsDevueltos || !itemsDevueltos.length) {
      throw new Error('Debés cargar al menos un artículo devuelto/producido antes de completar e imprimir.');
    }
    var shH = getSheet_(SHEETS.INTERPASES);
    var vals = shH.getDataRange().getValues();
    var rowIdx = -1;
    for (var i = 1; i < vals.length; i++) {
      if (String(vals[i][0]).trim() === String(idInterpase).trim()) {
        rowIdx = i + 1;
        break;
      }
    }
    if (rowIdx === -1) throw new Error('Interpase no encontrado: ' + idInterpase);

    var r = vals[rowIdx - 1];
    if (String(r[2]) !== 'PRODUCCION') throw new Error('Este interpase no es de tipo PRODUCCIÓN.');
    if (String(r[7]) !== 'EN_PRODUCCION') throw new Error('Este interpase de producción ya fue completado o anulado.');

    var origenNombre = String(r[4] || '');
    var destinoNombre = String(r[6] || '');
    var fechaDev = formatNow_();
    var totalDev = 0, totalKgDev = 0, totalUnidDev = 0;
    var devRows = [];
    var cleanDev = [];

    for (var j = 0; j < itemsDevueltos.length; j++) {
      var it = itemsDevueltos[j];
      var unidad = String(it.unidad || 'UN').toUpperCase() === 'KG' ? 'KG' : 'UN';
      var cant = round3_(it.cantidad);
      var precio = round2_(it.precioUnitario);
      var sub = round2_(cant * precio);
      totalDev = round2_(totalDev + sub);
      if (unidad === 'KG') totalKgDev = round3_(totalKgDev + cant);
      else totalUnidDev = round3_(totalUnidDev + cant);

      var clean = {
        codigoInterno: String(it.codigoInterno || ''),
        codigoBarras: String(it.codigoBarras || ''),
        nombre: String(it.nombre || ''),
        rubro: String(it.rubro || 'ALMACEN'),
        unidad: unidad,
        cantidad: cant,
        precioUnitario: precio,
        subtotal: sub
      };
      cleanDev.push(clean);
      devRows.push([
        idInterpase,
        fechaDev,
        origenNombre,
        destinoNombre,
        clean.codigoInterno,
        clean.codigoBarras,
        clean.nombre,
        clean.rubro,
        clean.unidad,
        clean.cantidad,
        clean.precioUnitario,
        clean.subtotal
      ]);
    }

    var shD = getSheet_(SHEETS.DETALLE_DEVUELTO);
    shD.getRange(shD.getLastRow() + 1, 1, devRows.length, 12).setValues(devRows);

    var obsPrev = String(r[16] || '').trim();
    var obsNueva = String(observaciones || '').trim();
    var obsFinal = obsNueva ? (obsPrev ? obsPrev + ' | Producción: ' + obsNueva : 'Producción: ' + obsNueva) : obsPrev;

    shH.getRange(rowIdx, 8).setValue('COMPLETADO');
    shH.getRange(rowIdx, 12, 1, 7).setValues([[
      totalDev,
      totalKgDev,
      totalUnidDev,
      fechaDev,
      String(recibidoPor || origenNombre),
      obsFinal,
      'SI'
    ]]);

    actualizarPreciosCatalogo_(String(r[3] || ''), cleanDev);

    // Devolver interpase completo actualizado para imprimir inmediatamente
    var all = getInterpasesCompleto_();
    var updated = null;
    for (var k = 0; k < all.length; k++) {
      if (all[k].id === idInterpase) {
        updated = all[k];
        break;
      }
    }
    return { ok: true, interpase: updated };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Anula un interpase (con motivo registrado en observaciones).
 */
function anularInterpase(idInterpase, motivo, usuarioNombre) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    var shH = getSheet_(SHEETS.INTERPASES);
    var vals = shH.getDataRange().getValues();
    for (var i = 1; i < vals.length; i++) {
      if (String(vals[i][0]).trim() === String(idInterpase).trim()) {
        var obsPrev = String(vals[i][16] || '').trim();
        var nota = 'ANULADO por ' + (usuarioNombre || 'Admin') + (motivo ? ': ' + motivo : '');
        shH.getRange(i + 1, 8).setValue('ANULADO');
        shH.getRange(i + 1, 17).setValue(obsPrev ? obsPrev + ' | ' + nota : nota);
        return { ok: true };
      }
    }
    throw new Error('Interpase no encontrado.');
  } finally {
    lock.releaseLock();
  }
}

/**
 * Guarda si un artículo de balanza es pesable (KG) o no pesable (UN).
 */
function actualizarProductoPesable(codigoInterno, esPesable) {
  var lock = LockService.getScriptLock();
  lock.waitLock(15000);
  try {
    var sh = getSheet_(SHEETS.CATALOGO);
    var lastRow = sh.getLastRow();
    if (lastRow < 2) return { ok: false };
    var codes = sh.getRange(2, 1, lastRow - 1, 1).getValues();
    for (var i = 0; i < codes.length; i++) {
      if (String(codes[i][0] || '').trim() === String(codigoInterno || '').trim()) {
        sh.getRange(i + 2, 5).setValue(esPesable ? 'SI' : 'NO');
        return { ok: true };
      }
    }
    return { ok: false, error: 'Producto no encontrado.' };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Crea o edita un producto en CATALOGO_PRODUCTOS.
 */
function guardarProducto(prod) {
  var lock = LockService.getScriptLock();
  lock.waitLock(20000);
  try {
    if (!prod || !prod.nombre) throw new Error('El nombre del producto es obligatorio.');
    var sh = getSheet_(SHEETS.CATALOGO);
    var lastRow = sh.getLastRow();
    var vals = lastRow >= 2 ? sh.getRange(2, 1, lastRow - 1, 6).getValues() : [];

    var codInt = String(prod.codigoInterno || '').trim().toUpperCase();
    var codBar = String(prod.codigoBarras || '').trim();
    var nombre = String(prod.nombre || '').trim().toUpperCase();
    var rubro = String(prod.rubro || 'ALMACEN').trim().toUpperCase();
    var esPes = prod.esPesable ? 'SI' : 'NO';
    var precio = round2_(prod.precioUltimo || 0);

    if (codInt) {
      for (var i = 0; i < vals.length; i++) {
        if (String(vals[i][0] || '').trim().toUpperCase() === codInt) {
          sh.getRange(i + 2, 1, 1, 6).setValues([[codInt, codBar, nombre, rubro, esPes, precio]]);
          return {
            ok: true,
            producto: {
              codigoInterno: codInt,
              codigoBarras: codBar,
              nombre: nombre,
              rubro: rubro,
              esPesable: esPes === 'SI',
              precioUltimo: precio
            }
          };
        }
      }
    } else {
      var prefixMap = { ALMACEN: 'A', CARNE: 'C', FIAMBRE: 'F', VERDURA: 'V', PANADERIA: 'P' };
      var pref = prefixMap[rubro] || 'X';
      var maxN = 0;
      for (var j = 0; j < vals.length; j++) {
        var existing = String(vals[j][0] || '').trim().toUpperCase();
        if (existing.indexOf(pref) === 0) {
          var num = parseInt(existing.substring(1), 10);
          if (!isNaN(num) && num > maxN) maxN = num;
        }
      }
      codInt = pref + padNum_(maxN + 1, 4);
    }

    sh.appendRow([codInt, codBar, nombre, rubro, esPes, precio]);
    return {
      ok: true,
      producto: {
        codigoInterno: codInt,
        codigoBarras: codBar,
        nombre: nombre,
        rubro: rubro,
        esPesable: esPes === 'SI',
        precioUltimo: precio
      }
    };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Crea o actualiza una sucursal (solo Admin).
 */
function guardarCajero(caj) {
  var lock = LockService.getScriptLock();
  lock.waitLock(15000);
  try {
    if (!caj || !caj.nombre) throw new Error('El nombre del cajero es obligatorio.');
    var ss = getSS_();
    var sh = ss.getSheetByName(SHEETS.CAJEROS);
    if (!sh) { getCajerosRaw_(); sh = ss.getSheetByName(SHEETS.CAJEROS); }
    var list = getCajerosRaw_();
    var id = String(caj.id || '').trim().toUpperCase();
    var nombre = String(caj.nombre).trim();
    var activo = caj.activo === false ? 'NO' : 'SI';
    var sucursalId = String(caj.sucursalId || '').trim();

    if (id) {
      for (var i = 0; i < list.length; i++) {
        if (list[i].id === id) {
          sh.getRange(list[i].rowIndex, 1, 1, 4).setValues([[id, nombre, activo, sucursalId || list[i].sucursalId]]);
          return { ok: true, cajero: { id: id, nombre: nombre, activo: activo === 'SI', sucursalId: sucursalId || list[i].sucursalId }, cajeros: getCajerosRaw_() };
        }
      }
    } else {
      id = 'CAJ-' + padNum_(list.length + 1, 2);
    }
    sh.appendRow([id, nombre, activo, sucursalId]);
    return { ok: true, cajero: { id: id, nombre: nombre, activo: activo === 'SI', sucursalId: sucursalId }, cajeros: getCajerosRaw_() };
  } finally {
    lock.releaseLock();
  }
}

function actualizarCajeroInterpase(idInterpase, cajeroNombre) {
  var lock = LockService.getScriptLock();
  lock.waitLock(15000);
  try {
    var shH = getSheet_(SHEETS.INTERPASES);
    var vals = shH.getDataRange().getValues();
    for (var i = 1; i < vals.length; i++) {
      if (String(vals[i][0]).trim() === String(idInterpase).trim()) {
        shH.getRange(i + 1, 20).setValue(String(cajeroNombre || '').trim());
        return { ok: true };
      }
    }
    return { ok: false, error: 'Interpase no encontrado.' };
  } finally {
    lock.releaseLock();
  }
}

function actualizarPrecioProducto(sucursalId, codigoInterno, precio) {
  var lock = LockService.getScriptLock();
  lock.waitLock(15000);
  try {
    var sId = String(sucursalId || '').trim();
    var cod = String(codigoInterno || '').trim();
    var pr = round2_(precio);
    if (!sId || !cod) return { ok: false, error: 'Falta sucursal o código.' };
    var ss = getSS_();
    var sh = ss.getSheetByName(SHEETS.PRECIOS_SUCURSAL);
    if (!sh) {
      sh = ss.insertSheet(SHEETS.PRECIOS_SUCURSAL);
      sh.getRange(1, 1, 1, 4).setValues([['SUCURSAL_ID', 'CODIGO_INTERNO', 'PRECIO', 'FECHA_ACTUALIZACION']]);
    }
    var now = formatNow_();
    var lastRow = sh.getLastRow();
    if (lastRow >= 2) {
      var vals = sh.getRange(2, 1, lastRow - 1, 2).getValues();
      for (var i = 0; i < vals.length; i++) {
        if (String(vals[i][0] || '').trim() === sId && String(vals[i][1] || '').trim() === cod) {
          sh.getRange(i + 2, 3, 1, 2).setValues([[pr, now]]);
          return { ok: true };
        }
      }
    }
    sh.appendRow([sId, cod, pr, now]);
    return { ok: true };
  } finally {
    lock.releaseLock();
  }
}

function aumentarPreciosRubro(sucursalId, rubro, porcentaje) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    var sId = String(sucursalId || '').trim();
    var pct = Number(porcentaje) || 0;
    if (!sId || !pct) return { ok: true, modificados: 0, preciosSucursal: getPreciosSucursalMap_() };
    var factor = 1 + (pct / 100);
    var target = String(rubro || 'TODOS').toUpperCase();

    var cat = getCatalogoRaw_();
    var rubroByCod = {};
    for (var c = 0; c < cat.length; c++) rubroByCod[cat[c].codigoInterno] = cat[c].rubro;

    var ss = getSS_();
    var sh = ss.getSheetByName(SHEETS.PRECIOS_SUCURSAL);
    if (!sh || sh.getLastRow() < 2) return { ok: true, modificados: 0, preciosSucursal: getPreciosSucursalMap_() };
    var vals = sh.getRange(2, 1, sh.getLastRow() - 1, 4).getValues();
    var now = formatNow_();
    var count = 0;
    for (var i = 0; i < vals.length; i++) {
      if (String(vals[i][0] || '').trim() !== sId) continue;
      var cod = String(vals[i][1] || '').trim();
      var p = Number(vals[i][2]) || 0;
      var r = rubroByCod[cod] || 'ALMACEN';
      if (p > 0 && (target === 'TODOS' || r === target)) {
        vals[i][2] = Math.round(p * factor);
        vals[i][3] = now;
        count++;
      }
    }
    if (count > 0) sh.getRange(2, 1, vals.length, 4).setValues(vals);
    return { ok: true, modificados: count, preciosSucursal: getPreciosSucursalMap_() };
  } finally {
    lock.releaseLock();
  }
}

function copiarPreciosSucursal(origenSucId, destinoSucId) {
  var lock = LockService.getScriptLock();
  lock.waitLock(25000);
  try {
    var map = getPreciosSucursalMap_();
    var src = map[origenSucId] || {};
    var items = [];
    for (var cod in src) {
      if (Number(src[cod]) > 0) items.push({ codigoInterno: cod, precioUnitario: src[cod] });
    }
    if (items.length > 0) actualizarPreciosCatalogo_(destinoSucId, items);
    return { ok: true, copiados: items.length, preciosSucursal: getPreciosSucursalMap_() };
  } finally {
    lock.releaseLock();
  }
}

function guardarSucursal(suc) {
  var lock = LockService.getScriptLock();
  lock.waitLock(20000);
  try {
    if (!suc || !suc.nombre || !suc.pin) {
      throw new Error('Nombre y PIN son obligatorios.');
    }
    var sh = getSheet_(SHEETS.SUCURSALES);
    var sucs = getSucursalesRaw_();
    var id = String(suc.id || '').trim().toUpperCase();
    var nombre = String(suc.nombre).trim();
    var esProd = suc.esProduccion ? 'SI' : 'NO';
    var rol = String(suc.rol || 'SUCURSAL').toUpperCase() === 'ADMIN' ? 'ADMIN' : 'SUCURSAL';
    var pin = String(suc.pin).trim();
    var activa = suc.activa === false ? 'NO' : 'SI';

    if (id) {
      for (var i = 0; i < sucs.length; i++) {
        if (sucs[i].id === id) {
          sh.getRange(sucs[i].rowIndex, 1, 1, 6).setValues([[id, nombre, esProd, rol, pin, activa]]);
          return { ok: true, id: id };
        }
      }
    } else {
      var maxNum = 0;
      for (var j = 0; j < sucs.length; j++) {
        var m = sucs[j].id.match(/^SUC-(\d+)$/);
        if (m) {
          var n = parseInt(m[1], 10);
          if (n > maxNum) maxNum = n;
        }
      }
      id = 'SUC-' + padNum_(maxNum + 1, 2);
    }

    sh.appendRow([id, nombre, esProd, rol, pin, activa]);
    return { ok: true, id: id };
  } finally {
    lock.releaseLock();
  }
}

function extractDriveId_(val) {
  var s = String(val || '').trim();
  if (!s) return '';
  var m = s.match(/\/d\/([a-zA-Z0-9_-]{15,})/);
  if (m) return m[1];
  var m2 = s.match(/[?&]id=([a-zA-Z0-9_-]{15,})/);
  if (m2) return m2[1];
  return s;
}

/**
 * Guarda configuración general de la empresa.
 */
function guardarConfiguracion(cfg) {
  var lock = LockService.getScriptLock();
  lock.waitLock(15000);
  try {
    if (cfg.nombreEmpresa !== undefined) setConfigValue_('NOMBRE_EMPRESA', String(cfg.nombreEmpresa).trim() || 'Mi Empresa');
    if (cfg.cuitEmpresa !== undefined) setConfigValue_('CUIT_EMPRESA', String(cfg.cuitEmpresa).trim());
    if (cfg.direccionEmpresa !== undefined) setConfigValue_('DIRECCION_EMPRESA', String(cfg.direccionEmpresa).trim());
    if (cfg.telefonoEmpresa !== undefined) setConfigValue_('TELEFONO_EMPRESA', String(cfg.telefonoEmpresa).trim());
    if (cfg.formatoImpresion !== undefined) setConfigValue_('FORMATO_IMPRESION', String(cfg.formatoImpresion).toUpperCase() === 'A4' ? 'A4' : '80MM');
    if (cfg.formatoNoPesable !== undefined) setConfigValue_('FORMATO_NO_PESABLE', String(cfg.formatoNoPesable).toUpperCase() === 'UUUUU' ? 'UUUUU' : 'UU000');
    if (cfg.excelCatalogoId !== undefined && String(cfg.excelCatalogoId).trim()) {
      setConfigValue_('EXCEL_CATALOGO_ID', extractDriveId_(cfg.excelCatalogoId));
    }
    return { ok: true };
  } finally {
    lock.releaseLock();
  }
}

/**
 * Sincroniza productos nuevos o actualizados desde "Buscador de Códigos y Productos.xlsx" en Google Drive.
 * Conserva la configuración ES_PESABLE y PRECIO_ULTIMO ya cargada en el sistema.
 */
function sincronizarDesdeExcelDrive() {
  var lock = LockService.getScriptLock();
  lock.waitLock(30000);
  var tempFileId = null;
  try {
    var cfg = getConfigMap_();
    var sourceId = cfg.EXCEL_CATALOGO_ID || DEFAULT_EXCEL_CATALOGO_ID;
    var file = DriveApp.getFileById(sourceId);
    var mime = file.getMimeType();
    var targetSheetId = sourceId;

    // Si es .xlsx, creamos una copia temporal convertida a Google Sheet mediante Drive API v3
    if (mime !== MimeType.GOOGLE_SHEETS) {
      var token = ScriptApp.getOAuthToken();
      var url = 'https://www.googleapis.com/drive/v3/files/' + encodeURIComponent(sourceId) + '/copy';
      var res = UrlFetchApp.fetch(url, {
        method: 'post',
        contentType: 'application/json',
        headers: { Authorization: 'Bearer ' + token },
        payload: JSON.stringify({
          name: '_TEMP_SYNC_CATALOGO_' + new Date().getTime(),
          mimeType: 'application/vnd.google-apps.spreadsheet'
        }),
        muteHttpExceptions: true
      });
      if (res.getResponseCode() >= 300) {
        throw new Error('No se pudo convertir el Excel de Drive: ' + res.getContentText());
      }
      var parsed = JSON.parse(res.getContentText());
      tempFileId = parsed.id;
      targetSheetId = tempFileId;
    }

    var srcSS = SpreadsheetApp.openById(targetSheetId);
    var rubros = ['ALMACEN', 'CARNE', 'FIAMBRE', 'VERDURA', 'PANADERIA'];

    var shCat = getSheet_(SHEETS.CATALOGO);
    var existing = getCatalogoRaw_();
    var existingMap = {};
    for (var i = 0; i < existing.length; i++) {
      existingMap[existing[i].codigoInterno] = existing[i];
    }

    var mergedRows = [];
    var seen = {};
    var nuevos = 0;
    var actualizados = 0;

    for (var r = 0; r < rubros.length; r++) {
      var rubro = rubros[r];
      var srcSh = srcSS.getSheetByName(rubro);
      if (!srcSh) continue;
      var lastR = srcSh.getLastRow();
      if (lastR < 2) continue;
      var data = srcSh.getRange(2, 1, lastR - 1, 3).getValues();
      for (var j = 0; j < data.length; j++) {
        var codInt = String(data[j][0] || '').trim();
        var codBar = String(data[j][1] === undefined || data[j][1] === null ? '' : data[j][1]).trim();
        var nombre = String(data[j][2] || '').trim();
        if (!codBar && !nombre) continue;
        if (!codInt) codInt = rubro.substring(0, 1) + padNum_(j + 1, 4);
        seen[codInt] = true;

        var prev = existingMap[codInt];
        var esPes = 'SI';
        var precio = 0;
        if (prev) {
          esPes = prev.esPesable ? 'SI' : 'NO';
          precio = prev.precioUltimo || 0;
          if (prev.nombre !== nombre || prev.codigoBarras !== codBar) actualizados++;
        } else {
          nuevos++;
          if (rubro === 'ALMACEN') {
            esPes = 'NO';
          } else {
            var u = nombre.toUpperCase();
            var expKg = /(POR KG|EL KG|\(KG\)|X KG|\bKG\b)/.test(u);
            var expUn = /(UNID|DOCENA|X\s*\d+|TRIPLE|TORTA|EMPANADA|PASCUALINA|TARTA|HUEVOS|PANCHO|HAMBURGUESA|PRE-PIZZ|PIZZETA|BUDIN|BIZCOCHUELO|ALFAJOR|MEDIALUNA|FACTURA|PAQUETE|BOLSA|CAJA|BANDEJA|BOTELLA|LATA|PACK|POTE|FRASCO|SACHET|SOBRE)/.test(u);
            esPes = (!expKg && expUn) ? 'NO' : 'SI';
          }
        }
        mergedRows.push([codInt, codBar, nombre, rubro, esPes, precio]);
      }
    }

    // Conservar productos creados manualmente en el sistema que no estén en el Excel
    for (var k = 0; k < existing.length; k++) {
      if (!seen[existing[k].codigoInterno]) {
        mergedRows.push([
          existing[k].codigoInterno,
          existing[k].codigoBarras,
          existing[k].nombre,
          existing[k].rubro,
          existing[k].esPesable ? 'SI' : 'NO',
          existing[k].precioUltimo || 0
        ]);
      }
    }

    if (mergedRows.length > 0) {
      if (shCat.getLastRow() > 1) {
        shCat.getRange(2, 1, shCat.getLastRow() - 1, 6).clearContent();
      }
      shCat.getRange(2, 1, mergedRows.length, 6).setValues(mergedRows);
    }

    setConfigValue_('ULTIMA_SYNC_CATALOGO', String(new Date().getTime()));

    return {
      ok: true,
      total: mergedRows.length,
      nuevos: nuevos,
      actualizados: actualizados,
      catalogo: getCatalogoRaw_()
    };
  } finally {
    if (tempFileId) {
      try { DriveApp.getFileById(tempFileId).setTrashed(true); } catch (e) {}
    }
    lock.releaseLock();
  }
}
