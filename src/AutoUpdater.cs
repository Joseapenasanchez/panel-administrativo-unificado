using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace PanelAdministrativoUnificado
{
    public class UpdateCheckResult
    {
        public bool ok { get; set; }
        public bool updateAvailable { get; set; }
        public string currentVersion { get; set; }
        public string latestVersion { get; set; }
        public string releaseNotes { get; set; }
        public string downloadUrl { get; set; }
        public string assetName { get; set; }
        public string htmlUrl { get; set; }
        public string message { get; set; }
    }

    /// <summary>
    /// Verificador y descargador automático de actualizaciones desde GitHub Releases.
    /// Compatible con C# 5 (.NET Framework 4.x).
    /// </summary>
    public class AutoUpdater
    {
        private readonly string _githubRepo;
        private readonly string _currentVersion;
        private readonly string _expectedAssetName;
        private readonly string _tempFolderName;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 5 * 1024 * 1024 };
        private UpdateCheckResult _lastResult;
        private volatile bool _isUpdating = false;

        public UpdateCheckResult LastResult { get { return _lastResult; } }

        public AutoUpdater(string githubRepo, string currentVersion, string expectedAssetName = "Instalador-PanelAdministrativoUnificado.exe")
        {
            _githubRepo = (githubRepo ?? "").Trim();
            _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "2.0.0" : currentVersion.Trim();
            _expectedAssetName = string.IsNullOrWhiteSpace(expectedAssetName)
                ? "Instalador-PanelAdministrativoUnificado.exe"
                : expectedAssetName.Trim();
            _tempFolderName = _expectedAssetName.IndexOf("Sucursal", StringComparison.OrdinalIgnoreCase) >= 0
                ? "InterpasesSucursalUpdate"
                : (_expectedAssetName.IndexOf("Ventas", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "SistemaVentasUpdate"
                    : "PanelAdminUpdate");
        }

        public UpdateCheckResult CheckForUpdates()
        {
            var res = new UpdateCheckResult
            {
                ok = false,
                updateAvailable = false,
                currentVersion = _currentVersion,
                latestVersion = _currentVersion,
                message = "Repositorio de actualizaciones no configurado."
            };

            if (string.IsNullOrWhiteSpace(_githubRepo) || !_githubRepo.Contains("/"))
            {
                _lastResult = res;
                return res;
            }

            try
            {
                // 1. Método principal sin límite de API (evita HTTP 403 de api.github.com en redes con varias PCs)
                if (TryCheckViaWebRedirect(res))
                {
                    _lastResult = res;
                    return res;
                }

                // 2. Respaldo vía CDN raw.githubusercontent.com (sin límite de API)
                if (TryCheckViaRawConfig(res))
                {
                    _lastResult = res;
                    return res;
                }

                // 3. Último respaldo vía GitHub API clásica
                string apiUrl = "https://api.github.com/repos/" + _githubRepo + "/releases/latest";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(apiUrl);
                req.Method = "GET";
                req.UserAgent = "SistemaGestion/" + _currentVersion;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 10000;

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string raw = sr.ReadToEnd();
                    var data = _json.Deserialize<Dictionary<string, object>>(raw);
                    if (data == null)
                    {
                        res.message = "Respuesta vacía de GitHub Releases.";
                        _lastResult = res;
                        return res;
                    }

                    string tag = data.ContainsKey("tag_name") && data["tag_name"] != null ? Convert.ToString(data["tag_name"]).Trim() : "";
                    string cleanLatest = NormalizeVersionString(tag);
                    string body = data.ContainsKey("body") && data["body"] != null ? Convert.ToString(data["body"]) : "";
                    string htmlUrl = data.ContainsKey("html_url") && data["html_url"] != null ? Convert.ToString(data["html_url"]) : "";

                    string downloadUrl = "";
                    string assetName = "";
                    if (data.ContainsKey("assets") && data["assets"] is IEnumerable)
                    {
                        foreach (object item in (IEnumerable)data["assets"])
                        {
                            var asset = item as Dictionary<string, object>;
                            if (asset == null) continue;
                            string name = asset.ContainsKey("name") && asset["name"] != null ? Convert.ToString(asset["name"]).Trim() : "";
                            string url = asset.ContainsKey("browser_download_url") && asset["browser_download_url"] != null ? Convert.ToString(asset["browser_download_url"]).Trim() : "";
                            if (!string.IsNullOrEmpty(url) && name.Equals(_expectedAssetName, StringComparison.OrdinalIgnoreCase))
                            {
                                downloadUrl = url;
                                assetName = name;
                                break;
                            }
                        }
                    }

                    res.ok = true;
                    res.latestVersion = string.IsNullOrEmpty(cleanLatest) ? _currentVersion : cleanLatest;
                    res.releaseNotes = body;
                    res.downloadUrl = downloadUrl;
                    res.assetName = assetName;
                    res.htmlUrl = htmlUrl;
                    res.updateAvailable = IsNewerVersion(res.latestVersion, _currentVersion) && !string.IsNullOrEmpty(downloadUrl);
                    res.message = res.updateAvailable
                        ? ("Nueva versión disponible: v" + res.latestVersion)
                        : ("El sistema está actualizado (v" + _currentVersion + ").");
                }
            }
            catch (WebException wex)
            {
                var hresp = wex.Response as HttpWebResponse;
                if (hresp != null && hresp.StatusCode == HttpStatusCode.NotFound)
                {
                    res.ok = true;
                    res.message = "El sistema está actualizado (v" + _currentVersion + ").";
                }
                else
                {
                    res.message = "No se pudo consultar actualizaciones: " + wex.Message;
                }
            }
            catch (Exception ex)
            {
                res.message = "Error verificando actualizaciones: " + ex.Message;
            }

            _lastResult = res;
            return res;
        }

        private bool TryCheckViaWebRedirect(UpdateCheckResult res)
        {
            try
            {
                string latestUrl = "https://github.com/" + _githubRepo + "/releases/latest";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(latestUrl);
                req.Method = "HEAD";
                req.AllowAutoRedirect = false;
                req.UserAgent = "SistemaGestion/" + _currentVersion;
                req.Timeout = 10000;

                string targetUrl = null;
                try
                {
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    {
                        targetUrl = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(targetUrl) && resp.ResponseUri != null)
                            targetUrl = resp.ResponseUri.AbsoluteUri;
                    }
                }
                catch (WebException wex)
                {
                    var hresp = wex.Response as HttpWebResponse;
                    if (hresp != null)
                    {
                        int code = (int)hresp.StatusCode;
                        if (code >= 300 && code < 400)
                        {
                            targetUrl = hresp.Headers["Location"];
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(targetUrl)) return false;
                int tagIdx = targetUrl.IndexOf("/releases/tag/", StringComparison.OrdinalIgnoreCase);
                if (tagIdx < 0) return false;

                string tag = targetUrl.Substring(tagIdx + "/releases/tag/".Length).Trim();
                int qIdx = tag.IndexOfAny(new[] { '?', '#', '/' });
                if (qIdx >= 0) tag = tag.Substring(0, qIdx).Trim();
                if (string.IsNullOrEmpty(tag)) return false;

                string cleanLatest = NormalizeVersionString(tag);
                if (string.IsNullOrEmpty(cleanLatest)) return false;

                res.ok = true;
                res.latestVersion = cleanLatest;
                res.releaseNotes = "";
                res.assetName = _expectedAssetName;
                res.htmlUrl = targetUrl;
                res.downloadUrl = "https://github.com/" + _githubRepo + "/releases/download/" + tag + "/" + _expectedAssetName;
                res.updateAvailable = IsNewerVersion(res.latestVersion, _currentVersion);
                res.message = res.updateAvailable
                    ? ("Nueva versión disponible: v" + res.latestVersion)
                    : ("El sistema está actualizado (v" + _currentVersion + ").");
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool TryCheckViaRawConfig(UpdateCheckResult res)
        {
            try
            {
                string rawUrl = "https://raw.githubusercontent.com/" + _githubRepo + "/master/modules.json";
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(rawUrl);
                req.Method = "GET";
                req.UserAgent = "SistemaGestion/" + _currentVersion;
                req.Timeout = 10000;

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var data = _json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    if (data == null || !data.ContainsKey("version") || data["version"] == null) return false;
                    string ver = NormalizeVersionString(Convert.ToString(data["version"]));
                    if (string.IsNullOrEmpty(ver)) return false;
                    string tag = "v" + ver;

                    res.ok = true;
                    res.latestVersion = ver;
                    res.releaseNotes = "";
                    res.assetName = _expectedAssetName;
                    res.htmlUrl = "https://github.com/" + _githubRepo + "/releases/tag/" + tag;
                    res.downloadUrl = "https://github.com/" + _githubRepo + "/releases/download/" + tag + "/" + _expectedAssetName;
                    res.updateAvailable = IsNewerVersion(res.latestVersion, _currentVersion);
                    res.message = res.updateAvailable
                        ? ("Nueva versión disponible: v" + res.latestVersion)
                        : ("El sistema está actualizado (v" + _currentVersion + ").");
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        public string DownloadAndInstallUpdate(Action onBeforeExit)
        {
            if (_isUpdating) return "Actualización en curso...";
            var info = _lastResult ?? CheckForUpdates();
            if (info == null || !info.updateAvailable || string.IsNullOrEmpty(info.downloadUrl))
            {
                return "No hay actualizaciones pendientes para instalar.";
            }

            _isUpdating = true;
            try
            {
                string tempDir = Path.Combine(Path.GetTempPath(), _tempFolderName);
                Directory.CreateDirectory(tempDir);
                string fileName = string.IsNullOrWhiteSpace(info.assetName) ? _expectedAssetName : info.assetName;
                string destPath = Path.Combine(tempDir, fileName);
                if (File.Exists(destPath))
                {
                    try { File.Delete(destPath); } catch { }
                }

                SuiteLog.Write("Descargando actualización v" + info.latestVersion + " desde " + info.downloadUrl);
                using (WebClient wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "PanelAdministrativoUnificado/" + _currentVersion);
                    wc.DownloadFile(info.downloadUrl, destPath);
                }

                if (!File.Exists(destPath) || new FileInfo(destPath).Length < 50000)
                {
                    _isUpdating = false;
                    return "El archivo descargado está incompleto. Intente nuevamente.";
                }

                SuiteLog.Write("Ejecutando actualizador silencioso: " + destPath);
                Process.Start(new ProcessStartInfo
                {
                    FileName = destPath,
                    Arguments = "--silent-update",
                    UseShellExecute = true
                });

                if (onBeforeExit != null) onBeforeExit();
                return "Actualizando a v" + info.latestVersion + "...";
            }
            catch (Exception ex)
            {
                _isUpdating = false;
                SuiteLog.Write("Error descargando actualización: " + ex.Message);
                return "Error al descargar la actualización: " + ex.Message;
            }
        }

        private static string NormalizeVersionString(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            return s.Trim();
        }

        private static bool IsNewerVersion(string latestStr, string currentStr)
        {
            try
            {
                Version latest = ParseSafeVersion(latestStr);
                Version current = ParseSafeVersion(currentStr);
                return latest > current;
            }
            catch
            {
                return false;
            }
        }

        private static Version ParseSafeVersion(string s)
        {
            string clean = NormalizeVersionString(s);
            string[] parts = clean.Split('.');
            int major = parts.Length > 0 ? SafeInt(parts[0]) : 0;
            int minor = parts.Length > 1 ? SafeInt(parts[1]) : 0;
            int build = parts.Length > 2 ? SafeInt(parts[2]) : 0;
            int rev = parts.Length > 3 ? SafeInt(parts[3]) : 0;
            return new Version(major, minor, build, rev);
        }

        private static int SafeInt(string s)
        {
            int n;
            return int.TryParse(s, out n) ? n : 0;
        }
    }
}
