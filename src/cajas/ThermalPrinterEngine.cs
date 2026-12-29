using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace SistemaVentasPos
{
    public static class RawEscPosHelper
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        public class DOCINFOA
        {
            [MarshalAs(UnmanagedType.LPStr)] public string pDocName;
            [MarshalAs(UnmanagedType.LPStr)] public string pOutputFile;
            [MarshalAs(UnmanagedType.LPStr)] public string pDataType;
        }

        [DllImport("winspool.Drv", EntryPoint = "OpenPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool OpenPrinter(string szPrinter, out IntPtr hPrinter, IntPtr pd);
        [DllImport("winspool.Drv", EntryPoint = "ClosePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool ClosePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "StartDocPrinterA", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool StartDocPrinter(IntPtr hPrinter, int level, [In, MarshalAs(UnmanagedType.LPStruct)] DOCINFOA di);
        [DllImport("winspool.Drv", EntryPoint = "EndDocPrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool EndDocPrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "StartPagePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool StartPagePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "EndPagePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool EndPagePrinter(IntPtr hPrinter);
        [DllImport("winspool.Drv", EntryPoint = "WritePrinter", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        public static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);

        public static void SendRawBytes(string printerName, byte[] cmd, string docName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(printerName)) return;
                string lower = printerName.ToLowerInvariant();
                if (lower.Contains("simulador") || lower.Contains("pdf") || lower.Contains("xps") || lower.Contains("onenote") || lower.Contains("fax"))
                    return;

                IntPtr hPrinter;
                if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero)) return;
                try
                {
                    var di = new DOCINFOA { pDocName = docName ?? "ESC_POS", pDataType = "RAW" };
                    if (StartDocPrinter(hPrinter, 1, di))
                    {
                        if (StartPagePrinter(hPrinter))
                        {
                            IntPtr unmanaged = Marshal.AllocCoTaskMem(cmd.Length);
                            try
                            {
                                Marshal.Copy(cmd, 0, unmanaged, cmd.Length);
                                int written;
                                WritePrinter(hPrinter, unmanaged, cmd.Length, out written);
                            }
                            finally { Marshal.FreeCoTaskMem(unmanaged); }
                            EndPagePrinter(hPrinter);
                        }
                        EndDocPrinter(hPrinter);
                    }
                }
                finally { ClosePrinter(hPrinter); }
            }
            catch { }
        }

        public static void SendCut(string printerName)
        {
            SendRawBytes(printerName, new byte[] { 0x1B, 0x64, 0x03, 0x1D, 0x56, 0x42, 0x00 }, "ESC_POS_CUT");
        }

        public static void OpenCashDrawer(string printerName)
        {
            SendRawBytes(printerName, new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA }, "ESC_POS_DRAWER");
        }
    }

    /// <summary>
    /// Renderizador nativo Code128-B para imprimir códigos de barras reales
    /// en llaveros de supervisor, presupuestos y comprobantes térmicos.
    /// </summary>
    public static class Code128BarcodeDrawer
    {
        private static readonly string[] Patterns = new string[]
        {
            "11011001100","11001101100","11001100110","10010011000","10010001100","10001001100","10011001000","10011000100",
            "10001100100","11001001000","11001000100","11000100100","10110011100","10011011100","10011001110","10111001100",
            "10011101100","10011100110","11001110010","11001011100","11001001110","11011100100","11001110100","11101101110",
            "11101001100","11100101100","11100100110","11101100100","11100110100","11100110010","11011011000","11011000110",
            "11000110110","10100011000","10001011000","10001000110","10110001000","10001101000","10001100010","11010001000",
            "11000101000","11000100010","10110111000","10110001110","10001101110","10111011000","10111000110","10001110110",
            "11101110110","11010001110","11000101110","11011101000","11011100010","11011101110","11101011000","11101000110",
            "11100010110","11101101000","11101100010","11100011010","11101111010","11001000010","11110001010","10100110000",
            "10100001100","10010110000","10010000110","10000101100","10000100110","10110010000","10110000100","10011010000",
            "10011000010","10000110100","10000110010","11000010010","11001010000","11110111010","11000010100","10001111010",
            "10100111100","10010111100","10010011110","10111100100","10011110100","10011110010","11110100100","11110010100",
            "11110010010","11011011110","11011110110","11110110110","10101111000","10100011110","10001011110","10111101000",
            "10111100010","11110101000","11110100010","10111011110","10111101110","11101011110","11110101110","11010000100",
            "11010010000","11010011100","1100011101011"
        };

        public static string EncodeCode128B(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder bits = new StringBuilder();
            int checksum = 104; // Start Code B
            bits.Append(Patterns[104]);
            int pos = 1;
            for (int i = 0; i < text.Length; i++)
            {
                int ch = (int)text[i];
                if (ch < 32 || ch > 126) ch = 45; // '-'
                int code = ch - 32;
                bits.Append(Patterns[code]);
                checksum += code * pos;
                pos++;
            }
            int checkIdx = checksum % 103;
            bits.Append(Patterns[checkIdx]);
            bits.Append(Patterns[106]); // Stop
            return bits.ToString();
        }

        public static float DrawBarcode(Graphics g, string value, float x, float y, float maxWidth, float barHeight)
        {
            string bits = EncodeCode128B(value);
            if (string.IsNullOrEmpty(bits)) return y;

            float moduleW = Math.Max(1.0f, (float)Math.Floor((maxWidth - 16f) / bits.Length));
            if (moduleW > 2.4f) moduleW = 2.4f;
            float totalW = bits.Length * moduleW;
            float startX = x + (maxWidth - totalW) / 2f;

            for (int i = 0; i < bits.Length; i++)
            {
                if (bits[i] == '1')
                {
                    g.FillRectangle(Brushes.Black, startX + i * moduleW, y, moduleW, barHeight);
                }
            }

            using (Font fCode = new Font("Consolas", 8.5f, FontStyle.Bold))
            {
                StringFormat sf = new StringFormat { Alignment = StringAlignment.Center };
                g.DrawString(value, fCode, Brushes.Black, new RectangleF(x, y + barHeight + 2f, maxWidth, 16f), sf);
            }
            return y + barHeight + 20f;
        }
    }

    public static class ThermalPrinterEngine
    {
        private static readonly CultureInfo ArCulture = new CultureInfo("es-AR");

        private static Image TryLoadCompanyLogo()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] candidates = new string[]
                {
                    System.IO.Path.Combine(baseDir, "web", "logo-crop.png"),
                    System.IO.Path.Combine(baseDir, "modules", "cajas", "web", "logo-crop.png"),
                    System.IO.Path.Combine(baseDir, "web-pos", "logo-crop.png"),
                    System.IO.Path.Combine(baseDir, "logo-crop.png")
                };
                foreach (string c in candidates)
                {
                    if (System.IO.File.Exists(c))
                    {
                        byte[] bytes = System.IO.File.ReadAllBytes(c);
                        using (var ms = new System.IO.MemoryStream(bytes))
                        {
                            return Image.FromStream(ms);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        public static List<string> GetInstalledPrinters()
        {
            var list = new List<string>();
            list.Add("SIMULADOR_VIRTUAL");
            try
            {
                foreach (string p in PrinterSettings.InstalledPrinters)
                {
                    list.Add(p);
                }
            }
            catch { }
            return list;
        }

        public static string Str(Dictionary<string, object> d, string key, string defVal)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return defVal;
            return Convert.ToString(d[key]);
        }

        public static double Num(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return 0;
            double v;
            if (double.TryParse(Convert.ToString(d[key], CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                return v;
            return 0;
        }

        public static bool Bool(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return false;
            if (d[key] is bool) return (bool)d[key];
            string s = Convert.ToString(d[key]).ToLowerInvariant();
            return s == "true" || s == "1";
        }

        public static List<Dictionary<string, object>> GetDictList(Dictionary<string, object> d, string key)
        {
            var res = new List<Dictionary<string, object>>();
            if (d == null || !d.ContainsKey(key) || d[key] == null) return res;
            IEnumerable en = d[key] as IEnumerable;
            if (en == null) return res;
            foreach (object o in en)
            {
                var item = o as Dictionary<string, object>;
                if (item != null) res.Add(item);
            }
            return res;
        }

        public static List<string> GetStrList(Dictionary<string, object> d, string key)
        {
            var res = new List<string>();
            if (d == null || !d.ContainsKey(key) || d[key] == null) return res;
            IEnumerable en = d[key] as IEnumerable;
            if (en == null || d[key] is string) return res;
            foreach (object o in en)
            {
                if (o != null) res.Add(Convert.ToString(o));
            }
            return res;
        }

        public static string FmtMoney(double val)
        {
            return "$ " + val.ToString("N2", ArCulture);
        }

        public static Dictionary<string, object> PrintTicket(
            Dictionary<string, object> payload,
            string configuredPrinter,
            string paperFormat,
            bool escPosCut,
            bool openDrawer)
        {
            string format = Str(payload, "format", "THERMAL").ToUpperInvariant();
            string targetPrinter = Str(payload, "printerName", configuredPrinter);
            if (string.IsNullOrWhiteSpace(targetPrinter)) targetPrinter = "SIMULADOR_VIRTUAL";

            bool isVirtual = targetPrinter.Equals("SIMULADOR_VIRTUAL", StringComparison.OrdinalIgnoreCase)
                || targetPrinter.Equals("VISTA_PREVIA_A4", StringComparison.OrdinalIgnoreCase);
            bool printedPhysical = false;
            string printError = null;

            if (!isVirtual)
            {
                try
                {
                    if (format == "A4")
                    {
                        PrintPhysicalA4(payload, targetPrinter);
                    }
                    else if (format == "GONDOLA_LABELS")
                    {
                        PrintPhysicalGondolaLabels(payload, targetPrinter, paperFormat ?? "80MM", escPosCut);
                    }
                    else
                    {
                        PrintPhysicalThermal(payload, targetPrinter, paperFormat ?? "80MM");
                        if (escPosCut) RawEscPosHelper.SendCut(targetPrinter);
                        if (openDrawer) RawEscPosHelper.OpenCashDrawer(targetPrinter);
                    }
                    printedPhysical = true;
                }
                catch (Exception ex)
                {
                    printError = ex.Message;
                }
            }

            var result = new Dictionary<string, object>();
            result["ok"] = printError == null;
            result["simulated"] = isVirtual;
            result["printedPhysical"] = printedPhysical;
            result["printerName"] = targetPrinter;
            if (printError != null) result["error"] = printError;
            return result;
        }

        private static float FitFontSize(Graphics g, string text, string family, FontStyle style, float maxSize, float minSize, float maxWidth, float maxHeight)
        {
            if (string.IsNullOrEmpty(text)) return maxSize;
            float sz = maxSize;
            while (sz > minSize)
            {
                using (Font f = new Font(family, sz, style))
                {
                    SizeF m = g.MeasureString(text, f, (int)Math.Max(20f, maxWidth));
                    if (m.Width <= maxWidth + 1f && m.Height <= maxHeight + 1f) return sz;
                }
                sz -= 0.5f;
            }
            return minSize;
        }

        private static float DrawTwoColRow(Graphics g, float pad, float y, float w, string left, Font fLeft, string right, Font fRight, StringFormat sfRight, float gapAfter)
        {
            SizeF szL = g.MeasureString(left ?? "", fLeft);
            SizeF szR = g.MeasureString(right ?? "", fRight);
            float lineH = Math.Max(szL.Height, szR.Height);
            if (szL.Width + szR.Width + 6f <= w)
            {
                g.DrawString(left ?? "", fLeft, Brushes.Black, new RectangleF(pad, y, w - szR.Width - 2f, lineH + 2f));
                g.DrawString(right ?? "", fRight, Brushes.Black, new RectangleF(pad, y, w, lineH + 2f), sfRight);
                return y + lineH + gapAfter;
            }
            SizeF wrapL = g.MeasureString(left ?? "", fLeft, (int)Math.Max(40f, w));
            g.DrawString(left ?? "", fLeft, Brushes.Black, new RectangleF(pad, y, w, wrapL.Height + 2f));
            y += wrapL.Height + 1f;
            g.DrawString(right ?? "", fRight, Brushes.Black, new RectangleF(pad, y, w, szR.Height + 2f), sfRight);
            return y + szR.Height + gapAfter;
        }

        private static void PrintPhysicalThermal(Dictionary<string, object> payload, string printerName, string paperFormat)
        {
            // Ancho útil seguro para evitar cortes en los bordes en cabezales de 80mm (72mm útiles) y 58mm (48mm útiles)
            int widthHundredths = (paperFormat == "58MM") ? 205 : 295;
            float safeContentW = (paperFormat == "58MM") ? 172f : 262f;
            float measuredHeight = 600f;

            using (Bitmap bmp = new Bitmap(320, 200))
            using (Graphics gm = Graphics.FromImage(bmp))
            {
                gm.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                measuredHeight = RenderThermalGraphics(gm, safeContentW, payload);
            }

            int heightHundredths = Math.Max(300, (int)Math.Ceiling(measuredHeight) + 50);
            using (PrintDocument pd = new PrintDocument())
            {
                pd.PrinterSettings.PrinterName = printerName;
                pd.DefaultPageSettings.PaperSize = new PaperSize("ThermalRoll", widthHundredths, heightHundredths);
                pd.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
                pd.PrintController = new StandardPrintController();
                pd.PrintPage += (s, e) =>
                {
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    float availW = safeContentW;
                    try
                    {
                        float paW = e.PageSettings.PrintableArea.Width;
                        if (paW > 140f && paW < 380f) availW = Math.Min(availW, paW - 14f);
                    }
                    catch { }
                    try
                    {
                        float hardX = Math.Max(0f, e.PageSettings.HardMarginX);
                        if (e.PageBounds.Width > 140 && e.PageBounds.Width < 380)
                            availW = Math.Min(availW, e.PageBounds.Width - hardX * 2f - 10f);
                    }
                    catch { }
                    float printableW = Math.Max(155f, availW);
                    RenderThermalGraphics(e.Graphics, printableW, payload);
                    e.HasMorePages = false;
                };
                pd.Print();
            }
        }

        private static float RenderThermalGraphics(Graphics g, float w, Dictionary<string, object> p)
        {
            float pad = 3f;
            float y = 5f;
            bool narrow = w < 215f;

            using (Font fEmp = new Font("Arial", narrow ? 10.0f : 11.0f, FontStyle.Bold))
            using (Font fSub = new Font("Arial", narrow ? 7.0f : 7.6f, FontStyle.Regular))
            using (Font fSubBold = new Font("Arial", narrow ? 7.2f : 7.8f, FontStyle.Bold))
            using (Font fLetter = new Font("Arial", narrow ? 15f : 16.5f, FontStyle.Bold))
            using (Font fBanner = new Font("Arial", narrow ? 8.0f : 8.6f, FontStyle.Bold))
            using (Font fMeta = new Font("Arial", narrow ? 7.6f : 8.2f, FontStyle.Bold))
            using (Font fColHdr = new Font("Consolas", narrow ? 6.6f : 7.2f, FontStyle.Bold))
            using (Font fProd = new Font("Arial", narrow ? 7.8f : 8.4f, FontStyle.Bold))
            using (Font fQty = new Font("Consolas", narrow ? 7.0f : 7.6f, FontStyle.Regular))
            using (Font fQtyBold = new Font("Consolas", narrow ? 7.4f : 8.0f, FontStyle.Bold))
            using (Font fTot = new Font("Arial", narrow ? 9.6f : 10.8f, FontStyle.Bold))
            using (Font fTotSm = new Font("Arial", narrow ? 8.4f : 9.2f, FontStyle.Bold))
            using (StringFormat sfCenter = new StringFormat { Alignment = StringAlignment.Center })
            using (StringFormat sfRight = new StringFormat { Alignment = StringAlignment.Far })
            using (Pen penThick = new Pen(Color.Black, 1.4f))
            using (Pen penSolid = new Pen(Color.Black, 0.95f))
            using (Pen penDash = new Pen(Color.Black, 0.75f) { DashStyle = DashStyle.Dot })
            {
                string empresa = Str(p, "empresa", "MIGNANI");
                string subEmpresa = Str(p, "subEmpresa", "");
                string banner = Str(p, "banner", "PRESUPUESTO");
                string titulo = Str(p, "titulo", "");
                bool arcaPendiente = Bool(p, "arcaPendienteCola");
                string docLetra = arcaPendiente ? "" : Str(p, "docLetra", "");
                string docCodigo = arcaPendiente ? "" : Str(p, "docCodigo", "");

                // Logo oficial de la empresa en la parte superior del ticket / factura
                using (Image logoImg = TryLoadCompanyLogo())
                {
                    if (logoImg != null && logoImg.Width > 0 && logoImg.Height > 0)
                    {
                        float maxLogoW = w * 0.44f;
                        float maxLogoH = 34f;
                        float scale = Math.Min(maxLogoW / logoImg.Width, maxLogoH / logoImg.Height);
                        float drawW = logoImg.Width * scale;
                        float drawH = logoImg.Height * scale;
                        float lx = pad + (w - drawW) / 2f;
                        g.DrawImage(logoImg, lx, y, drawW, drawH);
                        y += drawH + 5f;
                    }
                }

                // Recuadro reglamentario de Letra [A / B / C] + COD. XXX amplio y auto-ajustado sin cortes
                if (!string.IsNullOrWhiteSpace(docLetra))
                {
                    SizeF szLet = g.MeasureString(docLetra, fLetter);
                    using (Font fCod = new Font("Arial", narrow ? 7.0f : 7.6f, FontStyle.Bold))
                    {
                        string codTxt = !string.IsNullOrWhiteSpace(docCodigo) ? ("COD. " + docCodigo) : "";
                        SizeF szCod = !string.IsNullOrEmpty(codTxt) ? g.MeasureString(codTxt, fCod) : SizeF.Empty;
                        float boxW = Math.Max(narrow ? 58f : 68f, Math.Max(szLet.Width, szCod.Width) + 16f);
                        if (boxW > w - 8f) boxW = w - 8f;
                        float boxH = szLet.Height + (szCod.Height > 0 ? szCod.Height + 2f : 0f) + 10f;
                        float bx = pad + (w - boxW) / 2f;
                        g.DrawRectangle(penThick, bx, y, boxW, boxH);
                        g.DrawString(docLetra, fLetter, Brushes.Black, new RectangleF(bx, y + 3f, boxW, szLet.Height + 1f), sfCenter);
                        if (!string.IsNullOrEmpty(codTxt))
                        {
                            g.DrawString(codTxt, fCod, Brushes.Black, new RectangleF(bx, y + szLet.Height + 4f, boxW, szCod.Height + 2f), sfCenter);
                        }
                        y += boxH + 5f;
                    }
                }

                float empFit = FitFontSize(g, empresa, "Arial", FontStyle.Bold, narrow ? 10.5f : 11.5f, 8.2f, w, 34f);
                using (Font fEmpUse = new Font("Arial", empFit, FontStyle.Bold))
                {
                    var szEmp = g.MeasureString(empresa, fEmpUse, (int)w);
                    g.DrawString(empresa, fEmpUse, Brushes.Black, new RectangleF(pad, y, w, szEmp.Height + 2f), sfCenter);
                    y += szEmp.Height + 2f;
                }

                if (!string.IsNullOrWhiteSpace(subEmpresa))
                {
                    var szSub = g.MeasureString(subEmpresa, fSub, (int)w);
                    g.DrawString(subEmpresa, fSub, Brushes.Black, new RectangleF(pad, y, w, szSub.Height + 2f), sfCenter);
                    y += szSub.Height + 4f;
                }

                // Encabezado del tipo de documento (alto dinámico para que nunca se corte ni pise)
                var szBan = g.MeasureString(banner, fBanner, (int)(w - 8f));
                float banH = Math.Max(20f, szBan.Height + 7f);
                g.FillRectangle(Brushes.Black, pad, y, w, banH);
                g.DrawString(banner, fBanner, Brushes.White, new RectangleF(pad + 4f, y + (banH - szBan.Height) / 2f, w - 8f, szBan.Height + 2f), sfCenter);
                y += banH + 4f;

                if (!string.IsNullOrWhiteSpace(titulo))
                {
                    var szT = g.MeasureString(titulo, fMeta, (int)w);
                    g.DrawString(titulo, fMeta, Brushes.Black, new RectangleF(pad, y, w, szT.Height + 2f), sfCenter);
                    y += szT.Height + 3f;
                }

                var metaLines = GetStrList(p, "metaLines");
                if (metaLines.Count > 0)
                {
                    g.DrawLine(penSolid, pad, y, pad + w, y);
                    y += 3f;
                    foreach (string line in metaLines)
                    {
                        var sz = g.MeasureString(line, fSub, (int)w);
                        g.DrawString(line, fSub, Brushes.Black, new RectangleF(pad, y, w, sz.Height + 1.5f));
                        y += sz.Height + 1.5f;
                    }
                    y += 2f;
                }

                // Detalle profesional de artículos: CANT/KG | PRECIO x KG/UN | TOTAL ARTÍCULO
                var items = GetDictList(p, "items");
                if (items.Count > 0)
                {
                    g.DrawLine(penThick, pad, y, pad + w, y);
                    y += 2f;
                    float colHdrH = g.MeasureString("CANT", fColHdr).Height;
                    g.DrawString("CANT / KG", fColHdr, Brushes.Black, pad, y);
                    g.DrawString("P. UNIT.", fColHdr, Brushes.Black, new RectangleF(pad, y, w * 0.65f, colHdrH + 2f), sfRight);
                    g.DrawString("IMPORTE", fColHdr, Brushes.Black, new RectangleF(pad, y, w, colHdrH + 2f), sfRight);
                    y += colHdrH + 2f;
                    g.DrawLine(penSolid, pad, y, pad + w, y);
                    y += 4f;

                    foreach (var it in items)
                    {
                        string nom = Str(it, "nombre", "").ToUpperInvariant();
                        double cant = Num(it, "cantidad");
                        string uniRaw = Str(it, "unidad", "").Trim().ToUpperInvariant();
                        bool isPes = (uniRaw == "KG") || (string.IsNullOrEmpty(uniRaw) && Bool(it, "esPesable"));
                        string uni = isPes ? "KG" : "UN";
                        double pu = Num(it, "precioUnitario");
                        double sub = Num(it, "subtotal");
                        double pLista = Num(it, "precioLista");
                        double descPromo = Num(it, "descuentoPromo");
                        string promoTag = Str(it, "promoEtiqueta", "");
                        string comboDet = Str(it, "comboDetalle", "").Trim();
                        bool esCombo = Bool(it, "esCombo") || !string.IsNullOrEmpty(comboDet);

                        var ns = g.MeasureString(nom, fProd, (int)w);
                        g.DrawString(nom, fProd, Brushes.Black, new RectangleF(pad, y, w, ns.Height + 1.5f));
                        y += ns.Height + 1.5f;

                        string cantTxt = isPes ? (cant.ToString("N3", ArCulture) + " KG") : (cant.ToString("0.##", ArCulture) + " UN");
                        double unitShown = (!esCombo && pLista > 0 && descPromo > 0.009) ? pLista : pu;
                        double lineShown = (!esCombo && pLista > 0 && descPromo > 0.009) ? Math.Round(cant * pLista, 2) : sub;
                        string unitLbl = FmtMoney(unitShown) + "/" + uni;

                        y = DrawTwoColRow(g, pad, y, w, cantTxt + " x " + unitLbl, fQty, FmtMoney(lineShown), fQtyBold, sfRight, 2f);

                        if (!string.IsNullOrEmpty(comboDet))
                        {
                            var szCd = g.MeasureString("  " + comboDet, fSub, (int)w);
                            g.DrawString("  " + comboDet, fSub, Brushes.Black, new RectangleF(pad, y, w, szCd.Height + 1.5f));
                            y += szCd.Height + 1.5f;
                        }

                        if (!esCombo && descPromo > 0.009)
                        {
                            string pLbl = string.IsNullOrWhiteSpace(promoTag) ? "  BONIF. PROMOCIÓN" : ("  BONIF. " + promoTag.ToUpperInvariant());
                            y = DrawTwoColRow(g, pad, y, w, pLbl, fSubBold, "-" + FmtMoney(descPromo), fSubBold, sfRight, 2f);
                        }

                        g.DrawLine(penDash, pad, y + 1f, pad + w, y + 1f);
                        y += 4f;
                    }
                }

                var sections = GetDictList(p, "sections");
                foreach (var sec in sections)
                {
                    y += 3f;
                    g.DrawLine(penSolid, pad, y, pad + w, y);
                    y += 3f;
                    string secTitle = Str(sec, "title", "");
                    var szSec = g.MeasureString(secTitle, fMeta, (int)w);
                    g.DrawString(secTitle, fMeta, Brushes.Black, new RectangleF(pad, y, w, szSec.Height + 2f));
                    y += szSec.Height + 3f;
                    foreach (string row in GetStrList(sec, "lines"))
                    {
                        var sz = g.MeasureString(row, fSub, (int)w);
                        g.DrawString(row, fSub, Brushes.Black, new RectangleF(pad, y, w, sz.Height + 1.5f));
                        y += sz.Height + 1.5f;
                    }
                }

                var lineas = GetDictList(p, "lineas");
                if (lineas.Count > 0)
                {
                    y += 3f;
                    g.DrawLine(penSolid, pad, y, pad + w, y);
                    y += 4f;
                    foreach (var ln in lineas)
                    {
                        if (Bool(ln, "sep"))
                        {
                            y += 2f;
                            g.DrawLine(penDash, pad, y, pad + w, y);
                            y += 4f;
                            continue;
                        }
                        string izq = Str(ln, "izq", "");
                        string der = Str(ln, "der", "");
                        Font fn = Bool(ln, "bold") ? fSubBold : fSub;
                        y = DrawTwoColRow(g, pad, y, w, izq, fn, der, fn, sfRight, 2f);
                    }
                }

                var totals = GetDictList(p, "totals");
                if (totals.Count > 0)
                {
                    y += 3f;
                    g.DrawLine(penThick, pad, y, pad + w, y);
                    y += 4f;
                    foreach (var t in totals)
                    {
                        string lbl = Str(t, "label", "");
                        string val = Str(t, "value", "");
                        bool big = Bool(t, "highlight");
                        if (big)
                        {
                            y += 2f;
                            Font useTot = (g.MeasureString(lbl, fTot).Width + g.MeasureString(val, fTot).Width + 8f <= w) ? fTot : fTotSm;
                            y = DrawTwoColRow(g, pad, y, w, lbl, useTot, val, useTot, sfRight, 3f);
                            g.DrawLine(penSolid, pad, y, pad + w, y);
                            y += 4f;
                        }
                        else
                        {
                            y = DrawTwoColRow(g, pad, y, w, lbl, fSubBold, val, fSubBold, sfRight, 2f);
                        }
                    }
                }

                // Régimen de Transparencia Fiscal al Consumidor (Ley 27.743 / RG 5614 — obligatorio Factura B)
                var transpDict = (p.ContainsKey("transparenciaFiscal") && p["transparenciaFiscal"] is Dictionary<string, object>)
                    ? (Dictionary<string, object>)p["transparenciaFiscal"]
                    : null;
                if (transpDict != null && !arcaPendiente)
                {
                    y += 4f;
                    double ivaCont = Num(transpDict, "ivaContenido");
                    double iva21 = Num(transpDict, "iva21");
                    double iva105 = Num(transpDict, "iva105");
                    double otrosImp = Num(transpDict, "otrosImpuestos");
                    string tTitle = "RÉGIMEN DE TRANSPARENCIA FISCAL AL CONSUMIDOR (LEY 27.743)";
                    var szTt = g.MeasureString(tTitle, fSubBold, (int)(w - 8f));
                    float boxStart = y;
                    y += 4f;
                    g.DrawString(tTitle, fSubBold, Brushes.Black, new RectangleF(pad + 4f, y, w - 8f, szTt.Height + 2f), sfCenter);
                    y += szTt.Height + 3f;
                    bool tieneAmbos = (iva21 > 0.004 && iva105 > 0.004);
                    string lblTotIva = tieneAmbos ? "IVA Contenido (Total):" : "IVA Contenido:";
                    y = DrawTwoColRow(g, pad + 4f, y, w - 8f, lblTotIva, fSubBold, FmtMoney(ivaCont), fSubBold, sfRight, 1.5f);
                    if (iva21 > 0.004)
                        y = DrawTwoColRow(g, pad + 8f, y, w - 12f, "IVA 21%:", fSub, FmtMoney(iva21), fSubBold, sfRight, 1.2f);
                    if (iva105 > 0.004)
                        y = DrawTwoColRow(g, pad + 8f, y, w - 12f, "IVA 10,5%:", fSub, FmtMoney(iva105), fSubBold, sfRight, 1.2f);
                    y = DrawTwoColRow(g, pad + 4f, y, w - 8f, "Otros Impuestos Nac. Indirectos:", fSub, FmtMoney(otrosImp), fSub, sfRight, 3f);
                    g.DrawRectangle(penSolid, pad, boxStart, w, y - boxStart + 2f);
                    y += 5f;
                }

                string arcaCae = Str(p, "arcaCae", "");
                string arcaQrUrl = Str(p, "arcaQrUrl", "");
                if (arcaPendiente)
                {
                    y += 4f;
                    string a1 = "COMPROBANTE NO VÁLIDO COMO FACTURA";
                    string a2 = "POR FALTA DE CONEXIÓN";
                    string a3 = "En cola — se emitirá fiscalmente al recuperar conexión.";
                    var s1 = g.MeasureString(a1, fSubBold, (int)(w - 8f));
                    var s2 = g.MeasureString(a2, fSubBold, (int)(w - 8f));
                    var s3 = g.MeasureString(a3, fSub, (int)(w - 8f));
                    float boxH = s1.Height + s2.Height + s3.Height + 12f;
                    g.DrawRectangle(penThick, pad, y, w, boxH);
                    g.DrawString(a1, fSubBold, Brushes.Black, new RectangleF(pad + 4f, y + 4f, w - 8f, s1.Height + 1f), sfCenter);
                    g.DrawString(a2, fSubBold, Brushes.Black, new RectangleF(pad + 4f, y + 5f + s1.Height, w - 8f, s2.Height + 1f), sfCenter);
                    g.DrawString(a3, fSub, Brushes.Black, new RectangleF(pad + 4f, y + 7f + s1.Height + s2.Height, w - 8f, s3.Height + 1f), sfCenter);
                    y += boxH + 5f;
                }
                else if (!string.IsNullOrWhiteSpace(arcaCae))
                {
                    y += 5f;
                    if (!string.IsNullOrWhiteSpace(arcaQrUrl))
                    {
                        try
                        {
                            float qrSize = Math.Min(narrow ? 94f : 114f, w - 16f);
                            float qrX = pad + (w - qrSize) / 2f;
                            QrCodeEncoder.DrawOnGraphics(g, arcaQrUrl, qrX, y, qrSize);
                            y += qrSize + 4f;
                        }
                        catch { }
                    }

                    string arcaModo = Str(p, "arcaModo", "").Trim().ToUpperInvariant();
                    string a1 = (arcaModo == "HOMOLOGACION") ? "COMPROBANTE PRUEBA ARCA (HOMOLOGACIÓN)" : "COMPROBANTE AUTORIZADO — ARCA";
                    string a2 = "CAE N°: " + arcaCae;
                    string a3 = "Fecha de Vto. de CAE: " + Str(p, "arcaVto", "");
                    var s1 = g.MeasureString(a1, fSubBold, (int)(w - 8f));
                    var s2 = g.MeasureString(a2, fSubBold, (int)(w - 8f));
                    var s3 = g.MeasureString(a3, fSub, (int)(w - 8f));
                    float boxH = s1.Height + s2.Height + s3.Height + 11f;
                    g.DrawRectangle(penSolid, pad, y, w, boxH);
                    g.DrawString(a1, fSubBold, Brushes.Black, new RectangleF(pad + 4f, y + 3f, w - 8f, s1.Height + 1f), sfCenter);
                    g.DrawString(a2, fSubBold, Brushes.Black, new RectangleF(pad + 4f, y + 4f + s1.Height, w - 8f, s2.Height + 1f), sfCenter);
                    g.DrawString(a3, fSub, Brushes.Black, new RectangleF(pad + 4f, y + 5f + s1.Height + s2.Height, w - 8f, s3.Height + 1f), sfCenter);
                    y += boxH + 5f;
                }

                string barcode = Str(p, "barcode", "");
                if (!string.IsNullOrWhiteSpace(barcode))
                {
                    y += 5f;
                    y = Code128BarcodeDrawer.DrawBarcode(g, barcode, pad, y, w, 34f);
                }

                var sigs = GetStrList(p, "signatures");
                if (sigs.Count > 0)
                {
                    y += 22f;
                    foreach (string sg in sigs)
                    {
                        g.DrawLine(penSolid, pad + 18f, y, pad + w - 18f, y);
                        y += 3f;
                        var szSg = g.MeasureString(sg, fSub, (int)w);
                        g.DrawString(sg, fSub, Brushes.Black, new RectangleF(pad, y, w, szSg.Height + 2f), sfCenter);
                        y += szSg.Height + 20f;
                    }
                }

                string footer = Str(p, "footer", Str(p, "pie", ""));
                if (!string.IsNullOrWhiteSpace(footer))
                {
                    y += 3f;
                    var szF = g.MeasureString(footer, fSub, (int)w);
                    g.DrawString(footer, fSub, Brushes.Black, new RectangleF(pad, y, w, szF.Height + 4f), sfCenter);
                    y += szF.Height + 5f;
                }

                return y + 10f;
            }
        }

        private class A4RowItem
        {
            public string Kind; // "META", "SEC", "LINE", "SEP", "TOTAL", "SIGS"
            public string Text;
            public string RightText;
            public List<string> Sigs;
        }

        private static void PrintPhysicalA4(Dictionary<string, object> p, string printerName)
        {
            var rows = new List<A4RowItem>();
            foreach (string ml in GetStrList(p, "metaLines"))
                rows.Add(new A4RowItem { Kind = "META", Text = ml });
            rows.Add(new A4RowItem { Kind = "SEP" });
            foreach (var sec in GetDictList(p, "sections"))
            {
                rows.Add(new A4RowItem { Kind = "SEC", Text = Str(sec, "title", "") });
                foreach (string ln in GetStrList(sec, "lines"))
                    rows.Add(new A4RowItem { Kind = "LINE", Text = ln });
                rows.Add(new A4RowItem { Kind = "SEP" });
            }
            foreach (var tot in GetDictList(p, "totals"))
                rows.Add(new A4RowItem { Kind = "TOTAL", Text = Str(tot, "label", ""), RightText = Str(tot, "value", "") });
            var sigs = GetStrList(p, "signatures");
            if (sigs.Count > 0)
                rows.Add(new A4RowItem { Kind = "SIGS", Sigs = sigs });

            int cursor = 0;
            int pageNum = 0;

            using (PrintDocument pd = new PrintDocument())
            {
                pd.PrinterSettings.PrinterName = printerName;
                pd.DefaultPageSettings.Margins = new Margins(36, 36, 34, 34);
                pd.PrintController = new StandardPrintController();
                pd.PrintPage += (s, e) =>
                {
                    pageNum++;
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    Graphics g = e.Graphics;
                    Rectangle b = e.MarginBounds;
                    float x = b.Left;
                    float y = b.Top;
                    float w = b.Width;
                    float maxY = b.Bottom - 16f;

                    using (Font fH1 = new Font("Arial", 14.5f, FontStyle.Bold))
                    using (Font fH2 = new Font("Arial", 10f, FontStyle.Bold))
                    using (Font fSec = new Font("Arial", 9.5f, FontStyle.Bold))
                    using (Font fTxt = new Font("Consolas", 8.8f, FontStyle.Regular))
                    using (Font fTot = new Font("Arial", 12f, FontStyle.Bold))
                    using (Font fFoot = new Font("Arial", 7.8f, FontStyle.Regular))
                    using (Pen penDark = new Pen(Color.FromArgb(24, 24, 27), 1.4f))
                    using (Pen penLight = new Pen(Color.FromArgb(212, 212, 216), 0.9f))
                    using (Brush brRed = new SolidBrush(Color.FromArgb(168, 19, 29)))
                    using (Brush brSecBg = new SolidBrush(Color.FromArgb(244, 244, 245)))
                    using (StringFormat sfRight = new StringFormat { Alignment = StringAlignment.Far })
                    using (StringFormat sfCenter = new StringFormat { Alignment = StringAlignment.Center })
                    {
                        g.FillRectangle(brRed, x, y, w, 4f);
                        y += 8f;
                        float titleOffsetX = x;
                        using (Image logoA4 = TryLoadCompanyLogo())
                        {
                            if (logoA4 != null && logoA4.Width > 0 && logoA4.Height > 0)
                            {
                                float maxLogoW = 120f;
                                float maxLogoH = 32f;
                                float scale = Math.Min(maxLogoW / (float)logoA4.Width, maxLogoH / (float)logoA4.Height);
                                float lw = (float)logoA4.Width * scale;
                                float lh = (float)logoA4.Height * scale;
                                g.DrawImage(logoA4, x, y + (maxLogoH - lh) / 2f, lw, lh);
                                titleOffsetX = x + lw + 10f;
                            }
                        }
                        g.DrawString(Str(p, "empresa", "MIGNANI — CARNES PREMIADAS"), fH1, Brushes.Black, titleOffsetX, y + 3f);
                        g.DrawString(Str(p, "banner", "PLANILLA DE CIERRE DE CAJA"), fH2, brRed, new RectangleF(x, y + 5f, w, 22f), sfRight);
                        y += 36f;

                        while (cursor < rows.Count)
                        {
                            var r = rows[cursor];
                            if (r.Kind == "META" || r.Kind == "LINE")
                            {
                                float leftPad = r.Kind == "LINE" ? 6f : 0f;
                                var sz = g.MeasureString(r.Text ?? "", fTxt, (int)(w - leftPad));
                                float rowH = Math.Max(14f, sz.Height + 2f);
                                if (y + rowH > maxY) { e.HasMorePages = true; return; }
                                g.DrawString(r.Text ?? "", fTxt, Brushes.Black, new RectangleF(x + leftPad, y, w - leftPad, rowH));
                                y += rowH;
                            }
                            else if (r.Kind == "SEC")
                            {
                                if (y + 38f > maxY) { e.HasMorePages = true; return; }
                                g.FillRectangle(brSecBg, x, y, w, 19f);
                                g.DrawString(r.Text ?? "", fSec, Brushes.Black, x + 5f, y + 2.5f);
                                y += 22f;
                            }
                            else if (r.Kind == "SEP")
                            {
                                if (y + 8f <= maxY)
                                {
                                    g.DrawLine(penLight, x, y + 2f, x + w, y + 2f);
                                    y += 7f;
                                }
                            }
                            else if (r.Kind == "TOTAL")
                            {
                                if (y + 26f > maxY) { e.HasMorePages = true; return; }
                                g.DrawLine(penDark, x, y, x + w, y);
                                y += 4f;
                                g.DrawString(r.Text ?? "", fTot, Brushes.Black, x, y);
                                g.DrawString(r.RightText ?? "", fTot, brRed, new RectangleF(x, y, w, 22f), sfRight);
                                y += 24f;
                            }
                            else if (r.Kind == "SIGS" && r.Sigs != null && r.Sigs.Count > 0)
                            {
                                if (y + 62f > maxY) { e.HasMorePages = true; return; }
                                y = Math.Max(y + 36f, maxY - 34f);
                                float colW = (w - 32f * (r.Sigs.Count - 1)) / r.Sigs.Count;
                                for (int i = 0; i < r.Sigs.Count; i++)
                                {
                                    float cx = x + i * (colW + 32f);
                                    g.DrawLine(penDark, cx, y, cx + colW, y);
                                    g.DrawString(r.Sigs[i], fSec, Brushes.Black, new RectangleF(cx, y + 4f, colW, 18f), sfCenter);
                                }
                                y += 24f;
                            }
                            cursor++;
                        }

                        g.DrawString("Página " + pageNum, fFoot, Brushes.Gray, new RectangleF(x, b.Bottom - 12f, w, 14f), sfRight);
                        e.HasMorePages = false;
                    }
                };
                pd.Print();
            }
        }

        /// <summary>
        /// Imprime carteles de oferta y etiquetas de góndola en la impresora térmica.
        /// Los carteles de oferta se imprimen en formato apaisado panorámico (15 cm de largo x 7,5 cm de alto)
        /// aprovechando los 75 mm útiles del rollo como altura y 150 mm de avance como largo total.
        /// </summary>
        private static void PrintPhysicalGondolaLabels(Dictionary<string, object> payload, string printerName, string paperFormat, bool escPosCut)
        {
            var labels = GetDictList(payload, "labels");
            if (labels.Count == 0) return;

            int rollWidthHundredths = (paperFormat == "58MM") ? 215 : 305;

            foreach (var lbl in labels)
            {
                var currentLbl = lbl;
                bool esPromo = Bool(currentLbl, "esPromo") || !string.IsNullOrWhiteSpace(Str(currentLbl, "promoCondicion", "")) || !string.IsNullOrWhiteSpace(Str(currentLbl, "promoTexto", ""));
                // Cartel de oferta panorámico: rollo 75mm alto x 150mm largo (150 / 25.4 * 100 = 590). Etiqueta simple: 55mm.
                int feedLengthHundredths = esPromo ? 590 : 215;

                using (PrintDocument pd = new PrintDocument())
                {
                    pd.PrinterSettings.PrinterName = printerName;
                    pd.DefaultPageSettings.PaperSize = new PaperSize(esPromo ? "CartelOferta" : "EtiquetaGondola", rollWidthHundredths, feedLengthHundredths);
                    pd.DefaultPageSettings.Margins = new Margins(0, 0, 0, 0);
                    pd.PrintController = new StandardPrintController();
                    pd.PrintPage += (s, e) =>
                    {
                        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                        if (esPromo)
                        {
                            // Rotar 90° para usar los 75mm del rollo como ALTO y los 150mm de largo como ANCHO horizontal
                            GraphicsState st = e.Graphics.Save();
                            e.Graphics.TranslateTransform(rollWidthHundredths - 4f, 4f);
                            e.Graphics.RotateTransform(90f);
                            RenderLandscapePromoSign(e.Graphics, feedLengthHundredths - 12f, rollWidthHundredths - 12f, currentLbl);
                            e.Graphics.Restore(st);
                        }
                        else
                        {
                            RenderSingleGondolaLabel(e.Graphics, rollWidthHundredths - 10f, currentLbl, false);
                        }
                        e.HasMorePages = false;
                    };
                    pd.Print();
                }
                if (escPosCut) RawEscPosHelper.SendCut(printerName);
            }
        }

        private static void RenderLandscapePromoSign(Graphics g, float w, float h, Dictionary<string, object> lbl)
        {
            // w ≈ 578 (15 cm largo), h ≈ 293 (7,5 cm alto)
            float pad = 4f;
            float bw = w - pad * 2f;
            float bh = h - pad * 2f;
            Pen penOuter = new Pen(Color.Black, 3.5f);
            Pen penInner = new Pen(Color.Black, 1.5f);
            StringFormat sfCenter = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            StringFormat sfLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };

            string nombre = Str(lbl, "nombre", "ARTICULO").ToUpperInvariant();
            string ci = Str(lbl, "codigoInterno", "");
            string cb = Str(lbl, "codigoBarras", ci);
            if (string.IsNullOrWhiteSpace(cb)) cb = ci;
            double precio = Num(lbl, "precio");
            double precioNormal = Num(lbl, "precioNormal");
            string unidad = Str(lbl, "unidad", "UN").ToUpperInvariant();
            string uTxt = (unidad == "KG") ? "KG" : "UN";
            string promoTitulo = Str(lbl, "promoTitulo", "OFERTA").ToUpperInvariant();
            string promoCondicion = Str(lbl, "promoCondicion", Str(lbl, "promoTexto", "")).ToUpperInvariant();
            string promoDestacado = Str(lbl, "promoDestacado", "");

            g.DrawRectangle(penOuter, pad, pad, bw, bh);
            g.DrawRectangle(penInner, pad + 4f, pad + 4f, bw - 8f, bh - 8f);

            // Banda superior negra de impacto (auto-fit)
            float topBarH = 38f;
            g.FillRectangle(Brushes.Black, pad + 4f, pad + 4f, bw - 8f, topBarH);
            string topText = "MIGNANI  ·  " + promoTitulo;
            float topSz = FitFontSize(g, topText, "Arial", FontStyle.Bold, 15f, 9.5f, bw - 24f, topBarH - 6f);
            using (Font fTop = new Font("Arial", topSz, FontStyle.Bold))
            {
                g.DrawString(topText, fTop, Brushes.White, new RectangleF(pad + 10f, pad + 4f, bw - 20f, topBarH), sfCenter);
            }

            // Contenido dividido: Izquierda (Producto + Condición + Precio regular) | Derecha (Precio Gigante + Código)
            float bodyY = pad + 4f + topBarH + 8f;
            float bodyH = bh - topBarH - 20f;
            float leftW = bw * 0.50f;
            float rightX = pad + 12f + leftW + 10f;
            float rightW = bw - leftW - 30f;

            // Producto grande a la izquierda (auto-fit sin desbordar ni pisar)
            float prodSz = FitFontSize(g, nombre, "Arial", FontStyle.Bold, 17.5f, 10.5f, leftW - 10f, 70f);
            using (Font fProd = new Font("Arial", prodSz, FontStyle.Bold))
            {
                g.DrawString(nombre, fProd, Brushes.Black, new RectangleF(pad + 14f, bodyY, leftW - 8f, 72f), sfLeft);
            }

            // Condición recuadrada ("LLEVANDO 3 KG O MÁS", etc.)
            if (!string.IsNullOrWhiteSpace(promoCondicion))
            {
                float condY = bodyY + 78f;
                g.FillRectangle(new SolidBrush(Color.FromArgb(232, 232, 232)), pad + 14f, condY, leftW - 14f, 38f);
                g.DrawRectangle(penInner, pad + 14f, condY, leftW - 14f, 38f);
                float condSz = FitFontSize(g, promoCondicion, "Arial", FontStyle.Bold, 12f, 8.5f, leftW - 22f, 34f);
                using (Font fCond = new Font("Arial", condSz, FontStyle.Bold))
                {
                    g.DrawString(promoCondicion, fCond, Brushes.Black, new RectangleF(pad + 16f, condY + 2f, leftW - 18f, 34f), sfCenter);
                }
            }

            // Precio regular debajo
            if (precioNormal > 0 && Math.Abs(precioNormal - precio) > 0.01)
            {
                string regTxt = string.Format("Precio regular: {0} /{1}", FmtMoney(precioNormal), uTxt);
                float regSz = FitFontSize(g, regTxt, "Arial", FontStyle.Bold, 11.5f, 8.5f, leftW - 10f, 26f);
                using (Font fReg = new Font("Arial", regSz, FontStyle.Bold))
                {
                    g.DrawString(regTxt, fReg, Brushes.Black, new RectangleF(pad + 14f, bodyY + 124f, leftW - 8f, 26f), sfLeft);
                }
            }

            // Separador vertical sutil
            g.DrawLine(new Pen(Color.Black, 1.2f), rightX - 6f, bodyY + 4f, rightX - 6f, bodyY + bodyH - 4f);

            // Precio promocional GIGANTE a la derecha (auto-fit para que jamás se pise con el código de barras)
            string bigCenter = !string.IsNullOrWhiteSpace(promoDestacado) ? promoDestacado : (FmtMoney(precio) + " /" + uTxt);
            float giantSz = FitFontSize(g, bigCenter, "Arial", FontStyle.Bold, 31f, 15f, rightW - 6f, 88f);
            using (Font fGiant = new Font("Arial", giantSz, FontStyle.Bold))
            {
                g.DrawString(bigCenter, fGiant, Brushes.Black, new RectangleF(rightX, bodyY + 6f, rightW, 92f), sfCenter);
            }

            // Código de barras limpio debajo del precio
            if (!string.IsNullOrWhiteSpace(cb))
            {
                Code128BarcodeDrawer.DrawBarcode(g, cb, rightX + 8f, bodyY + 104f, rightW - 16f, 34f);
            }
            penOuter.Dispose();
            penInner.Dispose();
            sfCenter.Dispose();
            sfLeft.Dispose();
        }

        private static void RenderSingleGondolaLabel(Graphics g, float w, Dictionary<string, object> lbl, bool esPromo)
        {
            float pad = 5f;
            float y = 4f;
            // 75 mm alto = 295 hundredths -> caja impresa de 285 hundredths con marco doble llamativo
            float boxH = esPromo ? 285f : 200f;
            Pen penOuter = new Pen(Color.Black, esPromo ? 3.2f : 2.2f);
            Pen penInner = new Pen(Color.Black, esPromo ? 1.5f : 1.1f);
            StringFormat sfCenter = new StringFormat { Alignment = StringAlignment.Center };
            StringFormat sfRight = new StringFormat { Alignment = StringAlignment.Far };

            string nombre = Str(lbl, "nombre", "ARTICULO").ToUpperInvariant();
            string ci = Str(lbl, "codigoInterno", "");
            string cb = Str(lbl, "codigoBarras", ci);
            if (string.IsNullOrWhiteSpace(cb)) cb = ci;
            double precio = Num(lbl, "precio");
            double precioNormal = Num(lbl, "precioNormal");
            string unidad = Str(lbl, "unidad", "UN").ToUpperInvariant();
            string uTxt = (unidad == "KG") ? "KG" : "UN";
            string fecha = Str(lbl, "fecha", DateTime.Now.ToString("dd/MM/yyyy"));

            string promoTitulo = Str(lbl, "promoTitulo", "OFERTA IMPERDIBLE");
            string promoCondicion = Str(lbl, "promoCondicion", Str(lbl, "promoTexto", ""));
            string promoDestacado = Str(lbl, "promoDestacado", "");
            string promoSubdetalle = Str(lbl, "promoSubdetalle", "");

            g.DrawRectangle(penOuter, pad, y, w, boxH);
            if (esPromo)
            {
                g.DrawRectangle(penInner, pad + 3.5f, y + 3.5f, w - 7f, boxH - 7f);
            }

            if (esPromo)
            {
                // Cabecera negra invertida de máximo contraste (75 mm alto total)
                g.FillRectangle(Brushes.Black, pad + 3.5f, y + 3.5f, w - 7f, 40f);
                using (Font fTopSmall = new Font("Arial", 7.8f, FontStyle.Bold))
                using (Font fHdr = new Font("Arial", 13.5f, FontStyle.Bold))
                {
                    g.DrawString("MIGNANI — OFERTA DESTACADA", fTopSmall, Brushes.White, new RectangleF(pad + 6f, y + 6f, w - 12f, 13f), sfCenter);
                    g.DrawString(promoTitulo.ToUpperInvariant(), fHdr, Brushes.White, new RectangleF(pad + 5f, y + 19f, w - 10f, 23f), sfCenter);
                }
                y += 49f;

                // Descripción del producto grande y nítida (hasta 2 líneas)
                using (Font fNom = new Font("Arial", 12f, FontStyle.Bold))
                {
                    g.DrawString(nombre, fNom, Brushes.Black, new RectangleF(pad + 8f, y, w - 16f, 38f), sfCenter);
                }
                y += 40f;

                // Franja recuadrada con la condición exacta ("LLEVANDO 3 KG O MÁS", "LLEVANDO 3 PAGA 2", etc.)
                if (!string.IsNullOrWhiteSpace(promoCondicion))
                {
                    g.FillRectangle(new SolidBrush(Color.FromArgb(232, 232, 232)), pad + 10f, y, w - 20f, 26f);
                    g.DrawRectangle(penInner, pad + 10f, y, w - 20f, 26f);
                    using (Font fCond = new Font("Arial", 10f, FontStyle.Bold))
                    {
                        g.DrawString(promoCondicion.ToUpperInvariant(), fCond, Brushes.Black, new RectangleF(pad + 12f, y + 4.5f, w - 24f, 18f), sfCenter);
                    }
                    y += 31f;
                }

                // Precio promocional protagonista auto-ajustado sin superposiciones
                string bigCenter = !string.IsNullOrWhiteSpace(promoDestacado) ? promoDestacado : (FmtMoney(precio) + " /" + uTxt);
                float giantSize = FitFontSize(g, bigCenter, "Arial", FontStyle.Bold, 25f, 13f, w - 14f, 44f);
                using (Font fGiant = new Font("Arial", giantSize, FontStyle.Bold))
                {
                    g.DrawString(bigCenter, fGiant, Brushes.Black, new RectangleF(pad + 6f, y, w - 12f, 46f), sfCenter);
                }
                y += 48f;

                // Comparativa contra precio unitario normal
                using (Font fDet = new Font("Arial", 8.5f, FontStyle.Bold))
                using (Font fNorm = new Font("Arial", 8f, FontStyle.Regular))
                {
                    if (!string.IsNullOrWhiteSpace(promoSubdetalle))
                    {
                        var sdSz = g.MeasureString(promoSubdetalle, fDet, (int)(w - 16f));
                        g.DrawString(promoSubdetalle, fDet, Brushes.Black, new RectangleF(pad + 8f, y, w - 16f, sdSz.Height + 2f), sfCenter);
                        y += sdSz.Height + 3f;
                    }
                    if (precioNormal > 0 && Math.Abs(precioNormal - precio) > 0.01 && string.IsNullOrWhiteSpace(promoSubdetalle))
                    {
                        string regLine = string.Format("Precio regular: {0} /{1}", FmtMoney(precioNormal), uTxt);
                        var rnSz = g.MeasureString(regLine, fNorm, (int)(w - 16f));
                        g.DrawString(regLine, fNorm, Brushes.Black, new RectangleF(pad + 8f, y, w - 16f, rnSz.Height + 2f), sfCenter);
                        y += rnSz.Height + 3f;
                    }
                }

                // Separador + Código de barras + Pie
                float barY = Math.Max(y + 4f, 220f);
                g.DrawLine(penInner, pad + 10f, barY - 3f, pad + w - 10f, barY - 3f);
                Code128BarcodeDrawer.DrawBarcode(g, cb, pad + 12f, barY, w - 24f, 26f);
                using (Font fFoot = new Font("Consolas", 7.2f, FontStyle.Bold))
                {
                    g.DrawString("COD: " + ci, fFoot, Brushes.Black, pad + 9f, 270f);
                    g.DrawString(fecha, fFoot, Brushes.Black, new RectangleF(pad, 270f, w - 9f, 13f), sfRight);
                }
            }
            else
            {
                // Etiqueta de góndola estándar limpia y bien legible con auto-fit
                g.FillRectangle(Brushes.Black, pad, y, w, 22f);
                float hdrSz = FitFontSize(g, "MIGNANI — CARNES PREMIADAS", "Arial", FontStyle.Bold, 9.2f, 7f, w - 6f, 18f);
                using (Font fHdr = new Font("Arial", hdrSz, FontStyle.Bold))
                {
                    g.DrawString("MIGNANI — CARNES PREMIADAS", fHdr, Brushes.White, new RectangleF(pad + 2f, y + 3f, w - 4f, 17f), sfCenter);
                }
                y += 26f;

                float nomSz = FitFontSize(g, nombre, "Arial", FontStyle.Bold, 11f, 8f, w - 12f, 34f);
                using (Font fNom = new Font("Arial", nomSz, FontStyle.Bold))
                {
                    g.DrawString(nombre, fNom, Brushes.Black, new RectangleF(pad + 6f, y, w - 12f, 34f), sfCenter);
                }
                y += 36f;

                string priceStr = FmtMoney(precio);
                float bigSz = FitFontSize(g, priceStr, "Arial", FontStyle.Bold, 23f, 13f, w - 8f, 38f);
                using (Font fBig = new Font("Arial", bigSz, FontStyle.Bold))
                using (Font fUni = new Font("Arial", 8.5f, FontStyle.Bold))
                {
                    g.DrawString(priceStr, fBig, Brushes.Black, new RectangleF(pad + 2f, y, w - 4f, 38f), sfCenter);
                    y += 40f;
                    g.DrawString("PRECIO POR " + (unidad == "KG" ? "KILOGRAMO (/KG)" : "UNIDAD (/UN)"), fUni, Brushes.Black, new RectangleF(pad + 4f, y, w - 8f, 15f), sfCenter);
                    y += 17f;
                }

                Code128BarcodeDrawer.DrawBarcode(g, cb, pad + 10f, y, w - 20f, 24f);
                using (Font fFoot = new Font("Consolas", 7.2f, FontStyle.Bold))
                {
                    g.DrawString("COD: " + ci, fFoot, Brushes.Black, pad + 6f, 188f);
                    g.DrawString("ACT: " + fecha, fFoot, Brushes.Black, new RectangleF(pad, 188f, w - 6f, 12f), sfRight);
                }
            }
            penOuter.Dispose();
            penInner.Dispose();
            sfCenter.Dispose();
            sfRight.Dispose();
        }
    }
}
