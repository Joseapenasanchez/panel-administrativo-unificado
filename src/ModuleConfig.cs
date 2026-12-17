using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PanelAdministrativoUnificado
{
    public class SuiteConfig
    {
        public string suiteName { get; set; }
        public string companyName { get; set; }
        public string version { get; set; }
        public string githubRepo { get; set; }
        public int hubPort { get; set; }
        public List<ModuleDefinition> modules { get; set; }

        public SuiteConfig()
        {
            suiteName = "Panel Administrativo";
            companyName = "Gestión Empresarial";
            version = "2.0.0";
            githubRepo = "Joseapenasanchez/panel-administrativo-unificado";
            hubPort = 48760;
            modules = new List<ModuleDefinition>();
        }
    }

    public class ModuleDefinition
    {
        public string id { get; set; }
        public string name { get; set; }
        public string shortName { get; set; }
        public string icon { get; set; }
        public string subtitle { get; set; }
        public string dbLabel { get; set; }
        public string dbDetail { get; set; }
        public string accentColor { get; set; }
        public int port { get; set; }
        public string type { get; set; }       // interpases | mayoristas | static-web | external-url
        public string webDir { get; set; }
        public string url { get; set; }
        public bool enabled { get; set; }

        public ModuleDefinition()
        {
            enabled = true;
            accentColor = "#2563eb";
            icon = "grid";
            type = "static-web";
        }

        public string GetEffectiveUrl()
        {
            if (string.Equals(type, "external-url", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
            return "http://127.0.0.1:" + port + "/";
        }

        public Color GetAccentColor()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(accentColor))
                {
                    return ColorTranslator.FromHtml(accentColor);
                }
            }
            catch { }
            return Color.FromArgb(37, 99, 235);
        }
    }

    public static class ModuleConfigLoader
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };

        public static SuiteConfig Load(string baseDir)
        {
            string cfgPath = Path.Combine(baseDir, "modules.json");
            if (File.Exists(cfgPath))
            {
                try
                {
                    string raw = File.ReadAllText(cfgPath, Encoding.UTF8);
                    var cfg = Json.Deserialize<SuiteConfig>(raw);
                    if (cfg != null && cfg.modules != null && cfg.modules.Count > 0)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.suiteName)) cfg.suiteName = "Panel Administrativo";
                        if (string.IsNullOrWhiteSpace(cfg.companyName)) cfg.companyName = "Gestión Empresarial";
                        if (string.IsNullOrWhiteSpace(cfg.version)) cfg.version = "2.0.0";
                        if (cfg.hubPort <= 0) cfg.hubPort = 48760;
                        return cfg;
                    }
                }
                catch (Exception ex)
                {
                    SuiteLog.Write("Error leyendo modules.json: " + ex.Message);
                }
            }

            return new SuiteConfig();
        }
    }

    public static class SuiteLog
    {
        private static readonly object LockObj = new object();
        public static string LogFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PanelAdministrativoUnificado",
            "suite.log");

        public static void Write(string message)
        {
            try
            {
                lock (LockObj)
                {
                    string dir = Path.GetDirectoryName(LogFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(
                        LogFilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch { }
        }
    }
}
