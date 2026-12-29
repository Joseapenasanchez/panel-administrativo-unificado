using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml;

namespace SistemaVentasPos
{
    /// <summary>
    /// Cliente REAL de Web Services ARCA (ex-AFIP): WSAA (LoginCms) + WSFEv1 (FEDummy, FEParamGetPtosVenta,
    /// FECompUltimoAutorizado, FECAESolicitar) + almacenamiento cifrado en nube/caché local de certificados (.crt/.key o .pfx).
    /// 100% C# 5 (.NET Framework 4.0) sin dependencias externas (usa System.Security.dll nativo).
    /// </summary>
    public static class ArcaWsClient
    {
        private const string WsaaHomoUrl = "https://wsaahomo.afip.gov.ar/ws/services/LoginCms";
        private const string WsaaProdUrl = "https://wsaa.afip.gov.ar/ws/services/LoginCms";
        private const string WsfeHomoUrl = "https://wswhomo.afip.gov.ar/wsfev1/service.asmx";
        private const string WsfeProdUrl = "https://servicios1.afip.gov.ar/wsfev1/service.asmx";

        // Derivación de clave AES-256 + HMAC-SHA256 para cifrar certificados en tránsito/nube (pos_config_general)
        private const string CertVaultSeed = "Mignani#ARCA-Vault-2026!poapdyxqowccorwlenkn";

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 20 * 1024 * 1024 };
        private static readonly object TaCacheLock = new object();

        public class ArcaCertBundleItem
        {
            public string razonSocialId { get; set; }
            public string tipo { get; set; } // "PEM" o "PFX"
            public string certFileName { get; set; }
            public string keyFileName { get; set; }
            public string certPem { get; set; }
            public string keyPem { get; set; }
            public string pfxBase64 { get; set; }
            public string pfxPassword { get; set; }
            public string subject { get; set; }
            public string notBefore { get; set; }
            public string notAfter { get; set; }
            public string thumbprint { get; set; }
            public string updatedAt { get; set; }
        }

        public class ArcaTicketAcceso
        {
            public string token { get; set; }
            public string sign { get; set; }
            public string expirationIso { get; set; }
            public string modo { get; set; }
            public string razonSocialId { get; set; }
        }

        public class ArcaCaeResponse
        {
            public bool ok { get; set; }
            public bool networkError { get; set; }
            public string error { get; set; }
            public string cae { get; set; }
            public string vtoCae { get; set; }      // dd/MM/yyyy
            public string vtoCaeRaw { get; set; }   // yyyyMMdd
            public int nroFiscal { get; set; }
            public int puntoVenta { get; set; }
            public int cbteTipo { get; set; }
            public string letra { get; set; }
            public string qrUrl { get; set; }
            public string observaciones { get; set; }
        }

        // ==================== DIRECTORIO LOCAL DE CACHÉ DE CERTIFICADOS ====================
        public static string GetLocalCertsDir(string appDataDir)
        {
            string root = !string.IsNullOrWhiteSpace(appDataDir)
                ? appDataDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SistemaVentasMignani");
            string dir = Path.Combine(root, "arca_certs");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string GetLocalCertFilePath(string appDataDir, string rsId)
        {
            string safeId = Regex.Replace(rsId ?? "default", "[^A-Za-z0-9_-]", "_");
            return Path.Combine(GetLocalCertsDir(appDataDir), "cert_" + safeId + ".enc");
        }

        private static string GetLocalTaFilePath(string appDataDir, string rsId, string modo)
        {
            string safeId = Regex.Replace(rsId ?? "default", "[^A-Za-z0-9_-]", "_");
            string safeMode = Regex.Replace((modo ?? "HOMOLOGACION").ToUpperInvariant(), "[^A-Z0-9_]", "_");
            return Path.Combine(GetLocalCertsDir(appDataDir), "ta_" + safeId + "_" + safeMode + ".json");
        }

        // ==================== CIFRADO AES-256 + HMAC PARA ALMACENAMIENTO SEGURO ====================
        private static void DeriveKeys(out byte[] aesKey, out byte[] hmacKey)
        {
            using (var sha = SHA256.Create())
            {
                aesKey = sha.ComputeHash(Encoding.UTF8.GetBytes(CertVaultSeed + "|AES"));
                hmacKey = sha.ComputeHash(Encoding.UTF8.GetBytes(CertVaultSeed + "|HMAC"));
            }
        }

        public static string EncryptString(string plainText)
        {
            if (plainText == null) plainText = "";
            byte[] aesKey, hmacKey;
            DeriveKeys(out aesKey, out hmacKey);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            byte[] iv = new byte[16];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(iv);

            byte[] cipherBytes;
            using (var aes = new AesManaged())
            {
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = iv;
                using (var ms = new MemoryStream())
                using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(plainBytes, 0, plainBytes.Length);
                    cs.FlushFinalBlock();
                    cipherBytes = ms.ToArray();
                }
            }

            byte[] ivAndCipher = new byte[iv.Length + cipherBytes.Length];
            Buffer.BlockCopy(iv, 0, ivAndCipher, 0, iv.Length);
            Buffer.BlockCopy(cipherBytes, 0, ivAndCipher, iv.Length, cipherBytes.Length);

            byte[] mac;
            using (var hmac = new HMACSHA256(hmacKey))
                mac = hmac.ComputeHash(ivAndCipher);

            byte[] finalBuf = new byte[mac.Length + ivAndCipher.Length];
            Buffer.BlockCopy(mac, 0, finalBuf, 0, mac.Length);
            Buffer.BlockCopy(ivAndCipher, 0, finalBuf, mac.Length, ivAndCipher.Length);
            return "ENC1:" + Convert.ToBase64String(finalBuf);
        }

        public static string DecryptString(string encrypted)
        {
            if (string.IsNullOrWhiteSpace(encrypted)) return "";
            if (!encrypted.StartsWith("ENC1:", StringComparison.Ordinal)) return "";
            byte[] raw = Convert.FromBase64String(encrypted.Substring(5));
            if (raw.Length < 32 + 16 + 16) return "";

            byte[] aesKey, hmacKey;
            DeriveKeys(out aesKey, out hmacKey);

            byte[] mac = new byte[32];
            Buffer.BlockCopy(raw, 0, mac, 0, 32);
            byte[] ivAndCipher = new byte[raw.Length - 32];
            Buffer.BlockCopy(raw, 32, ivAndCipher, 0, ivAndCipher.Length);

            byte[] expectedMac;
            using (var hmac = new HMACSHA256(hmacKey))
                expectedMac = hmac.ComputeHash(ivAndCipher);

            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= mac[i] ^ expectedMac[i];
            if (diff != 0) throw new CryptographicException("Integridad de certificado inválida.");

            byte[] iv = new byte[16];
            Buffer.BlockCopy(ivAndCipher, 0, iv, 0, 16);
            byte[] cipherBytes = new byte[ivAndCipher.Length - 16];
            Buffer.BlockCopy(ivAndCipher, 16, cipherBytes, 0, cipherBytes.Length);

            using (var aes = new AesManaged())
            {
                aes.KeySize = 256;
                aes.BlockSize = 128;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = aesKey;
                aes.IV = iv;
                using (var ms = new MemoryStream())
                using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(cipherBytes, 0, cipherBytes.Length);
                    cs.FlushFinalBlock();
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        // ==================== GUARDAR Y LEER CERTIFICADOS (LOCAL + NUBE) ====================
        public static void SaveLocalCertBundle(string appDataDir, ArcaCertBundleItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.razonSocialId)) return;
            string json = Json.Serialize(item);
            string enc = EncryptString(json);
            File.WriteAllText(GetLocalCertFilePath(appDataDir, item.razonSocialId), enc, Encoding.UTF8);
        }

