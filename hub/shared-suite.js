// ============================================================================
// Shared Suite Helper — Usuario Activo, Bitácora de Auditoría y Lectura con IA
// Servido desde HubServer (http://127.0.0.1:48760/shared-suite.js) con CORS *
// ============================================================================
(function () {
  const HUB_ORIGIN = "http://127.0.0.1:48760";
  const SB_URL = "https://poapdyxqowccorwlenkn.supabase.co";
  const SB_KEY = "sb_publishable_2A9eDD078ymrjiQTMUJkfw_UTHURcpA";

  window.SuiteContext = {
    user: null,
    readyPromise: null,

    async init() {
      try {
        const r = await fetch(HUB_ORIGIN + "/api/suite/auth-session", { cache: "no-store" });
        if (r.ok) {
          const d = await r.json();
          if (d && d.loggedIn && d.user) {
            this.user = d.user;
          } else {
            this.user = null;
          }
        }
      } catch (e) {}
      return this.user;
    },

    async ensureUser() {
      if (this.user) return this.user;
      if (!this.readyPromise) this.readyPromise = this.init();
      await this.readyPromise;
      this.readyPromise = null;
      return this.user;
    },

    getUserName() {
      if (this.user && this.user.nombre_completo) {
        return this.user.nombre_completo + (this.user.username ? " (" + this.user.username + ")" : "");
      }
      return "Operador";
    },
  };

  window.SuiteAudit = {
    async log(modulo, accion, entidad, detalle, datosExtra) {
      try {
        const u = await window.SuiteContext.ensureUser();
        const payload = {
          usuario_id: u && u.id ? u.id : null,
          usuario_nombre: u && u.nombre_completo ? u.nombre_completo : "Operador",
          usuario_username: u && u.username ? u.username : null,
          modulo: String(modulo || "Sistema"),
          accion: String(accion || "OPERACIÓN").toUpperCase(),
          entidad: String(entidad || "-"),
          detalle: detalle ? String(detalle) : null,
          datos_extra: datosExtra || null,
        };
        await fetch(SB_URL + "/rest/v1/sistema_auditoria_logs", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            "Content-Type": "application/json",
            Prefer: "return=minimal",
          },
          body: JSON.stringify(payload),
        });
      } catch (e) {}
    },
  };

  window.SuiteAI = {
    fileToBase64(file) {
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve({ base64: String(reader.result || ""), mimeType: file.type || "image/jpeg" });
        reader.onerror = reject;
        reader.readAsDataURL(file);
      });
    },

    async saveGeminiKeyToConfig(key) {
      await fetch(SB_URL + "/rest/v1/sistema_config", {
        method: "POST",
        headers: {
          apikey: SB_KEY,
          "Content-Type": "application/json",
          Prefer: "resolution=merge-duplicates,return=minimal",
        },
        body: JSON.stringify({
          clave: "gemini_api_key",
          valor: key.trim(),
          updated_at: new Date().toISOString(),
        }),
      });
    },

    async scanDocument(mode, fileOrObj) {
      let imageBase64 = "";
      let mimeType = "image/jpeg";
      if (fileOrObj instanceof Blob || fileOrObj instanceof File) {
        const conv = await this.fileToBase64(fileOrObj);
        imageBase64 = conv.base64;
        mimeType = conv.mimeType;
      } else if (fileOrObj && typeof fileOrObj === "object") {
        imageBase64 = fileOrObj.base64 || fileOrObj.imageBase64 || "";
        mimeType = fileOrObj.mimeType || "image/jpeg";
      }

      const callFn = async (extraKey) => {
        const resp = await fetch(SB_URL + "/functions/v1/parse-document", {
          method: "POST",
          headers: {
            apikey: SB_KEY,
            "Content-Type": "application/json",
          },
          body: JSON.stringify({
            mode,
            imageBase64,
            mimeType,
            geminiApiKey: extraKey || localStorage.getItem("suite_gemini_key") || undefined,
          }),
        });
        const json = await resp.json();
        return { ok: resp.ok, status: resp.status, json };
      };

      let res = await callFn();
      if (!res.ok && res.json && res.json.code === "MISSING_GEMINI_KEY") {
        const entered = window.prompt(
          "Para activar la lectura automática de imágenes en todas las PCs, ingrese por única vez su clave de API de Google Gemini:"
        );
        if (entered && entered.trim()) {
          localStorage.setItem("suite_gemini_key", entered.trim());
          await this.saveGeminiKeyToConfig(entered.trim());
          res = await callFn(entered.trim());
        }
      }

      if (!res.ok) {
        throw new Error((res.json && res.json.error) || "No se pudo interpretar la imagen.");
      }
      return res.json.data;
    },

    async scanCheck(fileOrObj) {
      return this.scanDocument("check", fileOrObj);
    },

    async scanInvoice(fileOrObj) {
      return this.scanDocument("invoice", fileOrObj);
    },
  };

  window.SuiteContext.init();
  setInterval(() => window.SuiteContext.init(), 15000);
})();
