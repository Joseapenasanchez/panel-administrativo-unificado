using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace PanelAdministrativoUnificado
{
    /// <summary>
    /// Servidor HTTP local aislado para módulos web estáticos (ej. Frigorífico Cuentas y futuros módulos 4+).
    /// Cada módulo corre en su propio puerto 127.0.0.1 para aislar completamente localStorage, cookies y sesiones.
    /// </summary>
    public class StaticModuleServer
    {
        private readonly string _moduleId;
        private readonly string _webDir;
        private readonly int _port;
        private TcpListener _listener;
        private volatile bool _running;

        public int Port { get { return _port; } }
        public string ModuleId { get { return _moduleId; } }
        public bool IsRunning { get { return _running; } }

        public StaticModuleServer(string moduleId, string webDir, int port)
        {
            _moduleId = moduleId;
            _webDir = Path.GetFullPath(webDir);
            _port = port;
        }

        public void Start()
        {
            if (_running) return;
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
                _running = true;

                Thread t = new Thread(ServerLoop) { IsBackground = true };
                t.Start();
                SuiteLog.Write("StaticModuleServer [" + _moduleId + "] listening on 127.0.0.1:" + _port);
            }
            catch (Exception ex)
            {
                SuiteLog.Write("StaticModuleServer [" + _moduleId + "] start error: " + ex.Message);
            }
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }

        private void ServerLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 15000;
                    using (NetworkStream ns = client.GetStream())
                    {
                        byte[] headerBuf = ReadUntilDoubleCrlf(ns);
                        if (headerBuf == null || headerBuf.Length == 0) return;

                        string headerText = Encoding.UTF8.GetString(headerBuf);
                        string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                        if (lines.Length == 0) return;
                        string[] reqLine = lines[0].Split(' ');
                        if (reqLine.Length < 2) return;

                        string method = reqLine[0].ToUpperInvariant();
                        string rawUrl = reqLine[1];
                        int qIdx = rawUrl.IndexOf('?');
                        string path = qIdx >= 0 ? rawUrl.Substring(0, qIdx) : rawUrl;
                        path = Uri.UnescapeDataString(path);

                        string reqOrigin = "";
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int colon = lines[i].IndexOf(':');
                            if (colon > 0)
                            {
                                string k = lines[i].Substring(0, colon).Trim();
                                if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                                    reqOrigin = lines[i].Substring(colon + 1).Trim();
                            }
                        }

                        if (method == "OPTIONS")
                        {
                            SendResponse(ns, 204, "No Content", "text/plain", new byte[0], reqOrigin);
                            return;
                        }

                        if (path == "/__health")
                        {
                            byte[] ok = Encoding.UTF8.GetBytes("{\"ok\":true,\"module\":\"" + _moduleId + "\",\"port\":" + _port + "}");
                            SendResponse(ns, 200, "OK", "application/json; charset=utf-8", ok, reqOrigin);
                            return;
                        }

                        string relPath = path.TrimStart('/');
                        if (string.IsNullOrEmpty(relPath)) relPath = "index.html";
                        relPath = relPath.Replace('/', Path.DirectorySeparatorChar);
                        string fullPath = Path.GetFullPath(Path.Combine(_webDir, relPath));

                        if (!fullPath.StartsWith(_webDir, StringComparison.OrdinalIgnoreCase))
                        {
                            SendResponse(ns, 403, "Forbidden", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Forbidden"), reqOrigin);
                            return;
                        }

                        if (!File.Exists(fullPath))
                        {
                            // SPA fallback solo si no tiene extensión de archivo
                            if (string.IsNullOrEmpty(Path.GetExtension(relPath)))
                            {
                                string spaIndex = Path.Combine(_webDir, "index.html");
                                if (File.Exists(spaIndex))
                                {
                                    fullPath = spaIndex;
                                }
                            }
                        }

                        if (!File.Exists(fullPath))
                        {
                            SendResponse(ns, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("Not Found"), reqOrigin);
                            return;
                        }

                        byte[] fileBytes = File.ReadAllBytes(fullPath);
                        SendResponse(ns, 200, "OK", GetMimeType(fullPath), fileBytes, reqOrigin);
                    }
                }
                catch { }
            }
        }

        public static byte[] ReadUntilDoubleCrlf(NetworkStream ns)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                int prev1 = 0, prev2 = 0, prev3 = 0;
                while (ms.Length < 65536)
                {
                    int b = ns.ReadByte();
                    if (b == -1) break;
                    ms.WriteByte((byte)b);
                    if (prev3 == '\r' && prev2 == '\n' && prev1 == '\r' && b == '\n') break;
                    prev3 = prev2;
                    prev2 = prev1;
                    prev1 = b;
                }
                return ms.ToArray();
            }
        }

        public static bool IsAllowedLocalOrigin(string origin)
        {
            if (string.IsNullOrWhiteSpace(origin)) return false;
            string o = origin.Trim();
            return o.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                || o.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o, "http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o, "http://localhost", StringComparison.OrdinalIgnoreCase);
        }

        public static void SendResponse(NetworkStream ns, int code, string reason, string contentType, byte[] body, string requestOrigin = null)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("HTTP/1.1 {0} {1}\r\n", code, reason);
            sb.AppendFormat("Content-Type: {0}\r\n", contentType);
            sb.AppendFormat("Content-Length: {0}\r\n", body.Length);
            if (IsAllowedLocalOrigin(requestOrigin))
            {
                sb.AppendFormat("Access-Control-Allow-Origin: {0}\r\n", requestOrigin.Trim());
                sb.Append("Vary: Origin\r\n");
            }
            sb.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: no-store, no-cache, must-revalidate\r\n");
            sb.Append("Pragma: no-cache\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(head, 0, head.Length);
            if (body.Length > 0) ns.Write(body, 0, body.Length);
            ns.Flush();
        }

        public static string GetMimeType(string filePath)
        {
            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".htm": return "text/html; charset=utf-8";
                case ".js":
                case ".mjs": return "application/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".webp": return "image/webp";
                case ".gif": return "image/gif";
                case ".svg": return "image/svg+xml";
                case ".ico": return "image/x-icon";
                case ".woff": return "font/woff";
                case ".woff2": return "font/woff2";
                case ".ttf": return "font/ttf";
                case ".wasm": return "application/wasm";
                default: return "application/octet-stream";
            }
        }
    }
}