        public static void SaveLocalCertEncryptedBlob(string appDataDir, string rsId, string encBlob)
        {
            if (string.IsNullOrWhiteSpace(rsId) || string.IsNullOrWhiteSpace(encBlob)) return;
            File.WriteAllText(GetLocalCertFilePath(appDataDir, rsId), encBlob, Encoding.UTF8);
        }

        public static string ReadLocalCertEncryptedBlob(string appDataDir, string rsId)
        {
            string p = GetLocalCertFilePath(appDataDir, rsId);
            if (!File.Exists(p)) return "";
            try { return File.ReadAllText(p, Encoding.UTF8).Trim(); } catch { return ""; }
        }

        public static ArcaCertBundleItem LoadLocalCertBundle(string appDataDir, string rsId)
        {
            string enc = ReadLocalCertEncryptedBlob(appDataDir, rsId);
            if (string.IsNullOrWhiteSpace(enc)) return null;
            try
            {
                string plain = DecryptString(enc);
                if (string.IsNullOrWhiteSpace(plain)) return null;
                return Json.Deserialize<ArcaCertBundleItem>(plain);
            }
            catch { return null; }
        }

        public static Dictionary<string, object> ExportAllLocalCertBlobsForCloud(string appDataDir)
        {
            var map = new Dictionary<string, object>();
            try
            {
                string dir = GetLocalCertsDir(appDataDir);
                foreach (string f in Directory.GetFiles(dir, "cert_*.enc"))
                {
                    string fn = Path.GetFileNameWithoutExtension(f);
                    if (!fn.StartsWith("cert_", StringComparison.OrdinalIgnoreCase)) continue;
                    string rsId = fn.Substring(5);
                    string content = File.ReadAllText(f, Encoding.UTF8).Trim();
                    if (!string.IsNullOrWhiteSpace(rsId) && content.StartsWith("ENC1:", StringComparison.Ordinal))
                        map[rsId] = content;
                }
            }
            catch { }
            return map;
        }

        public static void ImportCloudCertBlobsToLocal(string appDataDir, Dictionary<string, object> cloudMap)
        {
            if (cloudMap == null) return;
            foreach (var kv in cloudMap)
            {
                string rsId = (kv.Key ?? "").Trim();
                string enc = kv.Value != null ? Convert.ToString(kv.Value).Trim() : "";
                if (!string.IsNullOrEmpty(rsId) && enc.StartsWith("ENC1:", StringComparison.Ordinal))
                {
                    try { SaveLocalCertEncryptedBlob(appDataDir, rsId, enc); } catch { }
                }
            }
        }

        public static void DeleteLocalCertAndTa(string appDataDir, string rsId)
        {
            try
            {
                string p = GetLocalCertFilePath(appDataDir, rsId);
                if (File.Exists(p)) File.Delete(p);
                string dir = GetLocalCertsDir(appDataDir);
                string safeId = Regex.Replace(rsId ?? "default", "[^A-Za-z0-9_-]", "_");
                foreach (string f in Directory.GetFiles(dir, "ta_" + safeId + "_*.json"))
                    try { File.Delete(f); } catch { }
            }
            catch { }
        }

        public static bool HasUsableCertificate(string appDataDir, Dictionary<string, object> rsCfg)
        {
            if (rsCfg == null) return false;
            string rsId = SharedLocalDatabase.Str(rsCfg, "id", "");
            if (!string.IsNullOrEmpty(rsId) && File.Exists(GetLocalCertFilePath(appDataDir, rsId)))
                return true;
            string certPath = SharedLocalDatabase.Str(rsCfg, "certificadoRuta", "").Trim();
            string keyPath = SharedLocalDatabase.Str(rsCfg, "clavePrivadaRuta", "").Trim();
            if (!string.IsNullOrEmpty(certPath) && File.Exists(certPath))
            {
                if (certPath.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || certPath.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrEmpty(keyPath) && File.Exists(keyPath))
                    return true;
            }
            return false;
        }

        // ==================== PARSEO X509 + RSA PEM (PKCS#1 & PKCS#8) EN C# 5 ====================
        public static X509Certificate2 LoadX509Certificate(string appDataDir, Dictionary<string, object> rsCfg, out string sourceDesc)
        {
            sourceDesc = "";
            string rsId = SharedLocalDatabase.Str(rsCfg, "id", "");

            // 1. Intentar desde bóveda cifrada local (sincronizada desde nube)
            if (!string.IsNullOrEmpty(rsId))
            {
                var bundle = LoadLocalCertBundle(appDataDir, rsId);
                if (bundle != null)
                {
                    if (string.Equals(bundle.tipo, "PFX", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(bundle.pfxBase64))
                    {
                        sourceDesc = "PFX en caché local/nube (" + (bundle.certFileName ?? "certificado.pfx") + ")";
                        byte[] pfxBytes = Convert.FromBase64String(bundle.pfxBase64);
                        return new X509Certificate2(pfxBytes, bundle.pfxPassword ?? "", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                    }
                    if (!string.IsNullOrWhiteSpace(bundle.certPem) && !string.IsNullOrWhiteSpace(bundle.keyPem))
                    {
                        sourceDesc = "CRT+KEY en caché local/nube (" + (bundle.certFileName ?? "cert.crt") + ")";
                        return BuildCertFromPemStrings(bundle.certPem, bundle.keyPem);
                    }
                }
            }

            // 2. Respaldo: archivos físicos configurados por ruta en disco
            string certPath = SharedLocalDatabase.Str(rsCfg, "certificadoRuta", "").Trim();
            string keyPath = SharedLocalDatabase.Str(rsCfg, "clavePrivadaRuta", "").Trim();
            if (!string.IsNullOrEmpty(certPath) && File.Exists(certPath))
            {
                if (certPath.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) || certPath.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
                {
                    sourceDesc = "PFX local en disco (" + Path.GetFileName(certPath) + ")";
                    string pass = SharedLocalDatabase.Str(rsCfg, "pfxPassword", "");
                    return new X509Certificate2(File.ReadAllBytes(certPath), pass, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                }
                if (!string.IsNullOrEmpty(keyPath) && File.Exists(keyPath))
                {
                    sourceDesc = "CRT+KEY local en disco (" + Path.GetFileName(certPath) + ")";
                    return BuildCertFromPemStrings(File.ReadAllText(certPath, Encoding.UTF8), File.ReadAllText(keyPath, Encoding.UTF8));
                }
            }

            throw new FileNotFoundException("No se encontró el certificado (.crt + .key o .pfx) cargado para esta razón social.");
        }

        public static X509Certificate2 BuildCertFromPemStrings(string certPem, string keyPem)
        {
            if (string.IsNullOrWhiteSpace(certPem)) throw new ArgumentException("El certificado (.crt/.pem) está vacío.");
            if (string.IsNullOrWhiteSpace(keyPem)) throw new ArgumentException("La clave privada (.key/.pem) está vacía.");

            byte[] certDer = ExtractPemBytes(certPem, "CERTIFICATE");
            if (certDer == null || certDer.Length == 0)
            {
                // Por si viene en DER codificado directo en base64 sin encabezados PEM
                certDer = Encoding.UTF8.GetBytes(certPem.Trim());
            }

            X509Certificate2 cert = new X509Certificate2(certDer);
            RSAParameters rsaParams = ParseRsaPrivateKeyPem(keyPem);

            // Verificar que la clave privada coincide con la pública del certificado
            var pubRsa = cert.PublicKey.Key as RSACryptoServiceProvider;
            if (pubRsa != null)
            {
                RSAParameters pubParams = pubRsa.ExportParameters(false);
                if (!BytesEqual(pubParams.Modulus, rsaParams.Modulus))
                    throw new CryptographicException("La clave privada (.key) NO corresponde al certificado (.crt) cargado.");
            }

            // En .NET 4.0, SignedCms (Win32 CryptAcquireCertificatePrivateKey) requiere que la clave RSA
            // esté asociada a un contenedor CAPI válido (PROV_RSA_AES = 24, AT_KEYEXCHANGE = 1) y luego
            // re-importada vía PFX en memoria para que cert.PrivateKey tenga su KeyProvInfo íntegro.
            var csp = new CspParameters(24)
            {
                KeyContainerName = "MignaniArcaTmp_" + Guid.NewGuid().ToString("N"),
                KeyNumber = (int)KeyNumber.Exchange,
                Flags = CspProviderFlags.NoPrompt
            };
            using (var rsa = new RSACryptoServiceProvider(csp))
            {
                try
                {
                    rsa.PersistKeyInCsp = true;
                    rsa.ImportParameters(rsaParams);
                    cert.PrivateKey = rsa;
                    string tmpPass = Guid.NewGuid().ToString("N");
                    byte[] pfxBytes = cert.Export(X509ContentType.Pfx, tmpPass);
                    cert.Dispose();
                    return new X509Certificate2(pfxBytes, tmpPass, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                }
                finally
                {
                    try { rsa.PersistKeyInCsp = false; rsa.Clear(); } catch { }
                }
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static byte[] ExtractPemBytes(string pem, string label)
        {
            string pattern = "-----BEGIN " + Regex.Escape(label) + "-----([\\s\\S]*?)-----END " + Regex.Escape(label) + "-----";
            Match m = Regex.Match(pem ?? "", pattern, RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string b64 = Regex.Replace(m.Groups[1].Value, "\\s+", "");
            return Convert.FromBase64String(b64);
        }

        private static RSAParameters ParseRsaPrivateKeyPem(string pem)
        {
            if (pem.IndexOf("ENCRYPTED PRIVATE KEY", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new NotSupportedException("La clave privada está cifrada con contraseña. Desencripte la .key o suba un archivo .pfx con contraseña.");

            byte[] pkcs1 = ExtractPemBytes(pem, "RSA PRIVATE KEY");
            if (pkcs1 != null) return DecodePkcs1RsaPrivateKey(pkcs1);

            byte[] pkcs8 = ExtractPemBytes(pem, "PRIVATE KEY");
            if (pkcs8 != null) return DecodePkcs8RsaPrivateKey(pkcs8);

            throw new FormatException("Formato de clave privada no reconocido. Debe ser PEM (BEGIN RSA PRIVATE KEY o BEGIN PRIVATE KEY).");
        }

        private static RSAParameters DecodePkcs8RsaPrivateKey(byte[] der)
        {
            int pos = 0;
            ReadAsn1TagAndLen(der, ref pos, 0x30); // SEQUENCE
            ReadAsn1Integer(der, ref pos);         // version
            // AlgorithmIdentifier SEQUENCE
            int algLen = ReadAsn1TagAndLen(der, ref pos, 0x30);
            pos += algLen;
            // privateKey OCTET STRING
            int octLen = ReadAsn1TagAndLen(der, ref pos, 0x04);
            byte[] inner = new byte[octLen];
            Buffer.BlockCopy(der, pos, inner, 0, octLen);
            return DecodePkcs1RsaPrivateKey(inner);
        }

        private static RSAParameters DecodePkcs1RsaPrivateKey(byte[] der)
        {
            int pos = 0;
            ReadAsn1TagAndLen(der, ref pos, 0x30); // SEQUENCE
            ReadAsn1Integer(der, ref pos);         // version (0)
            byte[] mod = TrimLeadingZero(ReadAsn1Integer(der, ref pos));
            byte[] exp = TrimLeadingZero(ReadAsn1Integer(der, ref pos));
            int modLen = mod.Length;
            int halfLen = (modLen + 1) / 2;

            byte[] d = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), modLen);
            byte[] p = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), halfLen);
            byte[] q = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), halfLen);
            byte[] dp = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), halfLen);
            byte[] dq = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), halfLen);
            byte[] iq = PadToLength(TrimLeadingZero(ReadAsn1Integer(der, ref pos)), halfLen);

