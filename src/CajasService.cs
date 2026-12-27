using System;
using System.IO;
using SistemaVentasPos;

namespace PanelAdministrativoUnificado
{
    /// <summary>
    /// Servicio embebido del Módulo "Cajas y Punto de Venta" dentro del Panel Administrativo Unificado.
    /// Comparte base de datos en tiempo real con las terminales PosSucursal.exe vía tablas relacionales pos_*
    /// en Supabase Principal (poapdyxqowccorwlenkn), Cuentas Corrientes (gdkaavwxjemjcrwgjnaf) y respaldo local.
    /// </summary>
    public class CajasService
    {
        private readonly string _modRoot;
        private readonly int _port;
        private SharedLocalDatabase _db;
        private SharedApiHttpServer _server;

        public int Port { get { return _port; } }

        public CajasService(string modRoot, int port)
        {
            _modRoot = Path.GetFullPath(modRoot);
            _port = port > 0 ? port : 48775;
        }

        public void Start()
        {
            if (_server != null) return;
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PanelAdministrativoUnificado",
                "cajas_cache");
            try
            {
                Directory.CreateDirectory(appDataDir);
            }
            catch
            {
                appDataDir = Path.Combine(Path.GetTempPath(), "PanelAdminCajasCache");
                try { Directory.CreateDirectory(appDataDir); } catch { }
            }

            string catalogPath = Path.Combine(_modRoot, "catalogo.json");
            if (!File.Exists(catalogPath))
            {
                string parentModules = Path.GetDirectoryName(_modRoot) ?? "";
                string fallbackCatalog = Path.Combine(parentModules, "interpases", "catalogo.json");
                if (File.Exists(fallbackCatalog)) catalogPath = fallbackCatalog;
            }

            string webDir = Path.Combine(_modRoot, "web");
            _db = new SharedLocalDatabase(appDataDir, catalogPath, "ADMIN_UNIFICADO");
            _server = new SharedApiHttpServer(_port, webDir, _db, null);
            _server.Start();
            SuiteLog.Write("CajasService listening on 127.0.0.1:" + _port);
        }

        public void Stop()
        {
            try
            {
                if (_server != null) _server.Stop();
                _server = null;
            }
            catch { }
        }
    }
}
