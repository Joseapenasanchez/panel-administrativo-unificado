// Utilidades de formato, fechas, normalización y compresión de imágenes

window.Utils = {
  formatMoney(value, symbol = "$") {
    const num = Number(value) || 0;
    const formatted = Math.abs(num).toLocaleString("es-AR", {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2,
    });
    return (num < 0 ? "-" : "") + symbol + " " + formatted;
  },

  formatNumber(value, decimals = 2) {
    const num = Number(value) || 0;
    return num.toLocaleString("es-AR", {
      minimumFractionDigits: 0,
      maximumFractionDigits: decimals,
    });
  },

  todayISO() {
    const d = new Date();
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, "0");
    const day = String(d.getDate()).padStart(2, "0");
    return `${y}-${m}-${day}`;
  },

  addDaysISO(baseISO, days) {
    const d = baseISO ? new Date(baseISO + "T12:00:00") : new Date();
    d.setDate(d.getDate() + days);
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, "0");
    const day = String(d.getDate()).padStart(2, "0");
    return `${y}-${m}-${day}`;
  },

  formatDate(iso) {
    if (!iso) return "-";
    const parts = String(iso).slice(0, 10).split("-");
    if (parts.length !== 3) return iso;
    return `${parts[2]}/${parts[1]}/${parts[0]}`;
  },

  daysBetween(dateISOA, dateISOB) {
    const a = new Date(String(dateISOA).slice(0, 10) + "T12:00:00");
    const b = new Date(String(dateISOB).slice(0, 10) + "T12:00:00");
    return Math.round((b - a) / 86400000);
  },

  normalizeProduct(str) {
    return String(str || "")
      .trim()
      .toLowerCase()
      .normalize("NFD")
      .replace(/[\u0300-\u036f]/g, "")
      .replace(/\s+/g, " ");
  },

  escapeHtml(str) {
    if (str == null) return "";
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  },

  isDebit(tipo) {
    return tipo === "tique" || tipo === "ajuste_debito" || tipo === "cheque_rechazado";
  },

  tipoLabel(tipo) {
    const map = {
      tique: "Tique / Compra",
      pago: "Pago",
      nota_credito: "Nota de Crédito",
      devolucion: "Devolución",
      ajuste_debito: "Ajuste Débito",
      ajuste_credito: "Ajuste Crédito",
      cheque_rechazado: "Cheque Rechazado",
    };
    return map[tipo] || tipo;
  },

  tipoBadgeClass(tipo) {
    const map = {
      tique: "bg-blue-100 text-blue-800",
      pago: "bg-emerald-100 text-emerald-800",
      nota_credito: "bg-teal-100 text-teal-800",
      devolucion: "bg-cyan-100 text-cyan-800",
      ajuste_debito: "bg-orange-100 text-orange-800",
      ajuste_credito: "bg-lime-100 text-lime-800",
      cheque_rechazado: "bg-rose-100 text-rose-800",
    };
    return map[tipo] || "bg-slate-100 text-slate-700";
  },

  medioPagoLabel(medio) {
    const map = {
      efectivo: "Efectivo",
      cheque: "Cheque",
      transferencia: "Transferencia",
      otro: "Otro",
    };
    return medio ? (map[medio] || medio) : "-";
  },

  chequeEstadoLabel(estado) {
    const map = {
      en_cartera: "En cartera",
      depositado: "Depositado",
      cobrado: "Cobrado",
      entregado: "Entregado",
      rechazado: "Rechazado",
    };
    return map[estado] || estado;
  },

  chequeEstadoBadge(estado) {
    const map = {
      en_cartera: "bg-amber-100 text-amber-800",
      depositado: "bg-blue-100 text-blue-800",
      cobrado: "bg-emerald-100 text-emerald-800",
      entregado: "bg-indigo-100 text-indigo-800",
      rechazado: "bg-rose-100 text-rose-800",
    };
    return map[estado] || "bg-slate-100 text-slate-700";
  },

  // Comprime imágenes en el navegador antes de enviar a Gemini y Storage
  async compressImage(file, maxDim = 1600, quality = 0.82) {
    if (!file) return null;
    if (file.type === "application/pdf") {
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve({
          blob: file,
          base64: reader.result,
          mimeType: "application/pdf",
          filename: file.name,
        });
        reader.onerror = reject;
        reader.readAsDataURL(file);
      });
    }

    return new Promise((resolve, reject) => {
      const img = new Image();
      const objectUrl = URL.createObjectURL(file);
      img.onload = () => {
        URL.revokeObjectURL(objectUrl);
        let { width, height } = img;
        if (width > maxDim || height > maxDim) {
          if (width >= height) {
            height = Math.round((height * maxDim) / width);
            width = maxDim;
          } else {
            width = Math.round((width * maxDim) / height);
            height = maxDim;
          }
        }
        const canvas = document.createElement("canvas");
        canvas.width = width;
        canvas.height = height;
        const ctx = canvas.getContext("2d");
        ctx.drawImage(img, 0, 0, width, height);
        const dataUrl = canvas.toDataURL("image/jpeg", quality);
        canvas.toBlob(
          (blob) => {
            resolve({
              blob,
              base64: dataUrl,
              mimeType: "image/jpeg",
              filename: (file.name || "imagen").replace(/\.[^.]+$/, "") + ".jpg",
            });
          },
          "image/jpeg",
          quality
        );
      };
      img.onerror = (err) => {
        URL.revokeObjectURL(objectUrl);
        reject(err);
      };
      img.src = objectUrl;
    });
  },

  toast(message, type = "info") {
    const container = document.getElementById("toast-container");
    if (!container) return;
    const colors = {
      success: "bg-emerald-600 text-white",
      error: "bg-rose-600 text-white",
      warning: "bg-amber-500 text-white",
      info: "bg-slate-800 text-white",
    };
    const el = document.createElement("div");
    el.className = `px-4 py-3 rounded-xl shadow-lg text-sm font-medium flex items-center gap-2 transition-all duration-300 ${colors[type] || colors.info}`;
    el.textContent = message;
    container.appendChild(el);
    setTimeout(() => {
      el.classList.add("opacity-0", "translate-y-2");
      setTimeout(() => el.remove(), 300);
    }, 4000);
  },

  downloadFile(content, filename, mimeType) {
    const blob = content instanceof Blob ? content : new Blob([content], { type: mimeType });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  },
};