            return new RSAParameters
            {
                Modulus = mod,
                Exponent = exp,
                D = d,
                P = p,
                Q = q,
                DP = dp,
                DQ = dq,
                InverseQ = iq
            };
        }

        private static int ReadAsn1TagAndLen(byte[] buf, ref int pos, byte expectedTag)
        {
            if (pos >= buf.Length || buf[pos] != expectedTag)
                throw new FormatException("Estructura ASN.1 inesperada al leer clave privada RSA.");
            pos++;
            int b = buf[pos++];
            if ((b & 0x80) == 0) return b;
            int numBytes = b & 0x7F;
            int len = 0;
            for (int i = 0; i < numBytes; i++) len = (len << 8) | buf[pos++];
            return len;
        }

        private static byte[] ReadAsn1Integer(byte[] buf, ref int pos)
        {
            int len = ReadAsn1TagAndLen(buf, ref pos, 0x02);
            byte[] val = new byte[len];
            Buffer.BlockCopy(buf, pos, val, 0, len);
            pos += len;
            return val;
        }

        private static byte[] TrimLeadingZero(byte[] data)
        {
            int i = 0;
            while (i < data.Length - 1 && data[i] == 0x00) i++;
            if (i == 0) return data;
            byte[] res = new byte[data.Length - i];
            Buffer.BlockCopy(data, i, res, 0, res.Length);
            return res;
        }

        private static byte[] PadToLength(byte[] data, int targetLen)
        {
            if (data.Length == targetLen) return data;
            if (data.Length > targetLen)
            {
                byte[] cut = new byte[targetLen];
                Buffer.BlockCopy(data, data.Length - targetLen, cut, 0, targetLen);
                return cut;
            }
            byte[] res = new byte[targetLen];
            Buffer.BlockCopy(data, 0, res, targetLen - data.Length, data.Length);
            return res;
        }

        // ==================== SOAP HTTP HELPER ====================
        private static string PostSoapXml(string url, string soapAction, string soapEnvelope, int timeoutMs)
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072; } catch { }
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "text/xml; charset=utf-8";
            req.Headers.Add("SOAPAction", "\"" + (soapAction ?? "") + "\"");
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "SistemaVentasMignani/4.0";

            byte[] data = Encoding.UTF8.GetBytes(soapEnvelope);
            req.ContentLength = data.Length;
            using (var st = req.GetRequestStream()) st.Write(data, 0, data.Length);

            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException wex)
            {
                if (wex.Response != null)
                {
                    using (var sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                    {
                        string errXml = sr.ReadToEnd();
                        string fault = ExtractSoapFault(errXml);
                        if (!string.IsNullOrWhiteSpace(fault))
                        {
                            string hint = "";
                            if (fault.IndexOf("Computador no autorizado", StringComparison.OrdinalIgnoreCase) >= 0)
                                hint = " (Debe asociar este certificado al WebService 'Facturación Electrónica / wsfe' desde Administrador de Relaciones de Clave Fiscal en arca.gob.ar)";
                            else if (fault.IndexOf("alreadyAuthenticated", StringComparison.OrdinalIgnoreCase) >= 0)
                                hint = " (ARCA ya emitió un Ticket de Acceso reciente; espere 2 minutos o reintente)";
                            throw new InvalidOperationException("ARCA respondió: " + fault + hint);
                        }
                    }
                }
                throw;
            }
        }

        private static string ExtractSoapFault(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml)) return "";
            try
            {
                var doc = new XmlDocument();
                doc.LoadXml(xml);
                var nodes = doc.GetElementsByTagName("faultstring");
                if (nodes.Count > 0) return nodes[0].InnerText.Trim();
            }
            catch { }
            return "";
        }

        private static string FirstXmlText(XmlDocument doc, string localName)
        {
            var nodes = doc.GetElementsByTagName(localName);
            if (nodes != null && nodes.Count > 0) return (nodes[0].InnerText ?? "").Trim();
            return "";
        }

        // ==================== WSAA: TICKET DE ACCESO (LoginCms) ====================
        public static ArcaTicketAcceso GetOrObtainTicketAcceso(string appDataDir, Dictionary<string, object> rsCfg, bool forceRefresh)
        {
            string rsId = SharedLocalDatabase.Str(rsCfg, "id", "default");
            string modo = SharedLocalDatabase.Str(rsCfg, "modo", "HOMOLOGACION").Trim().ToUpperInvariant();
            if (modo != "PRODUCCION") modo = "HOMOLOGACION";

            lock (TaCacheLock)
            {
                string taPath = GetLocalTaFilePath(appDataDir, rsId, modo);
                if (!forceRefresh && File.Exists(taPath))
                {
                    try
                    {
                        var cached = Json.Deserialize<ArcaTicketAcceso>(File.ReadAllText(taPath, Encoding.UTF8));
                        DateTime expUtc;
                        if (cached != null && !string.IsNullOrEmpty(cached.token) && !string.IsNullOrEmpty(cached.sign)
                            && DateTime.TryParse(cached.expirationIso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out expUtc)
                            && expUtc > DateTime.UtcNow.AddMinutes(10))
                        {
                            return cached;
                        }
                    }
                    catch { }
                }

                string srcDesc;
                using (X509Certificate2 cert = LoadX509Certificate(appDataDir, rsCfg, out srcDesc))
                {
                    if (DateTime.Now > cert.NotAfter)
                        throw new InvalidOperationException("El certificado ARCA está vencido desde el " + cert.NotAfter.ToString("dd/MM/yyyy") + ".");

                    long uniqueId = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                    string genTime = DateTime.UtcNow.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                    string expTime = DateTime.UtcNow.AddHours(12).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

                    string traXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                        + "<loginTicketRequest version=\"1.0\">"
                        + "<header>"
                        + "<uniqueId>" + uniqueId + "</uniqueId>"
                        + "<generationTime>" + genTime + "</generationTime>"
                        + "<expirationTime>" + expTime + "</expirationTime>"
                        + "</header>"
                        + "<service>wsfe</service>"
                        + "</loginTicketRequest>";

                    byte[] msgBytes = Encoding.UTF8.GetBytes(traXml);
                    ContentInfo contentInfo = new ContentInfo(msgBytes);
                    SignedCms signedCms = new SignedCms(contentInfo, false);
                    CmsSigner signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert);
                    signer.IncludeOption = X509IncludeOption.EndCertOnly;
                    signedCms.ComputeSignature(signer);
                    string cmsBase64 = Convert.ToBase64String(signedCms.Encode());

                    string soap = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                        + "<soapenv:Envelope xmlns:soapenv=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:wsaa=\"http://wsaa.view.sua.dvadac.desein.afip.gov\">"
                        + "<soapenv:Header/>"
                        + "<soapenv:Body>"
                        + "<wsaa:loginCms><wsaa:in0>" + cmsBase64 + "</wsaa:in0></wsaa:loginCms>"
                        + "</soapenv:Body></soapenv:Envelope>";

                    string wsaaUrl = (modo == "PRODUCCION") ? WsaaProdUrl : WsaaHomoUrl;
                    string respXml = PostSoapXml(wsaaUrl, "", soap, 15000);

                    var outerDoc = new XmlDocument();
                    outerDoc.LoadXml(respXml);
                    string innerXml = FirstXmlText(outerDoc, "loginCmsReturn");
                    if (string.IsNullOrWhiteSpace(innerXml))
                        throw new InvalidOperationException("WSAA devolvió una respuesta vacía sin Ticket de Acceso.");

                    var innerDoc = new XmlDocument();
                    innerDoc.LoadXml(innerXml);
                    string token = FirstXmlText(innerDoc, "token");
                    string sign = FirstXmlText(innerDoc, "sign");
                    string exp = FirstXmlText(innerDoc, "expirationTime");
                    if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(sign))
                        throw new InvalidOperationException("WSAA no devolvió token/sign válidos.");

                    var ta = new ArcaTicketAcceso
                    {
                        token = token,
                        sign = sign,
                        expirationIso = exp,
                        modo = modo,
                        razonSocialId = rsId
                    };
                    try { File.WriteAllText(taPath, Json.Serialize(ta), Encoding.UTF8); } catch { }
                    return ta;
                }
            }
        }

        // ==================== WSFEv1: FEDummy ====================
        public static Dictionary<string, object> CallFeDummy(string modo)
        {
            string url = string.Equals(modo, "PRODUCCION", StringComparison.OrdinalIgnoreCase) ? WsfeProdUrl : WsfeHomoUrl;
            string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<soap:Envelope xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                + "<soap:Body><FEDummy xmlns=\"http://ar.gov.afip.dif.FEV1/\" /></soap:Body></soap:Envelope>";
            string resp = PostSoapXml(url, "http://ar.gov.afip.dif.FEV1/FEDummy", soap, 10000);
            var doc = new XmlDocument();
            doc.LoadXml(resp);
            string app = FirstXmlText(doc, "AppServer");
            string db = FirstXmlText(doc, "DbServer");
            string auth = FirstXmlText(doc, "AuthServer");
            var r = new Dictionary<string, object>();
            r["ok"] = string.Equals(app, "OK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(db, "OK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(auth, "OK", StringComparison.OrdinalIgnoreCase);
            r["appServer"] = app;
            r["dbServer"] = db;
            r["authServer"] = auth;
            return r;
        }

        // ==================== WSFEv1: FEParamGetPtosVenta ====================
        public static List<Dictionary<string, object>> CallFeParamGetPtosVenta(string modo, ArcaTicketAcceso ta, long cuitEmisor)
        {
            string url = string.Equals(modo, "PRODUCCION", StringComparison.OrdinalIgnoreCase) ? WsfeProdUrl : WsfeHomoUrl;
            string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<soap:Envelope xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                + "<soap:Body><FEParamGetPtosVenta xmlns=\"http://ar.gov.afip.dif.FEV1/\">"
                + "<Auth><Token>" + SecurityElement.Escape(ta.token) + "</Token><Sign>" + SecurityElement.Escape(ta.sign) + "</Sign><Cuit>" + cuitEmisor + "</Cuit></Auth>"
                + "</FEParamGetPtosVenta></soap:Body></soap:Envelope>";
            string resp = PostSoapXml(url, "http://ar.gov.afip.dif.FEV1/FEParamGetPtosVenta", soap, 12000);
            var doc = new XmlDocument();
            doc.LoadXml(resp);
            var list = new List<Dictionary<string, object>>();
            var nodes = doc.GetElementsByTagName("PtoVenta");
            foreach (XmlNode n in nodes)
            {
                var d = new Dictionary<string, object>();
                foreach (XmlNode ch in n.ChildNodes)
                {
                    if (ch.LocalName == "Nro") d["nro"] = SafeInt(ch.InnerText);
                    else if (ch.LocalName == "EmisionTipo") d["emisionTipo"] = (ch.InnerText ?? "").Trim();
                    else if (ch.LocalName == "Bloqueado") d["bloqueado"] = (ch.InnerText ?? "").Trim();
                    else if (ch.LocalName == "FchBaja") d["fchBaja"] = (ch.InnerText ?? "").Trim();
                }
                if (d.ContainsKey("nro")) list.Add(d);
            }
            return list;
        }

        // ==================== WSFEv1: FECompUltimoAutorizado ====================
        public static int CallFeCompUltimoAutorizado(string modo, ArcaTicketAcceso ta, long cuitEmisor, int ptoVta, int cbteTipo)
        {
            string url = string.Equals(modo, "PRODUCCION", StringComparison.OrdinalIgnoreCase) ? WsfeProdUrl : WsfeHomoUrl;
            string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<soap:Envelope xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                + "<soap:Body><FECompUltimoAutorizado xmlns=\"http://ar.gov.afip.dif.FEV1/\">"
                + "<Auth><Token>" + SecurityElement.Escape(ta.token) + "</Token><Sign>" + SecurityElement.Escape(ta.sign) + "</Sign><Cuit>" + cuitEmisor + "</Cuit></Auth>"
                + "<PtoVta>" + ptoVta + "</PtoVta>"
                + "<CbteTipo>" + cbteTipo + "</CbteTipo>"
                + "</FECompUltimoAutorizado></soap:Body></soap:Envelope>";
            string resp = PostSoapXml(url, "http://ar.gov.afip.dif.FEV1/FECompUltimoAutorizado", soap, 12000);
            var doc = new XmlDocument();
            doc.LoadXml(resp);
            string errMsg = CollectWsfeMessages(doc, "Err");
            if (!string.IsNullOrWhiteSpace(errMsg))
                throw new InvalidOperationException("ARCA WSFEv1: " + errMsg);
            return SafeInt(FirstXmlText(doc, "CbteNro"));
        }

        // ==================== WSFEv1: FECAESolicitar (EMISIÓN LEGAL REAL) ====================
        public static ArcaCaeResponse SolicitarCaeReal(
            string appDataDir,
            Dictionary<string, object> rsCfg,
            int ptoVta,
            string letra,
            string clienteCuitDni,
            string clienteCondicionIva,
            double total,
            Dictionary<string, object> ivaBreakdown)
        {
            var res = new ArcaCaeResponse { ok = false, puntoVenta = ptoVta, letra = letra };
            try
            {
                string modo = SharedLocalDatabase.Str(rsCfg, "modo", "HOMOLOGACION").Trim().ToUpperInvariant();
                if (modo != "PRODUCCION") modo = "HOMOLOGACION";

                long cuitEmisor = ParseCuitLong(SharedLocalDatabase.Str(rsCfg, "cuit", ""));
                if (cuitEmisor <= 0)
                {
                    res.error = "CUIT de la Razón Social emisora inválido.";
                    return res;
                }

                int cbteTipo = (letra == "A") ? 1 : (letra == "C" ? 11 : 6);
                res.cbteTipo = cbteTipo;

                ArcaTicketAcceso ta = GetOrObtainTicketAcceso(appDataDir, rsCfg, false);
                int ultimo = CallFeCompUltimoAutorizado(modo, ta, cuitEmisor, ptoVta, cbteTipo);
                int proximo = ultimo + 1;

                // Determinar DocTipo, DocNro y CondicionIVAReceptorId (RG 5616)
                string cleanDoc = Regex.Replace(clienteCuitDni ?? "", "[^0-9]", "");
                int docTipo = 99;
                long docNro = 0;
                if (cleanDoc.Length == 11)
                {
                    docTipo = 80;
                    long.TryParse(cleanDoc, out docNro);
                }
                else if (cleanDoc.Length >= 7 && cleanDoc.Length <= 8)
                {
                    docTipo = 96;
                    long.TryParse(cleanDoc, out docNro);
                }
                else if (letra == "A")
                {
                    res.error = "Factura A requiere CUIT válido de 11 dígitos del cliente.";
                    return res;
                }

                int condIvaRecId = MapCondicionIvaReceptorId(clienteCondicionIva, letra);
                DateTime nowAr = DateTime.Now;
                string fechaHoy = nowAr.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                string fechaIso = nowAr.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                double impTotal = Math.Round(total, 2);
                double impNeto = impTotal;
                double impIva = 0.0;
                string ivaXml = "";

                if (cbteTipo == 1 || cbteTipo == 6) // Factura A o B: discrimina alícuotas 21% (Id=5) y 10.5% (Id=4)
                {
                    double neto21 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "neto21") : 0.0;
                    double iva21 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "iva21") : 0.0;
                    double neto105 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "neto105") : 0.0;
                    double iva105 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "iva105") : 0.0;

                    if (neto21 + neto105 <= 0.005)
                    {
                        neto21 = Math.Round(impTotal / 1.21, 2);
                        iva21 = Math.Round(impTotal - neto21, 2);
                    }
                    impNeto = Math.Round(neto21 + neto105, 2);
                    impIva = Math.Round(iva21 + iva105, 2);
                    // Ajuste de redondeo de 1 centavo para que ImpNeto + ImpIVA == ImpTotal exactamente
                    double diffCent = Math.Round(impTotal - (impNeto + impIva), 2);
                    if (Math.Abs(diffCent) >= 0.01 && Math.Abs(diffCent) <= 0.05)
                    {
                        if (neto21 > 0) { neto21 = Math.Round(neto21 + diffCent, 2); }
                        else { neto105 = Math.Round(neto105 + diffCent, 2); }
                        impNeto = Math.Round(neto21 + neto105, 2);
                    }

                    var sbIva = new StringBuilder();
                    sbIva.Append("<Iva>");
                    if (neto21 > 0.004)
                    {
                        sbIva.Append("<AlicIva><Id>5</Id><BaseImp>")
                             .Append(neto21.ToString("0.00", CultureInfo.InvariantCulture))
                             .Append("</BaseImp><Importe>")
                             .Append(iva21.ToString("0.00", CultureInfo.InvariantCulture))
                             .Append("</Importe></AlicIva>");
                    }
                    if (neto105 > 0.004)
                    {
                        sbIva.Append("<AlicIva><Id>4</Id><BaseImp>")
                             .Append(neto105.ToString("0.00", CultureInfo.InvariantCulture))
                             .Append("</BaseImp><Importe>")
                             .Append(iva105.ToString("0.00", CultureInfo.InvariantCulture))
                             .Append("</Importe></AlicIva>");
                    }
                    sbIva.Append("</Iva>");
                    ivaXml = sbIva.ToString();
                }

                string url = (modo == "PRODUCCION") ? WsfeProdUrl : WsfeHomoUrl;
                string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                    + "<soap:Envelope xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                    + "<soap:Body><FECAESolicitar xmlns=\"http://ar.gov.afip.dif.FEV1/\">"
                    + "<Auth><Token>" + SecurityElement.Escape(ta.token) + "</Token><Sign>" + SecurityElement.Escape(ta.sign) + "</Sign><Cuit>" + cuitEmisor + "</Cuit></Auth>"
                    + "<FeCAEReq>"
                    + "<FeCabReq><CantReg>1</CantReg><PtoVta>" + ptoVta + "</PtoVta><CbteTipo>" + cbteTipo + "</CbteTipo></FeCabReq>"
                    + "<FeDetReq><FECAEDetRequest>"
                    + "<Concepto>1</Concepto>"
                    + "<DocTipo>" + docTipo + "</DocTipo>"
                    + "<DocNro>" + docNro + "</DocNro>"
                    + "<CbteDesde>" + proximo + "</CbteDesde>"
                    + "<CbteHasta>" + proximo + "</CbteHasta>"
                    + "<CbteFch>" + fechaHoy + "</CbteFch>"
                    + "<ImpTotal>" + impTotal.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpTotal>"
                    + "<ImpTotConc>0.00</ImpTotConc>"
                    + "<ImpNeto>" + impNeto.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpNeto>"
                    + "<ImpOpEx>0.00</ImpOpEx>"
                    + "<ImpTrib>0.00</ImpTrib>"
                    + "<ImpIVA>" + impIva.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpIVA>"
                    + "<MonId>PES</MonId>"
                    + "<MonCotiz>1</MonCotiz>"
                    + "<CondicionIVAReceptorId>" + condIvaRecId + "</CondicionIVAReceptorId>"
                    + ivaXml
                    + "</FECAEDetRequest></FeDetReq>"
                    + "</FeCAEReq>"
                    + "</FECAESolicitar></soap:Body></soap:Envelope>";

                string respXml = PostSoapXml(url, "http://ar.gov.afip.dif.FEV1/FECAESolicitar", soap, 18000);
                var doc = new XmlDocument();
                doc.LoadXml(respXml);

                string resultado = FirstXmlText(doc, "Resultado");
                string cae = FirstXmlText(doc, "CAE");
                string caeVtoRaw = FirstXmlText(doc, "CAEFchVto");
                string obs = CollectWsfeMessages(doc, "Obs");
                string errs = CollectWsfeMessages(doc, "Err");

                if (string.Equals(resultado, "A", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(cae))
                {
                    string vtoFmt = caeVtoRaw;
                    if (caeVtoRaw.Length == 8)
                        vtoFmt = caeVtoRaw.Substring(6, 2) + "/" + caeVtoRaw.Substring(4, 2) + "/" + caeVtoRaw.Substring(0, 4);

                    res.ok = true;
                    res.cae = cae;
                    res.vtoCae = vtoFmt;
                    res.vtoCaeRaw = caeVtoRaw;
                    res.nroFiscal = proximo;
                    res.observaciones = obs;
                    res.qrUrl = BuildArcaQrUrl(cuitEmisor, ptoVta, cbteTipo, proximo, impTotal, docTipo, docNro, cae, fechaIso);
                    return res;
                }

                res.error = !string.IsNullOrWhiteSpace(errs) ? errs : (!string.IsNullOrWhiteSpace(obs) ? obs : "ARCA rechazó el comprobante (Resultado: " + resultado + ").");
                res.observaciones = obs;
                return res;
            }
            catch (WebException wex)
            {
                res.networkError = true;
                res.error = "Error de conexión con ARCA: " + wex.Message;
                return res;
            }
            catch (Exception ex)
            {
                res.error = ex.Message;
                return res;
            }
        }

        // ==================== WSFEv1: NOTA DE CRÉDITO REAL CON CBTE ASOCIADO ====================
        public static ArcaCaeResponse SolicitarNotaCreditoReal(
            string appDataDir,
            Dictionary<string, object> rsCfg,
            int ptoVta,
            string letra,
            int origPtoVta,
            int origNroCmp,
            string clienteCuitDni,
            string clienteCondicionIva,
            double total,
            Dictionary<string, object> ivaBreakdown)
        {
            var res = new ArcaCaeResponse { ok = false, puntoVenta = ptoVta, letra = letra };
            try
            {
                string modo = SharedLocalDatabase.Str(rsCfg, "modo", "HOMOLOGACION").Trim().ToUpperInvariant();
                if (modo != "PRODUCCION") modo = "HOMOLOGACION";

                long cuitEmisor = ParseCuitLong(SharedLocalDatabase.Str(rsCfg, "cuit", ""));
                if (cuitEmisor <= 0) { res.error = "CUIT emisor inválido."; return res; }

                int cbteTipo = (letra == "A") ? 3 : (letra == "C" ? 13 : 8);
                int origCbteTipo = (letra == "A") ? 1 : (letra == "C" ? 11 : 6);
                res.cbteTipo = cbteTipo;

                ArcaTicketAcceso ta = GetOrObtainTicketAcceso(appDataDir, rsCfg, false);
                int ultimo = CallFeCompUltimoAutorizado(modo, ta, cuitEmisor, ptoVta, cbteTipo);
                int proximo = ultimo + 1;

                string cleanDoc = Regex.Replace(clienteCuitDni ?? "", "[^0-9]", "");
                int docTipo = 99;
                long docNro = 0;
                if (cleanDoc.Length == 11) { docTipo = 80; long.TryParse(cleanDoc, out docNro); }
                else if (cleanDoc.Length >= 7 && cleanDoc.Length <= 8) { docTipo = 96; long.TryParse(cleanDoc, out docNro); }

                int condIvaRecId = MapCondicionIvaReceptorId(clienteCondicionIva, letra);
                DateTime nowAr = DateTime.Now;
                string fechaHoy = nowAr.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                string fechaIso = nowAr.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                double impTotal = Math.Round(total, 2);
                double impNeto = impTotal;
                double impIva = 0.0;
                string ivaXml = "";

                if (cbteTipo == 3 || cbteTipo == 8)
                {
                    double neto21 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "neto21") : 0.0;
                    double iva21 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "iva21") : 0.0;
                    double neto105 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "neto105") : 0.0;
                    double iva105 = ivaBreakdown != null ? SharedLocalDatabase.Num(ivaBreakdown, "iva105") : 0.0;
                    if (neto21 + neto105 <= 0.005)
                    {
                        neto21 = Math.Round(impTotal / 1.21, 2);
                        iva21 = Math.Round(impTotal - neto21, 2);
                    }
                    impNeto = Math.Round(neto21 + neto105, 2);
                    impIva = Math.Round(iva21 + iva105, 2);
                    double diffCent = Math.Round(impTotal - (impNeto + impIva), 2);
                    if (Math.Abs(diffCent) >= 0.01 && Math.Abs(diffCent) <= 0.05)
                    {
                        if (neto21 > 0) neto21 = Math.Round(neto21 + diffCent, 2);
                        else neto105 = Math.Round(neto105 + diffCent, 2);
                        impNeto = Math.Round(neto21 + neto105, 2);
                    }
                    var sbIva = new StringBuilder();
                    sbIva.Append("<Iva>");
                    if (neto21 > 0.004)
                        sbIva.Append("<AlicIva><Id>5</Id><BaseImp>").Append(neto21.ToString("0.00", CultureInfo.InvariantCulture)).Append("</BaseImp><Importe>").Append(iva21.ToString("0.00", CultureInfo.InvariantCulture)).Append("</Importe></AlicIva>");
                    if (neto105 > 0.004)
                        sbIva.Append("<AlicIva><Id>4</Id><BaseImp>").Append(neto105.ToString("0.00", CultureInfo.InvariantCulture)).Append("</BaseImp><Importe>").Append(iva105.ToString("0.00", CultureInfo.InvariantCulture)).Append("</Importe></AlicIva>");
                    sbIva.Append("</Iva>");
                    ivaXml = sbIva.ToString();
                }

                string asocXml = (origNroCmp > 0)
                    ? ("<CbtesAsoc><CbteAsoc><Tipo>" + origCbteTipo + "</Tipo><PtoVta>" + (origPtoVta > 0 ? origPtoVta : ptoVta) + "</PtoVta><Nro>" + origNroCmp + "</Nro></CbteAsoc></CbtesAsoc>")
                    : "";

                string url = (modo == "PRODUCCION") ? WsfeProdUrl : WsfeHomoUrl;
                string soap = "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                    + "<soap:Envelope xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\">"
                    + "<soap:Body><FECAESolicitar xmlns=\"http://ar.gov.afip.dif.FEV1/\">"
                    + "<Auth><Token>" + SecurityElement.Escape(ta.token) + "</Token><Sign>" + SecurityElement.Escape(ta.sign) + "</Sign><Cuit>" + cuitEmisor + "</Cuit></Auth>"
                    + "<FeCAEReq>"
                    + "<FeCabReq><CantReg>1</CantReg><PtoVta>" + ptoVta + "</PtoVta><CbteTipo>" + cbteTipo + "</CbteTipo></FeCabReq>"
                    + "<FeDetReq><FECAEDetRequest>"
                    + "<Concepto>1</Concepto>"
                    + "<DocTipo>" + docTipo + "</DocTipo>"
                    + "<DocNro>" + docNro + "</DocNro>"
                    + "<CbteDesde>" + proximo + "</CbteDesde>"
                    + "<CbteHasta>" + proximo + "</CbteHasta>"
                    + "<CbteFch>" + fechaHoy + "</CbteFch>"
                    + "<ImpTotal>" + impTotal.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpTotal>"
                    + "<ImpTotConc>0.00</ImpTotConc>"
                    + "<ImpNeto>" + impNeto.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpNeto>"
                    + "<ImpOpEx>0.00</ImpOpEx>"
                    + "<ImpTrib>0.00</ImpTrib>"
                    + "<ImpIVA>" + impIva.ToString("0.00", CultureInfo.InvariantCulture) + "</ImpIVA>"
                    + "<MonId>PES</MonId>"
                    + "<MonCotiz>1</MonCotiz>"
                    + "<CondicionIVAReceptorId>" + condIvaRecId + "</CondicionIVAReceptorId>"
                    + asocXml
                    + ivaXml
                    + "</FECAEDetRequest></FeDetReq>"
                    + "</FeCAEReq>"
                    + "</FECAESolicitar></soap:Body></soap:Envelope>";

                string respXml = PostSoapXml(url, "http://ar.gov.afip.dif.FEV1/FECAESolicitar", soap, 18000);
                var doc = new XmlDocument();
                doc.LoadXml(respXml);
                string resultado = FirstXmlText(doc, "Resultado");
                string cae = FirstXmlText(doc, "CAE");
                string caeVtoRaw = FirstXmlText(doc, "CAEFchVto");
                string obs = CollectWsfeMessages(doc, "Obs");
                string errs = CollectWsfeMessages(doc, "Err");

                if (string.Equals(resultado, "A", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(cae))
                {
                    string vtoFmt = caeVtoRaw.Length == 8 ? (caeVtoRaw.Substring(6, 2) + "/" + caeVtoRaw.Substring(4, 2) + "/" + caeVtoRaw.Substring(0, 4)) : caeVtoRaw;
                    res.ok = true;
                    res.cae = cae;
                    res.vtoCae = vtoFmt;
                    res.vtoCaeRaw = caeVtoRaw;
                    res.nroFiscal = proximo;
                    res.observaciones = obs;
                    res.qrUrl = BuildArcaQrUrl(cuitEmisor, ptoVta, cbteTipo, proximo, impTotal, docTipo, docNro, cae, fechaIso);
                    return res;
                }
                res.error = !string.IsNullOrWhiteSpace(errs) ? errs : (!string.IsNullOrWhiteSpace(obs) ? obs : "ARCA rechazó la Nota de Crédito.");
                return res;
            }
            catch (WebException wex) { res.networkError = true; res.error = "Error de conexión con ARCA: " + wex.Message; return res; }
            catch (Exception ex) { res.error = ex.Message; return res; }
        }

        // ==================== PRUEBA REAL DE CONEXIÓN ARCA (4 PASOS VERIFICABLES) ====================
        public static Dictionary<string, object> VerifyArcaConnection(string appDataDir, Dictionary<string, object> rsCfg, List<int> configuredPvs)
        {
            var r = new Dictionary<string, object>();
            var steps = new List<object>();
            r["steps"] = steps;
            r["ok"] = false;
            r["checkedAt"] = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");

            string modo = SharedLocalDatabase.Str(rsCfg, "modo", "HOMOLOGACION").Trim().ToUpperInvariant();
            if (modo != "PRODUCCION" && modo != "HOMOLOGACION") modo = "HOMOLOGACION";
            r["modo"] = modo;

            long cuitEmisor = ParseCuitLong(SharedLocalDatabase.Str(rsCfg, "cuit", ""));
            r["cuit"] = SharedLocalDatabase.Str(rsCfg, "cuit", "");

            // Paso 1: Conectividad real con servidores ARCA (FEDummy)
            try
            {
                var dummy = CallFeDummy(modo);
                bool dOk = SharedLocalDatabase.Bool(dummy, "ok", false);
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "1. Servidores ARCA (" + modo + ")" },
                    { "ok", dOk },
                    { "detalle", string.Format("AppServer: {0} · DbServer: {1} · AuthServer: {2}", dummy["appServer"], dummy["dbServer"], dummy["authServer"]) }
                });
                if (!dOk)
                {
                    r["message"] = "Los servidores de ARCA respondieron con estado degradado.";
                    return r;
                }
            }
            catch (Exception ex)
            {
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "1. Servidores ARCA (" + modo + ")" },
                    { "ok", false },
                    { "detalle", "Sin conexión con los servidores de ARCA: " + ex.Message }
                });
                r["message"] = "No se pudo contactar a los servidores de ARCA. Verifique internet o firewall.";
                return r;
            }

            // Paso 2: Verificación de Certificado y Clave Privada
            string certSrc = "";
            try
            {
                using (X509Certificate2 cert = LoadX509Certificate(appDataDir, rsCfg, out certSrc))
                {
                    int dias = (int)(cert.NotAfter - DateTime.Now).TotalDays;
                    bool vigente = DateTime.Now >= cert.NotBefore && DateTime.Now <= cert.NotAfter;
                    r["certSubject"] = cert.Subject;
                    r["certNotAfter"] = cert.NotAfter.ToString("dd/MM/yyyy");
                    r["certDiasRestantes"] = dias;
                    steps.Add(new Dictionary<string, object>
                    {
                        { "paso", "2. Certificado Digital y Clave Privada" },
                        { "ok", vigente && cert.HasPrivateKey },
                        { "detalle", string.Format("{0} · Vigente hasta {1} ({2} días) · {3}", certSrc, cert.NotAfter.ToString("dd/MM/yyyy"), dias, cert.Subject) }
                    });
                    if (!vigente)
                    {
                        r["message"] = "El certificado digital no está vigente (vencimiento: " + cert.NotAfter.ToString("dd/MM/yyyy") + ").";
                        return r;
                    }
                }
            }
            catch (Exception ex)
            {
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "2. Certificado Digital y Clave Privada" },
                    { "ok", false },
                    { "detalle", ex.Message }
                });
                r["message"] = "Error en el certificado digital: " + ex.Message;
                return r;
            }

            // Paso 3: Autenticación real WSAA (LoginCms -> Ticket de Acceso)
            ArcaTicketAcceso ta = null;
            try
            {
                ta = GetOrObtainTicketAcceso(appDataDir, rsCfg, false);
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "3. Autenticación WSAA (Ticket de Acceso)" },
                    { "ok", true },
                    { "detalle", "Autenticado correctamente en ARCA WSAA · Vence: " + (ta.expirationIso ?? "") }
                });
            }
            catch (Exception ex)
            {
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "3. Autenticación WSAA (Ticket de Acceso)" },
                    { "ok", false },
                    { "detalle", ex.Message }
                });
                r["message"] = "ARCA rechazó la autenticación WSAA: " + ex.Message;
                return r;
            }

            // Paso 4: Consulta real WSFEv1 (Puntos de Venta habilitados + último comprobante)
            try
            {
                if (cuitEmisor <= 0)
                {
                    steps.Add(new Dictionary<string, object>
                    {
                        { "paso", "4. Puntos de Venta en WSFEv1" },
                        { "ok", false },
                        { "detalle", "Configure un CUIT válido de 11 dígitos en esta Razón Social para consultar WSFEv1." }
                    });
                    r["message"] = "WSAA autenticado, pero falta CUIT válido para consultar WSFEv1.";
                    return r;
                }

                var arcaPvs = CallFeParamGetPtosVenta(modo, ta, cuitEmisor);
                var arcaPvNums = new List<int>();
                var pvStrs = new List<string>();
                foreach (var pvObj in arcaPvs)
                {
                    int nro = SharedLocalDatabase.IntVal(pvObj, "nro");
                    if (nro > 0)
                    {
                        arcaPvNums.Add(nro);
                        pvStrs.Add(nro.ToString("D4") + " (" + SharedLocalDatabase.Str(pvObj, "emisionTipo", "WS") + ")");
                    }
                }
                r["puntosVentaArca"] = arcaPvs;

                var detSb = new StringBuilder();
                if (pvStrs.Count > 0)
                    detSb.Append("PV habilitados en ARCA: ").Append(string.Join(", ", pvStrs.ToArray()));
                else
                    detSb.Append("WSFEv1 respondió OK (en Homologación ARCA suele listar 0 PV en GetPtosVenta, verificando último comprobante...)");

                if (configuredPvs != null && configuredPvs.Count > 0)
                {
                    int pvCheck = configuredPvs[0];
                    try
                    {
                        int ultB = CallFeCompUltimoAutorizado(modo, ta, cuitEmisor, pvCheck, 6);
                        int ultA = CallFeCompUltimoAutorizado(modo, ta, cuitEmisor, pvCheck, 1);
                        detSb.Append(string.Format(" · PV {0:D4}: último Fact. A #{1}, Fact. B #{2}", pvCheck, ultA, ultB));
                    }
                    catch (Exception exPv)
                    {
                        detSb.Append(" · Aviso PV " + pvCheck.ToString("D4") + ": " + exPv.Message);
                    }
                }

                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "4. Servicio de Facturación Electrónica (WSFEv1)" },
                    { "ok", true },
                    { "detalle", detSb.ToString() }
                });

                r["ok"] = true;
                r["message"] = "Conexión REAL con ARCA (" + modo + ") verificada correctamente en WSAA y WSFEv1.";
                return r;
            }
            catch (Exception ex)
            {
                steps.Add(new Dictionary<string, object>
                {
                    { "paso", "4. Servicio de Facturación Electrónica (WSFEv1)" },
                    { "ok", false },
                    { "detalle", ex.Message }
                });
                r["message"] = "WSAA funcionó, pero falló la consulta WSFEv1: " + ex.Message;
                return r;
            }
        }

        // ==================== UTILIDADES FISCALES Y QR LEGAL RG 4892 ====================
        public static string BuildArcaQrUrl(long cuitEmisor, int ptoVta, int cbteTipo, int nroCmp, double importe, int tipoDocRec, long nroDocRec, string cae, string fechaIso)
        {
            long caeLong = 0;
            long.TryParse(Regex.Replace(cae ?? "", "[^0-9]", ""), out caeLong);
            var sb = new StringBuilder();
            sb.Append("{\"ver\":1");
            sb.Append(",\"fecha\":\"").Append(fechaIso).Append("\"");
            sb.Append(",\"cuit\":").Append(cuitEmisor);
            sb.Append(",\"ptoVta\":").Append(ptoVta);
            sb.Append(",\"tipoCmp\":").Append(cbteTipo);
            sb.Append(",\"nroCmp\":").Append(nroCmp);
            sb.Append(",\"importe\":").Append(Math.Round(importe, 2).ToString("0.00", CultureInfo.InvariantCulture));
            sb.Append(",\"moneda\":\"PES\",\"ctz\":1");
            if (tipoDocRec != 99 && nroDocRec > 0)
            {
                sb.Append(",\"tipoDocRec\":").Append(tipoDocRec);
                sb.Append(",\"nroDocRec\":").Append(nroDocRec);
            }
            sb.Append(",\"tipoCodAut\":\"E\"");
            sb.Append(",\"codAut\":").Append(caeLong);
            sb.Append("}");

            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
            return "https://www.afip.gob.ar/fe/qr/?p=" + Uri.EscapeDataString(b64);
        }

        public static Dictionary<string, object> ComputeItemsIvaBreakdown(IEnumerable items, double totalFinal)
        {
            double bruto21 = 0.0;
            double bruto105 = 0.0;
            if (items != null)
            {
                foreach (object o in items)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    double sub = SharedLocalDatabase.Num(d, "subtotal");
                    if (sub <= 0) sub = Math.Round(SharedLocalDatabase.Num3(d, "cantidad") * SharedLocalDatabase.Num(d, "precioUnitario"), 2);
                    if (sub <= 0) continue;

                    // Si el ítem es un COMBO con componentes de distintas alícuotas (ej. Carne 10,5% + Almacén 21%),
                    // prorratear su importe proporcionalmente al valor de lista de cada componente para IVA exacto ARCA.
                    if (d.ContainsKey("comboComponentes") && d["comboComponentes"] is IEnumerable)
                    {
                        double sumLista = 0.0;
                        double lista21 = 0.0;
                        double lista105 = 0.0;
                        foreach (object co in (IEnumerable)d["comboComponentes"])
                        {
                            var cd = co as Dictionary<string, object>;
                            if (cd == null) continue;
                            double cSub = SharedLocalDatabase.Num(cd, "subtotalLista");
                            if (cSub <= 0) cSub = Math.Round(SharedLocalDatabase.Num3(cd, "cantidad") * SharedLocalDatabase.Num(cd, "precioLista"), 2);
                            if (cSub <= 0) cSub = 1.0;
                            double cAliq = SharedLocalDatabase.Num(cd, "iva");
                            sumLista += cSub;
                            if (Math.Abs(cAliq - 10.5) < 0.2) lista105 += cSub;
                            else lista21 += cSub;
                        }
                        if (sumLista > 0.009)
                        {
                            double p105 = Math.Round(sub * (lista105 / sumLista), 2);
                            double p21 = Math.Round(sub - p105, 2);
                            bruto105 += p105;
                            bruto21 += p21;
                            continue;
                        }
                    }

                    double aliq = SharedLocalDatabase.Num(d, "iva");
                    if (Math.Abs(aliq - 10.5) < 0.2)
                        bruto105 += sub;
                    else
                        bruto21 += sub;
                }
            }

            // Si hubo descuento global, prorratear proporcionalmente al totalFinal
            double sumBruto = bruto21 + bruto105;
            if (sumBruto > 0.009 && totalFinal > 0 && Math.Abs(sumBruto - totalFinal) > 0.01)
            {
                double factor = totalFinal / sumBruto;
                bruto21 = Math.Round(bruto21 * factor, 2);
                bruto105 = Math.Round(totalFinal - bruto21, 2);
            }
            else if (sumBruto <= 0.009)
            {
                bruto21 = Math.Round(totalFinal, 2);
                bruto105 = 0.0;
            }

            double neto21 = Math.Round(bruto21 / 1.21, 2);
            double iva21 = Math.Round(bruto21 - neto21, 2);
            double neto105 = Math.Round(bruto105 / 1.105, 2);
            double iva105 = Math.Round(bruto105 - neto105, 2);

            var r = new Dictionary<string, object>();
            r["bruto21"] = Math.Round(bruto21, 2);
            r["neto21"] = neto21;
            r["iva21"] = iva21;
            r["bruto105"] = Math.Round(bruto105, 2);
            r["neto105"] = neto105;
            r["iva105"] = iva105;
            r["netoTotal"] = Math.Round(neto21 + neto105, 2);
            r["ivaTotal"] = Math.Round(iva21 + iva105, 2);
            return r;
        }

        public static long ParseCuitLong(string raw)
        {
            string digits = Regex.Replace(raw ?? "", "[^0-9]", "");
            long v = 0;
            long.TryParse(digits, out v);
            return v;
        }

        private static int MapCondicionIvaReceptorId(string cond, string letra)
        {
            string c = (cond ?? "").ToLowerInvariant();
            if (c.Contains("inscripto")) return 1;
            if (c.Contains("exento")) return 4;
            if (c.Contains("monotrib")) return 6;
            if (letra == "A") return 1;
            return 5; // Consumidor Final
        }

        private static string CollectWsfeMessages(XmlDocument doc, string tag)
        {
            var nodes = doc.GetElementsByTagName(tag);
            if (nodes == null || nodes.Count == 0) return "";
            var msgs = new List<string>();
            foreach (XmlNode n in nodes)
            {
                string code = "";
                string msg = "";
                foreach (XmlNode ch in n.ChildNodes)
                {
                    if (ch.LocalName == "Code") code = (ch.InnerText ?? "").Trim();
                    else if (ch.LocalName == "Msg") msg = (ch.InnerText ?? "").Trim();
                }
                if (!string.IsNullOrEmpty(msg))
                    msgs.Add((!string.IsNullOrEmpty(code) ? "[" + code + "] " : "") + msg);
            }
            return string.Join(" | ", msgs.ToArray());
        }

        private static int SafeInt(string s)
        {
            int n;
            return int.TryParse((s ?? "").Trim(), out n) ? n : 0;
        }
    }
}
